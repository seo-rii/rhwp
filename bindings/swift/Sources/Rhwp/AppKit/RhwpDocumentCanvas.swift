#if canImport(AppKit)
import AppKit

/// Scroll coordinates are AppKit points. Native page coordinates use 96 dpi.
/// Raster rectangles share one page-wide device pixel grid at each zoom level.
@MainActor final class RhwpDocumentCanvas: NSView {
    static let pointsPerPixel: CGFloat = 72 / 96
    weak var editor: RhwpDocumentWindowController?
    var session: NativeDocumentSession? { editor?.file?.session }
    override var isFlipped: Bool { true }
    override var acceptsFirstResponder: Bool { true }
    private(set) var pageRects: [CGRect] = []
    private(set) var displayedState: NativeDocumentState?
    private var sizes: [Int: CGSize] = [:]
    private var sizeRevisions: [Int: UInt64] = [:]
    private let estimatedSize = CGSize(width: 794, height: 1123)
    private var lastViewportWidth: CGFloat = 0
    private struct TileKey: Hashable {
        let page, column, row: Int
        let scale: CGFloat
    }
    private struct Tile {
        let image: NSImage
        let source: CGRect
        let revision: UInt64
        let bytes: Int
    }
    private var tiles: [TileKey: Tile] = [:]
    private var failedTiles = Set<TileKey>()
    private var failedSizes = Set<Int>()
    private var drawing: Task<Void, Never>?
    private var invalidated = false
    private(set) var nativeCaret: CGRect?
    var projectedInput: InputProjection?
    var pendingInput = 0
    var dragTask: Task<Void, Never>?
    var dragPoint: CGPoint?

    func invalidate() {
        invalidated = true
        displayedState = nil
        drawing?.cancel()
        dragTask?.cancel()
        tiles.removeAll()
    }

    func documentChanged() {
        guard !invalidated, let state = session?.state else { return }
        let previous = displayedState
        displayedState = state
        // A growing prefix preserves its pages. Retraction or the final page
        // count can change earlier content without changing the edit revision.
        let newSource = previous?.documentID != state.documentID || previous?.fontGeneration != state.fontGeneration
        let reset = newSource || previous?.layoutGeneration != state.layoutGeneration
        if reset {
            // Keep known mixed sheet dimensions as estimates across pagination.
            // The next draw still needs fresh measurements for the new generation.
            sizes = newSource ? [:] : sizes.filter { $0.key < state.pageCount }
            tiles.removeAll(); sizeRevisions.removeAll()
        }
        if !state.matchesLayout(previous) {
            // Page definitions can change without changing the total page count.
            failedSizes.removeAll(); failedTiles.removeAll()
        }
        if reset || pageRects.count != state.pageCount || pageRects.isEmpty { layoutPages(count: state.pageCount) }
        updateCaret()
        inputContext?.invalidateCharacterCoordinates()
        needsDisplay = true
        refreshViewport()
    }

    private func layoutPages(count: Int) {
        let width = enclosingScrollView?.contentView.bounds.width ?? 720
        let fallback = sizes[0] ?? estimatedSize
        let scale = Self.pointsPerPixel
        let longest = sizes.values.reduce(fallback.width) { max($0, $1.width) }
        let canvasWidth = max(width, 36 + longest * scale)
        var y: CGFloat = 16
        pageRects = (0..<count).map { page in
            let size = sizes[page] ?? fallback
            let w = size.width * scale, h = size.height * scale
            let rect = CGRect(x: floor((canvasWidth - w) / 2), y: y, width: w, height: h)
            y += h + 16
            return rect
        }
        lastViewportWidth = width
        let size = CGSize(width: canvasWidth, height: max(y, enclosingScrollView?.contentView.bounds.height ?? 500))
        if frame.size != size { setFrameSize(size) }
        positionPageContentEditor()
        updateCaret()
    }

    private func updateCaret() {
        nativeCaret = nil
        guard let caret = session?.caret, let page = caret["page"] as? Int,
              let x = caret["x"] as? Double, let y = caret["y"] as? Double,
              let height = caret["height"] as? Double else { return }
        nativeCaret = convertFromPage(CGRect(x: x, y: y, width: 1.5, height: height), page)
    }

    func convertFromPage(_ rect: CGRect, _ page: Int) -> CGRect? {
        guard pageRects.indices.contains(page) else { return nil }
        let f = Self.pointsPerPixel, origin = pageRects[page].origin
        return CGRect(x: origin.x + rect.minX * f, y: origin.y + rect.minY * f,
                      width: rect.width * f, height: rect.height * f)
    }

    func positionPageContentEditor() {
        guard let mode = editor?.pageContent, pageRects.indices.contains(mode.original.page) else { return }
        let page = pageRects[mode.original.page].insetBy(dx: 4, dy: 4)
        guard page.width > 0, page.height > 0 else { return }
        let bounds: CGRect
        if let native = mode.original.bounds, let converted = convertFromPage(native, mode.original.page) {
            bounds = converted
        } else {
            let inset = page.height * 0.05
            let y = mode.original.kind == .header ? page.minY + inset : page.maxY - inset - 34
            bounds = CGRect(x: page.minX + page.width * 0.1, y: y, width: page.width * 0.8, height: 34)
        }
        let width = min(max(bounds.width, 120), page.width)
        let height = min(max(bounds.height, 34), page.height)
        let x = min(max(page.minX, bounds.minX), page.maxX - width)
        let y = min(max(page.minY, bounds.minY), page.maxY - height)
        mode.frame = CGRect(x: x, y: y, width: width, height: height)
    }

    private func intersectingPages(_ rect: CGRect) -> Range<Int> {
        var low = 0, high = pageRects.count
        while low < high {
            let mid = low + (high - low) / 2
            if pageRects[mid].maxY < rect.minY { low = mid + 1 } else { high = mid }
        }
        var end = low
        while end < pageRects.count && pageRects[end].minY < rect.maxY { end += 1 }
        return low..<end
    }

    func pagePoint(at local: CGPoint) -> (Int, CGPoint)? {
        for index in intersectingPages(CGRect(origin: local, size: CGSize(width: 1, height: 1))) {
            let page = pageRects[index]
            if page.contains(local) {
                return (index, CGPoint(x: (local.x - page.minX) / Self.pointsPerPixel,
                                       y: (local.y - page.minY) / Self.pointsPerPixel))
            }
        }
        return nil
    }

    override func resetCursorRects() {
        super.resetCursorRects()
        guard displayedState?.pageCountComplete == true else { return }
        for index in intersectingPages(visibleRect) {
            addCursorRect(pageRects[index].intersection(visibleRect), cursor: .iBeam)
        }
    }

    private var deviceScale: CGFloat {
        Self.pointsPerPixel * (window?.backingScaleFactor ?? 1) * (enclosingScrollView?.magnification ?? 1)
    }

    private func keys(in viewport: CGRect) -> [TileKey] {
        let scale = deviceScale
        guard scale > 0, scale.isFinite else { return [] }
        let edge = 512 / scale * Self.pointsPerPixel
        var result: [TileKey] = []
        for index in intersectingPages(viewport) {
            let page = pageRects[index], visible = viewport.intersection(page)
            guard !visible.isEmpty else { continue }
            let startX = max(0, Int(floor((visible.minX - page.minX) / edge)))
            let startY = max(0, Int(floor((visible.minY - page.minY) / edge)))
            let endX = Int(ceil((visible.maxX - page.minX) / edge))
            let endY = Int(ceil((visible.maxY - page.minY) / edge))
            for row in startY..<endY {
                for column in startX..<endX {
                    result.append(TileKey(page: index, column: column, row: row, scale: scale))
                }
            }
        }
        return result
    }

    private func sourceRegion(_ key: TileKey) -> CGRect {
        let page = pageRects[key.page].size, edge = 512 / key.scale
        return CGRect(x: CGFloat(key.column) * edge, y: CGFloat(key.row) * edge, width: edge, height: edge)
            .intersection(CGRect(origin: .zero, size: CGSize(width: page.width / Self.pointsPerPixel,
                                                            height: page.height / Self.pointsPerPixel)))
    }

    func refreshViewport() {
        guard !invalidated, let state = session?.state else { return }
        if enclosingScrollView?.contentView.bounds.width != lastViewportWidth { layoutPages(count: state.pageCount) }
        window?.invalidateCursorRects(for: self)
        guard drawing == nil else { return }
        drawing = Task { @MainActor [weak self] in
            guard let self else { return }
            defer { drawing = nil }
            while !Task.isCancelled, !invalidated, let session, let current = session.state {
                let viewport = visibleRect
                guard !viewport.isEmpty, current.matchesLayout(displayedState) else { return }
                let overscan = viewport.insetBy(dx: -48, dy: -96)
                let pages = intersectingPages(overscan)
                if let index = pages.first(where: { sizeRevisions[$0] != current.revision && !failedSizes.contains($0) }) {
                    do {
                        let batch = try await session.pageSizes(from: index, count: pages.upperBound - index, expected: current)
                        guard !invalidated, let latest = session.state, current.matchesLayout(latest) else { continue }
                        var changed = false
                        for (offset, size) in batch.enumerated() {
                            let page = index + offset
                            sizeRevisions[page] = latest.revision
                            if sizes[page] != size { sizes[page] = size; changed = true }
                        }
                        if changed { layoutPages(count: latest.pageCount) }
                        needsDisplay = true
                    } catch is CancellationError {
                        if current.matchesLayout(session.state) { return }
                    } catch {
                        if !invalidated, current.matchesLayout(session.state) {
                            failedSizes.insert(index)
                            tiles = tiles.filter { $0.key.page != index }
                            needsDisplay = true
                            editor?.report(error)
                        }
                    }
                    continue
                }
                let visible = keys(in: viewport), nearby = keys(in: overscan)
                guard let key = (visible + nearby).first(where: {
                    self.tiles[$0]?.revision != current.revision && !self.failedTiles.contains($0)
                        && self.sizeRevisions[$0.page] == current.revision
                }) else { return }
                let source = sourceRegion(key)
                do {
                    var request = source
                    if session.tileSamplingBorder > 0, let pageSize = sizes[key.page] {
                        let margin = CGFloat(session.tileSamplingBorder)
                        let minX = max(0, CGFloat(key.column * 512) - margin)
                        let minY = max(0, CGFloat(key.row * 512) - margin)
                        let maxX = min(ceil(pageSize.width * key.scale), CGFloat((key.column + 1) * 512) + margin)
                        let maxY = min(ceil(pageSize.height * key.scale), CGFloat((key.row + 1) * 512) + margin)
                        // Enclosing integers stay exact even after JSON decimal conversion.
                        // Crop the two guard pixels while drawing so adjacent tiles share samples.
                        request = CGRect(x: (minX + 0.25) / key.scale, y: (minY + 0.25) / key.scale,
                                         width: (maxX - minX - 0.5) / key.scale, height: (maxY - minY - 0.5) / key.scale)
                    }
                    let frame = try await session.raster(page: key.page, x: request.minX, y: request.minY,
                        width: request.width, height: request.height, scale: key.scale, displayTile: true)
                    guard !invalidated, current.matchesLayout(session.state), frame.revision == current.revision,
                          frame.layoutGeneration == current.layoutGeneration,
                          key.scale == deviceScale else { continue }
                    guard let provider = CGDataProvider(data: frame.pixels as CFData),
                          let space = CGColorSpace(name: CGColorSpace.sRGB),
                          let cg = CGImage(width: frame.width, height: frame.height, bitsPerComponent: 8, bitsPerPixel: 32,
                            bytesPerRow: frame.stride, space: space,
                            bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedLast.rawValue),
                            provider: provider, decode: nil, shouldInterpolate: true, intent: .defaultIntent)
                    else { throw RhwpNativeHostError.invalidBufferLength }
                    let frameRect = CGRect(x: CGFloat(frame.originX) / key.scale, y: CGFloat(frame.originY) / key.scale,
                                           width: CGFloat(frame.width) / key.scale, height: CGFloat(frame.height) / key.scale)
                    tiles[key] = Tile(image: NSImage(cgImage: cg, size: frameRect.size), source: frameRect,
                                      revision: frame.revision, bytes: frame.pixels.count)
                    if tiles.values.reduce(0, { $0 + $1.bytes }) > 48 * 1024 * 1024 {
                        let needed = Set(nearby)
                        tiles = tiles.filter { needed.contains($0.key) }
                    }
                    if let rect = convertFromPage(source, key.page) { setNeedsDisplay(rect.insetBy(dx: -1, dy: -1)) }
                } catch is CancellationError {
                    // A staleFrame can arrive before the next layout status.
                    // Wait for that update instead of retrying an old tile.
                    if current.matchesLayout(session.state) { return }
                } catch {
                    if current.matchesLayout(session.state), !invalidated {
                        failedTiles.insert(key)
                        // Never leave earlier text visible after the replacement failed.
                        if tiles.removeValue(forKey: key) != nil { needsDisplay = true }
                        editor?.report(error)
                    }
                }
            }
        }
    }

    override func viewDidChangeBackingProperties() {
        super.viewDidChangeBackingProperties()
        refreshViewport(); needsDisplay = true
    }

    override func draw(_ dirtyRect: NSRect) {
        NSColor.windowBackgroundColor.setFill(); dirtyRect.fill()
        for page in intersectingPages(dirtyRect) {
            NSColor.white.setFill(); pageRects[page].fill()
        }
        for key in keys(in: dirtyRect) {
            guard let tile = tiles[key], let dest = convertFromPage(tile.source, key.page),
                  let clip = convertFromPage(sourceRegion(key), key.page) else { continue }
            NSGraphicsContext.saveGraphicsState()
            NSBezierPath(rect: clip).addClip()
            tile.image.draw(in: dest, from: .zero, operation: .sourceOver, fraction: 1, respectFlipped: true, hints: nil)
            NSGraphicsContext.restoreGraphicsState()
        }
        if let mode = editor?.pageContent, pageRects.indices.contains(mode.original.page) {
            NSColor.windowBackgroundColor.withAlphaComponent(0.6).setFill()
            pageRects[mode.original.page].intersection(dirtyRect).fill()
            return
        }
        NSColor.selectedTextBackgroundColor.withAlphaComponent(0.45).setFill()
        for item in session?.selectionRects ?? [] {
            guard let page = item["page"] as? Int, let b = item["bounds"] as? [String: Any],
                  let x = b["x"] as? Double, let y = b["y"] as? Double,
                  let w = b["width"] as? Double, let h = b["height"] as? Double else { continue }
            convertFromPage(CGRect(x: x, y: y, width: w, height: h), page)?.fill()
        }
        NSColor.controlAccentColor.setFill()
        for item in session?.markedRects ?? [] {
            guard let page = item["page"] as? Int, let b = item["bounds"] as? [String: Any],
                  let x = b["x"] as? Double, let y = b["y"] as? Double,
                  let w = b["width"] as? Double, let h = b["height"] as? Double,
                  let box = convertFromPage(CGRect(x: x, y: y, width: w, height: h), page) else { continue }
            CGRect(x: box.minX, y: box.maxY - 1, width: box.width, height: 1).fill()
        }
        if window?.firstResponder === self, let caret = nativeCaret, session?.selectionRects.isEmpty == true {
            NSColor.controlAccentColor.setFill(); caret.fill()
        }
    }

    override func rightMouseDown(with event: NSEvent) { openContextMenu(at: convert(event.locationInWindow, from: nil)) }

    override func accessibilityPerformShowMenu() -> Bool {
        guard let caret = nativeCaret else { return false }
        openContextMenu(at: CGPoint(x: caret.midX, y: caret.midY), keepsCaret: true)
        return true
    }

    private func openContextMenu(at point: CGPoint, keepsCaret: Bool = false) {
        guard displayedState?.pageCountComplete == true, let editor, !editor.isSelectingPageContent, let session,
              let (page, at) = pagePoint(at: point) else { return }
        window?.makeFirstResponder(self)
        Task { @MainActor [weak self] in
            do {
                let object = try await session.object(page: page, x: at.x, y: at.y)
                if object == nil, !keepsCaret, !session.hasTextSelection, session.cells == nil {
                    try await session.submitSelection(page: page, x: at.x, y: at.y, extend: false).value
                }
                guard let self, !invalidated else { return }
                editor.contextMenu(for: object).popUp(positioning: nil, at: point, in: self)
            } catch { self?.editor?.report(error) }
        }
    }

    override func mouseDown(with event: NSEvent) {
        if event.modifierFlags.contains(.control) { return rightMouseDown(with: event) }
        guard displayedState?.pageCountComplete == true else { return }
        if let mode = editor?.pageContent {
            window?.makeFirstResponder(mode.text)
            return
        }
        if editor?.isSelectingPageContent == true {
            guard event.clickCount >= 3 else { return }
            editor?.cancelPageContentLookup()
        }
        let point = convert(event.locationInWindow, from: nil)
        guard let (page, at) = pagePoint(at: point), let session else { return }
        window?.makeFirstResponder(self)
        if event.clickCount == 2, !event.modifierFlags.contains(.shift),
           editor?.editPageContentAtPoint(at, on: page) == true { return }
        let unit = event.clickCount >= 3 ? "sentence" : (event.clickCount == 2 ? "word" : nil)
        observe(session.submitSelection(page: page, x: at.x, y: at.y, extend: event.modifierFlags.contains(.shift), unit: unit))
    }

    override func mouseDragged(with event: NSEvent) {
        guard displayedState?.pageCountComplete == true, editor?.isSelectingPageContent != true else { return }
        autoscroll(with: event)
        dragPoint = convert(event.locationInWindow, from: nil)
        guard dragTask == nil, let session else { return }
        dragTask = Task { @MainActor [weak self] in
            guard let self else { return }
            defer { dragTask = nil }
            while let point = dragPoint, !Task.isCancelled {
                dragPoint = nil
                if let (page, at) = pagePoint(at: point) {
                    do { try await session.submitSelection(page: page, x: at.x, y: at.y, extend: true).value }
                    catch { if !invalidated { editor?.report(error) } }
                }
            }
        }
    }

    func observe(_ work: Task<Void, Error>, reveal: Bool = false) {
        Task { @MainActor [weak self] in
            do {
                try await work.value
                if reveal { self?.revealCaret() }
            } catch { self?.editor?.report(error) }
        }
    }

    func revealCaret() {
        if let rect = nativeCaret, !visibleRect.contains(rect) { scrollToVisible(rect.insetBy(dx: -5, dy: -8)) }
    }

    override func keyDown(with event: NSEvent) {
        guard editor?.isSelectingPageContent != true else { return }
        guard session?.state?.selection != nil else { super.keyDown(with: event); return }
        // Cocoa sends the same command for Return and Shift-Return.
        if [36, 76].contains(event.keyCode), !hasMarkedText(),
           event.modifierFlags.intersection([.shift, .command, .control, .option]) == .shift,
           handleEditorCommand("insertLineBreak:") { return }
        interpretKeyEvents([event])
    }

    override func doCommand(by selector: Selector) {
        if !handleEditorCommand(NSStringFromSelector(selector)) { super.doCommand(by: selector) }
    }

    override func resignFirstResponder() -> Bool {
        if hasMarkedText() { unmarkText() }
        needsDisplay = true
        return super.resignFirstResponder()
    }

    override func becomeFirstResponder() -> Bool {
        needsDisplay = true
        return super.becomeFirstResponder()
    }
}
#endif
