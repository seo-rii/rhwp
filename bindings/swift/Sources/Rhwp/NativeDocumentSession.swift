import Foundation

/// A lossless address: newer core position fields (including inline affinity)
/// survive a round trip through an older host.
public struct NativeTextPosition {
    public let json: [String: Any]
    public init(json: [String: Any]) { self.json = json }
    public init(section: Int = 0, paragraph: Int = 0, scalar: Int = 0) {
        json = ["section": section, "paragraph": paragraph, "scalarOffset": scalar, "cellPath": []]
    }
}

public enum NativePDFLayout: String {
    case fidelity, editable

    static func detect(_ bytes: Data?, requested: Self?) throws -> Self? {
        if bytes?.starts(with: "%PDF-".utf8) == true { return requested ?? .fidelity }
        guard requested == nil else {
            throw RhwpNativeHostError.failed(code: "invalidArgument", message: "PDF 파일을 선택해 주세요.")
        }
        return nil
    }
}

public struct NativeDocumentState {
    public let documentID: UInt64
    public let revision: UInt64
    public let fontGeneration: UInt64
    public let pageCount: Int
    public let pageCountComplete: Bool
    public let layoutGeneration: UInt64
    public let isDirty: Bool
    public let canUndo: Bool
    public let canRedo: Bool
    public let selection: [String: Any]?
    public let compositionID: UInt64?

    init(_ value: [String: Any]) throws {
        documentID = try nativeNumber(value, "documentId")
        revision = try nativeNumber(value, "revision")
        fontGeneration = try nativeNumber(value, "fontGeneration")
        pageCount = try nativeInt(value, "pageCount")
        // Older workers publish only fully laid-out documents.
        if let raw = value["pageCountComplete"] {
            guard let complete = raw as? Bool else { throw RhwpNativeHostError.invalidResponse }
            pageCountComplete = complete
        } else { pageCountComplete = true }
        layoutGeneration = value["layoutGeneration"] == nil ? 0 : try nativeNumber(value, "layoutGeneration")
        guard pageCountComplete || (pageCount > 0 && value["layoutGeneration"] != nil) else {
            throw RhwpNativeHostError.invalidResponse
        }
        isDirty = value["isDirty"] as? Bool ?? false
        canUndo = value["canUndo"] as? Bool ?? false
        canRedo = value["canRedo"] as? Bool ?? false
        selection = value["selection"] as? [String: Any]
        compositionID = (value["compositionId"] as? NSNumber)?.uint64Value
    }
    var target: [String: Any] { ["documentId": documentID, "revision": revision] }

    func matchesLayout(_ other: Self?) -> Bool {
        documentID == other?.documentID && revision == other?.revision &&
        fontGeneration == other?.fontGeneration && layoutGeneration == other?.layoutGeneration
    }

    func matchesPageContentContext(_ other: Self?) -> Bool {
        pageCountComplete && other?.pageCountComplete == true && matchesLayout(other)
    }
}

public struct NativeRasterFrame {
    public let pixels: Data
    public let width: Int
    public let height: Int
    public let stride: Int
    public let originX: Int
    public let originY: Int
    public let scale: Double
    public let revision: UInt64
    public let layoutGeneration: UInt64
}

public struct NativeImeSnapshot {
    public let json: [String: Any]
    public let text: String
    public let selection: NSRange
    public let preedit: NSRange?

    public init(json: [String: Any]) throws {
        guard let context = json["context"] as? [String: Any], let text = context["text"] as? String,
              let cursor = context["cursorScalar"] as? Int else { throw RhwpNativeHostError.invalidResponse }
        let anchor = context["anchorScalar"] as? Int ?? cursor
        let cursorUTF16 = try Self.utf16Offset(text, scalar: cursor)
        let anchorUTF16 = try Self.utf16Offset(text, scalar: anchor)
        self.json = json
        self.text = text
        selection = NSRange(location: min(anchorUTF16, cursorUTF16), length: abs(cursorUTF16 - anchorUTF16))
        if let range = json["preedit"] as? [String: Any], let start = range["start"] as? Int,
           let end = range["end"] as? Int, end >= start {
            let marked = NSRange(location: start, length: end - start)
            try Self.validate(marked, in: text)
            preedit = marked
        } else { preedit = nil }
    }

    func position(atUTF16 offset: Int) -> [String: Any]? {
        guard let context = json["context"] as? [String: Any], var position = context["position"] as? [String: Any],
              let start = context["absoluteStartScalar"] as? Int, offset >= 0 else { return nil }
        var utf16 = 0, scalar = 0
        for value in text.unicodeScalars {
            if utf16 >= offset { break }
            utf16 += value.value > 0xffff ? 2 : 1
            scalar += 1
        }
        guard utf16 == offset else { return nil }
        position["scalarOffset"] = start + scalar
        let affinity = scalar == 0 ? (context["startInlineAffinity"] as? Int ?? 0) : 0
        if affinity > 0 { position["inlineAffinity"] = affinity } else { position.removeValue(forKey: "inlineAffinity") }
        return position
    }

    func offset(of other: [String: Any]) -> Int? {
        guard let context = json["context"] as? [String: Any], let position = context["position"] as? [String: Any],
              position["section"] as? Int == other["section"] as? Int,
              position["paragraph"] as? Int == other["paragraph"] as? Int,
              let cellPath = position["cellPath"] as? NSArray, let targetPath = other["cellPath"] as? [Any],
              cellPath.isEqual(to: targetPath), let start = context["absoluteStartScalar"] as? Int,
              let scalar = other["scalarOffset"] as? Int, scalar >= start else { return nil }
        let requiredAffinity = scalar == start ? (context["startInlineAffinity"] as? Int ?? 0) : 0
        guard (other["inlineAffinity"] as? Int ?? 0) == requiredAffinity else { return nil }
        return try? Self.utf16Offset(text, scalar: scalar - start)
    }

    public static func utf16Offset(_ text: String, scalar: Int) throws -> Int {
        guard scalar >= 0, scalar <= text.unicodeScalars.count else { throw RhwpNativeHostError.invalidResponse }
        return text.unicodeScalars.prefix(scalar).reduce(0) { $0 + ($1.value > 0xFFFF ? 2 : 1) }
    }

    public static func validate(_ range: NSRange, in text: String) throws {
        let utf16 = Array(text.utf16)
        let (end, overflow) = range.location.addingReportingOverflow(range.length)
        guard !overflow, range.location >= 0, range.length >= 0, end <= utf16.count else {
            throw RhwpNativeHostError.failed(code: "invalidArgument", message: "입력기 범위가 문단을 벗어났습니다.")
        }
        for offset in [range.location, end] where offset > 0 && offset < utf16.count {
            if (0xD800...0xDBFF).contains(utf16[offset - 1]) && (0xDC00...0xDFFF).contains(utf16[offset]) {
                throw RhwpNativeHostError.failed(code: "invalidArgument", message: "입력기 범위가 문자를 나눕니다.")
            }
        }
    }
}

func nativeNumber(_ object: [String: Any], _ key: String) throws -> UInt64 {
    guard let value = object[key] as? NSNumber else { throw RhwpNativeHostError.invalidResponse }
    return value.uint64Value
}

func nativeInt(_ object: [String: Any], _ key: String) throws -> Int {
    let value = try nativeNumber(object, key)
    guard value <= UInt64(Int.max) else { throw RhwpNativeHostError.invalidResponse }
    return Int(value)
}

/// AppKit/SwiftUI observe owned values on the main actor. The native worker
/// and its pixel buffers stay on a dedicated owner thread.
/// Mutations are serialized; each receives the revision produced by its predecessor.
@MainActor
public final class NativeDocumentSession {
    public private(set) var state: NativeDocumentState?
    public private(set) var ime: NativeImeSnapshot?
    public private(set) var markedRects: [[String: Any]] = []
    public private(set) var selectionRects: [[String: Any]] = []
    public private(set) var caret: [String: Any]?
    public private(set) var isUntitled = false
    public private(set) var isPristineBlank = false
    public var didChange: (() -> Void)?
    public var isDirty: Bool { (state?.isDirty ?? false) && !isPristineBlank }

    let owner: NativeWorkerOwner
    private let viewportOpen: Bool
    private let pageSizeLimit: Int
    private let samplingBorder: Int
    private let pdfLayouts: [String]
    private let pdfOutputLimit: Int
    private let headerFooterEdit: Bool
    private let watermarkEdit: Bool
    public let clipboardFragmentLimit: Int
    /// Declared capabilities. A size limit above zero also counts as one.
    let features: Set<String>
    let htmlLimit: Int
    let markupLimit: Int
    /// The header, footer or note that holds the caret.
    public private(set) var story: EditingStory?
    /// A block of table cells. The text selection stays on one place in its first cell.
    var cells: EditingCells?
    private var preferredX: Any = NSNull()
    private var operationTail: Task<Void, Never>?
    private var inputTail: Task<Void, Never>?
    private var opening: Task<Void, Error>?
    private enum PendingPreview { case activate, notify }
    private var pendingPreview: PendingPreview?
    private var closing = false
    private var closeTask: Task<Void, Error>?

    public convenience init() throws {
        try self.init(capabilities: Rhwp.sessionCapabilities())
    }

    init(capabilities: [String: Any]) throws {
        guard capabilities["workerWait"] as? Bool == true, capabilities["renderTiledRegion"] as? Bool == true else {
            throw RhwpNativeHostError.failed(code: "unsupported", message: "네이티브 Skia 문서 엔진이 필요합니다.")
        }
        viewportOpen = capabilities["workerOpenViewport"] as? Bool == true
        pageSizeLimit = capabilities["pageSizes"] as? Bool == true
            ? min(256, max(0, capabilities["maxPageSizes"] as? Int ?? 0)) : 0
        samplingBorder = capabilities["workerTileSampling"] as? Bool == true ? 2 : 0
        pdfLayouts = capabilities["pdfImportLayouts"] as? [String] ?? []
        pdfOutputLimit = capabilities["documentPdfExport"] as? Bool == true
            ? min(128 * 1024 * 1024, capabilities["maxDocumentPdfBytes"] as? Int ?? 0) : 0
        headerFooterEdit = capabilities["headerFooterEdit"] as? Bool == true
        watermarkEdit = capabilities["watermarkEdit"] as? Bool == true
        clipboardFragmentLimit = capabilities["richClipboardFragments"] as? Bool == true
            ? min(16 * 1024 * 1024, capabilities["maxClipboardFragmentBytes"] as? Int ?? 0) : 0
        features = Set(capabilities.compactMap { name, value in
            (value as? NSNumber).map { $0.doubleValue > 0 } == true ? name : nil
        })
        htmlLimit = capabilities["htmlObjectPaste"] as? Bool == true ? capabilities["maxHtmlObjectBytes"] as? Int ?? 0 : 0
        markupLimit = capabilities["maxDocumentMarkupBytes"] as? Int ?? 0
        owner = NativeWorkerOwner()
    }

    deinit {
        if closeTask == nil {
            let owner = owner
            Task { try? await owner.close() }
        }
    }

    func enqueue<T>(isOpen: Bool = false, _ body: @escaping @MainActor () async throws -> T) -> Task<T, Error> {
        // Do not replay input or a save against the eventual document when the
        // user acted on a preview. Only read-only size and tile requests bypass this queue.
        if !isOpen && (opening != nil || state?.pageCountComplete == false) {
            return Task { throw RhwpNativeHostError.failed(code: "layoutPending", message: "문서의 쪽 구성을 완료한 뒤 다시 시도해 주세요.") }
        }
        let previous = operationTail
        let operation = Task { @MainActor in
            await previous?.value
            guard !self.closing else { throw self.closedError() }
            return try await body()
        }
        operationTail = Task { @MainActor in _ = try? await operation.value }
        // Closing must see any pending edit, but must be able to cancel a
        // read-only preview without first paginating the rest of the file.
        if !isOpen { inputTail = operationTail }
        return operation
    }

    func queued<T>(_ body: @escaping @MainActor () async throws -> T) async throws -> T {
        try await enqueue(body).value
    }

    private func closedError() -> Error {
        RhwpNativeHostError.failed(code: "documentClosed", message: "문서가 닫혔습니다.")
    }

    func submit(_ command: [String: Any]) async throws -> [String: Any] {
        guard !closing else { throw closedError() }
        return try await owner.request(["op": "workerSubmit", "command": command])
    }

    func send(_ op: String, _ arguments: [String: Any] = [:]) async throws -> [String: Any] {
        guard let target = state?.target else { throw RhwpNativeHostError.invalidResponse }
        return try await submit(arguments.merging(["op": op, "target": target]) { _, supplied in supplied })
    }

    public func open(_ bytes: Data? = nil, pdfLayout: NativePDFLayout? = nil) async throws {
        try await open(bytes, pdfLayout: pdfLayout, preview: false)
    }

    func openForDisplay(_ bytes: Data?, pdfLayout: NativePDFLayout? = nil) async throws {
        try await open(bytes, pdfLayout: pdfLayout, preview: viewportOpen)
    }

    private func open(_ bytes: Data?, pdfLayout: NativePDFLayout?, preview: Bool) async throws {
        try Task.checkCancellation()
        opening?.cancel()
        let task = enqueue(isOpen: true) { [self] in
            try Task.checkCancellation()
            guard !isDirty else {
                throw RhwpNativeHostError.failed(code: "invalidState", message: "변경한 문서를 저장한 뒤 열어 주세요.")
            }
            let reply: [String: Any]
            let layout: NativePDFLayout?
            do {
                layout = try NativePDFLayout.detect(bytes, requested: pdfLayout)
                let replace: Any = state.map { $0.target as Any } ?? NSNull()
                if let bytes {
                    let op = preview && layout == nil ? "workerOpenViewport" : "workerOpen"
                    var request: [String: Any] = ["op": op, "replace": replace]
                    if let layout {
                        guard pdfLayouts.contains(layout.rawValue) else {
                            throw RhwpNativeHostError.failed(code: "unsupported", message: "이 문서 엔진은 선택한 PDF 열기 방식을 지원하지 않습니다.")
                        }
                        request["pdfLayout"] = layout.rawValue
                    }
                    reply = try await owner.open(request, data: bytes)
                } else { reply = try await submit(["op": "new", "replace": replace]) }
            } catch {
                // A rejected replacement leaves the old worker document intact.
                // If its open was interrupted, finish the visible HWP preview
                // before returning the replacement error to the caller.
                if let pendingPreview, let visible = state, !closing, !Task.isCancelled {
                    switch pendingPreview {
                    case .activate:
                        try await activate(visible, layout: nil)
                    case .notify:
                        self.pendingPreview = nil
                        didChange?()
                    }
                }
                throw error
            }
            guard !closing else { throw CancellationError() }
            guard reply["kind"] as? String == "info", let info = reply["info"] as? [String: Any] else {
                throw RhwpNativeHostError.invalidResponse
            }
            let opened = try NativeDocumentState(info)
            state = opened
            caret = nil; ime = nil; selectionRects = []; markedRects = []; story = nil; cells = nil
            isUntitled = bytes == nil
            isPristineBlank = bytes == nil
            pendingPreview = opened.pageCountComplete ? nil : .activate
            try await activate(opened, layout: layout)
        }
        opening = task
        defer { if opening == task { opening = nil } }
        try await withTaskCancellationHandler { try await task.value } onCancel: { task.cancel() }
    }

    private func activate(_ opened: NativeDocumentState, layout: NativePDFLayout?) async throws {
        try Task.checkCancellation()
        if !opened.pageCountComplete { try await followLayout(opened) }
        // A fixed-layout PDF may have no editable first position. Keep the
        // viewer until the user clicks text, when submitSelection begins editing.
        if layout == .fidelity {
            try await refresh()
            return
        }
        let snapshot = try await send("accessibility", ["request": ["maxNodes": 1]])
        try Task.checkCancellation()
        if let nodes = (snapshot["snapshot"] as? [String: Any])?["nodes"] as? [[String: Any]],
           let start = nodes.compactMap({ $0["start"] as? [String: Any] }).first {
            _ = try await send("beginEdit", ["selection": ["anchor": start, "focus": start]])
        } else if isUntitled {
            let start = NativeTextPosition().json
            _ = try await send("beginEdit", ["selection": ["anchor": start, "focus": start]])
        }
        try await refresh()
        // A cancelled refresh adopts the worker state but skips didChange.
        // A rejected replacement must publish it without beginning another edit.
        if pendingPreview != nil { pendingPreview = .notify }
        try Task.checkCancellation()
        pendingPreview = nil
    }

    private func followLayout(_ initial: NativeDocumentState) async throws {
        var current = initial
        didChange?()
        while !current.pageCountComplete {
            // The worker advances pagination while idle. Accessibility, selection,
            // and editing would synchronously force the remaining pages.
            try await Task.sleep(nanoseconds: 50_000_000)
            let reply = try await submit(["op": "info"])
            try Task.checkCancellation()
            guard !closing, current.matchesLayout(state) else { throw CancellationError() }
            guard let info = reply["info"] as? [String: Any] else { throw RhwpNativeHostError.invalidResponse }
            let next = try NativeDocumentState(info)
            guard current.documentID == next.documentID, current.revision == next.revision,
                  current.fontGeneration == next.fontGeneration, next.layoutGeneration >= current.layoutGeneration,
                  next.pageCount >= current.pageCount || next.layoutGeneration > current.layoutGeneration
            else { throw RhwpNativeHostError.invalidResponse }
            let changed = current.pageCount != next.pageCount || current.layoutGeneration != next.layoutGeneration
            current = next
            state = next
            if changed && !next.pageCountComplete { didChange?() }
        }
    }

    private func refresh() async throws {
        let reply = try await submit(["op": "info"])
        guard let info = reply["info"] as? [String: Any] else { throw RhwpNativeHostError.invalidResponse }
        state = try NativeDocumentState(info)
        if isUntitled && !isPristineBlank && state?.pageCount == 1 && state?.canUndo == false {
            let reply = try await send("accessibility", ["request": ["maxNodes": 2, "maxDepth": 1]])
            if let snapshot = reply["snapshot"] as? [String: Any], snapshot["complete"] as? Bool == true,
               let nodes = snapshot["nodes"] as? [[String: Any]], nodes.count == 1,
               nodes[0]["role"] as? String == "bodyParagraph", nodes[0]["text"] as? String == "" {
                isPristineBlank = true
            }
        }
        if let selection = state?.selection, let focus = selection["focus"] as? [String: Any] {
            let previous = story
            caret = await readCaret(focus)
            if let caret { story = EditingStory(caret: caret) }
            // A new header may not be drawn on any page yet.
            else if (focus["cellPath"] as? [Any])?.isEmpty != false { story = nil }
            else { story = previous }
            var request: [String: Any] = ["selection": selection]
            if let story { request["page"] = story.page }
            if let anchor = selection["anchor"] as? NSDictionary, !anchor.isEqual(to: focus) {
                selectionRects = (try? await send("selectionRects", request)["rects"] as? [[String: Any]]) ?? []
                cells = nil
            } else { selectionRects = [] }
            // An edit ends the choice of cells, since rows or columns may have moved.
            if let cells, cells.revision == state?.revision { selectionRects = cells.rects } else { cells = nil }
            ime = try? NativeImeSnapshot(json: await send("imeEditContext")["context"] as? [String: Any] ?? [:])
        } else { caret = nil; ime = nil; selectionRects = []; story = nil; cells = nil }
        if let ime, let marked = ime.preedit, let anchor = ime.position(atUTF16: marked.location),
           let focus = ime.position(atUTF16: NSMaxRange(marked)), marked.length > 0 {
            markedRects = (try? await send("selectionRects", ["selection": ["anchor": anchor, "focus": focus]])["rects"] as? [[String: Any]]) ?? []
        } else { markedRects = [] }
        if !closing && !Task.isCancelled { didChange?() }
    }

    /// A header is drawn on many pages. Keep the caret on the one being edited.
    private func readCaret(_ focus: [String: Any]) async -> [String: Any]? {
        if let story, let pages = state?.pageCount, story.contains(focus) {
            let page = min(story.page, max(0, pages - 1))
            if let reply = try? await send("caretRect", ["position": focus, "page": page]) {
                return reply["caret"] as? [String: Any]
            }
        }
        return try? await send("caretRect", ["position": focus])["caret"] as? [String: Any]
    }

    func adopt(_ reply: [String: Any]) async throws {
        if let outcome = reply["outcome"] as? [String: Any], outcome["documentChanged"] as? Bool == true {
            isPristineBlank = false
        }
        preferredX = reply["preferredX"] ?? NSNull()
        // info owns both the monotonic revision and the undo checkpoint's dirty flag.
        try await refresh()
    }

    public func query(_ op: String, _ arguments: [String: Any] = [:]) async throws -> [String: Any] {
        try await queued { [self] in try await send(op, arguments) }
    }

    func supportsPageContent(_ kind: NativePageContentKind) -> Bool {
        state?.pageCountComplete == true && (kind == .watermark ? watermarkEdit : headerFooterEdit)
    }

    func requirePageContentContext(_ expected: NativeDocumentState) throws -> NativeDocumentState {
        guard let state, expected.matchesPageContentContext(state) else {
            throw RhwpNativeHostError.failed(code: "staleTarget", message: "문서가 바뀌었습니다. 편집할 쪽을 다시 선택해 주세요.")
        }
        return state
    }

    func pageContent(_ kind: NativePageContentKind, page: Int, expected: NativeDocumentState) async throws -> NativePageContentEdit {
        try await queued { [self] in
            let state = try requirePageContentContext(expected)
            guard state.compositionID == nil, supportsPageContent(kind), (0..<state.pageCount).contains(page) else {
                throw RhwpNativeHostError.invalidResponse
            }
            let op = kind == .watermark ? "watermark" : "headerFooter"
            var arguments: [String: Any] = ["page": page]
            if kind != .watermark { arguments["isHeader"] = kind == .header }
            let reply = try await send(op, arguments)
            guard reply["kind"] as? String == op, let payload = reply[op] as? [String: Any] else {
                throw RhwpNativeHostError.invalidResponse
            }
            return try NativePageContentEdit(kind: kind, page: page, state: state, payload: payload)
        }
    }

    func applyPageContent(_ original: NativePageContentEdit, drafts: [Int: String]) async throws {
        guard let command = try original.command(drafts: drafts) else { return }
        try await queued { [self] in
            let state = try requirePageContentContext(original.state)
            guard state.compositionID == nil else {
                throw RhwpNativeHostError.failed(code: "invalidState", message: "본문 입력을 마친 뒤 편집 모드를 다시 열어 주세요.")
            }
            if state.selection == nil {
                guard let start = original.startPosition else {
                    throw RhwpNativeHostError.failed(code: "invalidState", message: "현재 쪽에서 편집을 시작할 수 없습니다.")
                }
                try await adopt(send("beginEdit", ["selection": ["anchor": start, "focus": start]]))
            }
            try await adopt(send("executeCommand", ["command": command]))
        }
    }

    /// Bounded read-only geometry for Cocoa text-input callbacks with synchronous
    /// return values. An occupied owner returns immediately; the cached caret
    /// remains available during background layout.
    func inputGeometry(_ op: String, _ arguments: [String: Any]) -> [String: Any]? {
        guard (op == "hitTest" || op == "caretRect"), !closing, let state, state.pageCountComplete else { return nil }
        var command = arguments
        command["op"] = op
        command["target"] = state.target
        return owner.geometry(command)
    }

    public func edit(_ op: String, _ arguments: [String: Any] = [:]) async throws {
        try await submitEdit(op, arguments).value
    }

    /// Enqueue synchronously from NSTextInputClient callbacks, so successive
    /// key/IME events retain their event order before their Tasks start running.
    public func submitEdit(_ op: String, _ arguments: [String: Any] = [:]) -> Task<Void, Error> {
        enqueue { [self] in
            var arguments = arguments
            // Up and down keep the column the caret started from.
            if var command = arguments["command"] as? [String: Any],
               ["moveUp", "moveDown"].contains(command["command"] as? String) {
                command["preferredX"] = preferredX
                arguments["command"] = command
            }
            try await adopt(send(op, arguments))
        }
    }

    public func text(_ text: String, marked: Bool = false, replacement: NSRange? = nil,
                     selected: NSRange? = nil) async throws {
        try await submitText(text, marked: marked, replacement: replacement, selected: selected).value
    }

    public func submitText(_ text: String, marked: Bool = false, replacement: NSRange? = nil,
                           selected: NSRange? = nil) -> Task<Void, Error> {
        enqueue { [self] in
            let response = try await send("imeEditContext")
            let expected = try NativeImeSnapshot(json: response["context"] as? [String: Any] ?? [:])
            let range = replacement ?? expected.preedit ?? expected.selection
            try NativeImeSnapshot.validate(range, in: expected.text)
            let chosen = selected ?? NSRange(location: text.utf16.count, length: 0)
            try NativeImeSnapshot.validate(chosen, in: text)
            let delta: [String: Any] = ["range": ["start": range.location, "end": NSMaxRange(range)], "text": text]
            let selection = ["anchor": range.location + chosen.location, "focus": range.location + NSMaxRange(chosen)]
            let edit: [String: Any]
            if marked && expected.preedit == nil {
                // Start the native preview at the selected range in a single
                // transaction, including when Cocoa replaces an existing word.
                edit = ["kind": "commit", "replacement": [
                    "range": ["start": range.location, "end": range.location], "text": ""],
                    "preedit": ["replacement": delta, "selection": selection]]
            } else {
                edit = ["kind": marked ? "continue" : "commit", "replacement": delta, "selection": selection]
            }
            try await adopt(send("applyImeEdit", ["expected": expected.json, "edit": edit]))
        }
    }

    public func finishComposition(cancel: Bool = false) async throws {
        try await submitCompositionEnd(cancel: cancel).value
    }

    public func submitCompositionEnd(cancel: Bool = false) -> Task<Void, Error> {
        enqueue { [self] in
            if let composition = state?.compositionID {
                try await adopt(send(cancel ? "cancelComposition" : "commitComposition", ["compositionId": composition]))
            }
        }
    }


    public func submitSelection(page: Int, x: Double, y: Double, extend: Bool,
                                unit: String? = nil) -> Task<Void, Error> {
        submitSelection(page: page, x: x, y: y, extend: extend, unit: unit, expected: nil)
    }

    func submitSelection(page: Int, x: Double, y: Double, extend: Bool, unit: String?,
                         expected: NativeDocumentState?) -> Task<Void, Error> {
        enqueue { [self] in
            if let expected { _ = try requirePageContentContext(expected) }
            try await finishCompositionNow()
            if let expected { _ = try requirePageContentContext(expected) }
            let dragged = extend ? state?.selection?["anchor"] as? [String: Any] : nil
            var request: [String: Any] = ["page": page, "x": x, "y": y]
            if let story {
                request["headerFooter"] = story.isHeaderFooter
                // A drag that began in a header or note stays inside it.
                if let dragged, story.depth(dragged) == 0 { request["within"] = dragged }
            }
            let hit = try await send("hitTest", request)
            guard let position = (hit["hit"] as? [String: Any])?["position"] as? [String: Any] else {
                throw RhwpNativeHostError.invalidResponse
            }
            if let dragged, EditingCells.areInOneTable(dragged, position) {
                return try await selectCells(page: page, from: dragged, to: position)
            }
            cells = nil
            let anchor = dragged ?? position
            let selection: [String: Any] = ["anchor": anchor, "focus": position]
            try await adopt(send(state?.selection == nil ? "beginEdit" : "setSelection", ["selection": selection]))
            if let unit {
                try await adopt(send("executeCommand", ["command": ["command": "selectTextUnit", "unit": unit, "position": position]]))
            }
        }
    }

    public func submitToggle(_ property: String) -> Task<Void, Error> {
        enqueue { [self] in
            try await finishCompositionNow()
            guard let state, let selection = state.selection else { throw RhwpNativeHostError.invalidResponse }
            let reply = try await send("selectionFormatting", ["selection": selection, "fontGeneration": state.fontGeneration])
            let value = ((reply["formatting"] as? [String: Any])?[property] as? [String: Any])?["value"] as? Bool ?? false
            try await adopt(send("executeCommand", ["command": ["command": "formatCharacters", property: !value]]))
        }
    }

    public func submitCopy(cut: Bool, consume: @escaping ([String: Any]) throws -> Void) -> Task<Void, Error> {
        enqueue { [self] in
            try await finishCompositionNow()
            guard let state, let selection = state.selection else { throw RhwpNativeHostError.invalidResponse }
            if clipboardFragmentLimit > 0 {
                let source: [String: Any] = ["kind": "text", "selection": selection]
                let reply = try await send("copyFragment", ["source": source])
                guard var payload = reply["payload"] as? [String: Any], let data = reply["data"] as? Data,
                      !data.isEmpty, data.count <= clipboardFragmentLimit else { throw RhwpNativeHostError.invalidResponse }
                payload["fragment"] = data
                try consume(payload)
                if cut {
                    try await adopt(submit(["op": "removeFragment", "target": state.target, "source": source]))
                }
            } else {
                let reply = try await send("copySelection")
                guard let payload = reply["payload"] as? [String: Any] else { throw RhwpNativeHostError.invalidResponse }
                try consume(payload)
                if cut { try await adopt(send("cutSelection")) }
            }
        }
    }

    public func submitPasteFragment(_ data: Data) -> Task<Void, Error> {
        enqueue { [self] in
            try await finishCompositionNow()
            guard let state, !data.isEmpty, data.count <= clipboardFragmentLimit else {
                throw RhwpNativeHostError.failed(code: "invalidArgument", message: "문서 조각의 크기가 올바르지 않습니다.")
            }
            let result = try await owner.request(["op": "workerPasteFragment", "target": state.target], data: data)
            try await adopt(result)
        }
    }

    var tileSamplingBorder: Int { samplingBorder }

    // Like raster, this read must not wait behind the still-opening editor.
    // Limit the request to ready pages in the current viewport.
    func pageSizes(from first: Int, count: Int, expected: NativeDocumentState) async throws -> [CGSize] {
        try await readPageSizes(from: first, count: count, expected: expected, request: send)
    }

    func readPageSizes(from first: Int, count: Int, expected: NativeDocumentState,
                       request: (String, [String: Any]) async throws -> [String: Any]) async throws -> [CGSize] {
        guard !closing, !Task.isCancelled, expected.matchesLayout(state) else { throw CancellationError() }
        guard (0..<expected.pageCount).contains(first), count > 0 else { throw RhwpNativeHostError.invalidResponse }
        let limit = min(count, expected.pageCount - first, max(1, pageSizeLimit))

        func validate(_ reply: [String: Any]) throws {
            guard !closing, !Task.isCancelled, expected.matchesLayout(state),
                  let target = reply["target"] as? [String: Any],
                  try nativeNumber(target, "documentId") == expected.documentID,
                  try nativeNumber(target, "revision") == expected.revision else { throw CancellationError() }
        }
        func parseSize(_ size: [String: Any]) throws -> CGSize {
            guard let width = size["width"] as? Double, let height = size["height"] as? Double,
                  width.isFinite, height.isFinite, width > 0, height > 0 else { throw RhwpNativeHostError.invalidResponse }
            return CGSize(width: width, height: height)
        }
        if pageSizeLimit > 0 {
            do {
                let reply = try await request("pageSizes", ["firstPage": first, "pageCount": limit])
                try validate(reply)
                guard reply["kind"] as? String == "pageSizes", try nativeInt(reply, "firstPage") == first,
                      let batch = reply["sizes"] as? [[String: Any]], batch.count == limit
                else { throw RhwpNativeHostError.invalidResponse }
                return try batch.map(parseSize)
            } catch is CancellationError {
                throw CancellationError()
            } catch {
                // A later sheet may be unavailable even when the visible one is valid.
                // Retry only that first sheet, once, against the same layout.
                guard !closing, !Task.isCancelled, expected.matchesLayout(state) else { throw CancellationError() }
                guard limit > 1 else { throw error }
            }
        }
        let reply = try await request("pageSize", ["page": first])
        try validate(reply)
        guard reply["kind"] as? String == "pageSize", try nativeInt(reply, "page") == first,
              let size = reply["size"] as? [String: Any] else { throw RhwpNativeHostError.invalidResponse }
        return [try parseSize(size)]
    }

    public func raster(page: Int, x: Double, y: Double, width: Double, height: Double,
                       scale: Double, displayTile: Bool = false) async throws -> NativeRasterFrame {
        try Task.checkCancellation()
        guard let before = state, (0..<before.pageCount).contains(page) else { throw RhwpNativeHostError.invalidResponse }
        var arguments: [String: Any] = ["page": page, "fontGeneration": before.fontGeneration,
            "region": ["x": x, "y": y, "width": width, "height": height], "scale": scale]
        if displayTile && samplingBorder != 0 { arguments["samplingBorder"] = samplingBorder }
        let frame = try await send("renderTiledRegion", arguments)
        guard !closing, !Task.isCancelled, before.matchesLayout(state), frame["kind"] as? String != "skipped"
        else { throw CancellationError() }
        guard frame["kind"] as? String == "frame" else { throw RhwpNativeHostError.invalidResponse }
        let generation = frame["layoutGeneration"] == nil ? 0 : try nativeNumber(frame, "layoutGeneration")
        guard try nativeNumber(frame, "documentId") == before.documentID,
              try nativeNumber(frame, "revision") == before.revision,
              try nativeNumber(frame, "fontGeneration") == before.fontGeneration,
              generation == before.layoutGeneration else { throw CancellationError() }
        let width = try nativeInt(frame, "width"), height = try nativeInt(frame, "height")
        let stride = try nativeInt(frame, "stride"), length = try nativeInt(frame, "byteLength")
        let (expected, overflow) = height.multipliedReportingOverflow(by: stride)
        guard width > 0, width <= 32_768, height > 0, height <= 32_768, stride >= width * 4,
              !overflow, expected == length else { throw RhwpNativeHostError.invalidBufferLength }
        guard let pixels = frame["data"] as? Data, pixels.count == length,
              frame["pixelFormat"] as? String == "rgba8Premultiplied", frame["colorSpace"] as? String == "srgb"
        else { throw RhwpNativeHostError.invalidBufferLength }
        return NativeRasterFrame(pixels: pixels, width: width, height: height, stride: stride,
            originX: frame["originX"] as? Int ?? Int((x * scale).rounded(.down)),
            originY: frame["originY"] as? Int ?? Int((y * scale).rounded(.down)), scale: scale,
            revision: before.revision, layoutGeneration: generation)
    }

    /// Export the current revision without acknowledging a native document save.
    public func exportDocumentPDF() async throws -> Data {
        try await queued { [self] in
            try await finishCompositionNow()
            guard pdfOutputLimit > 0 else {
                throw RhwpNativeHostError.failed(code: "unsupported", message: "이 문서 엔진은 문서 전체 PDF 출력을 지원하지 않습니다.")
            }
            guard let state, state.pageCount > 0 else { throw RhwpNativeHostError.invalidResponse }
            let result = try await send("exportDocumentPdf", [
                "fontGeneration": state.fontGeneration, "maxOutputBytes": pdfOutputLimit,
            ])
            guard result["kind"] as? String == "exportedPdf",
                  let target = result["target"] as? [String: Any],
                  try nativeNumber(target, "documentId") == state.documentID,
                  try nativeNumber(target, "revision") == state.revision,
                  try nativeNumber(result, "fontGeneration") == state.fontGeneration,
                  try nativeInt(result, "firstPage") == 0,
                  try nativeInt(result, "pageCount") == state.pageCount,
                  let data = result["data"] as? Data, data.count <= pdfOutputLimit,
                  try nativeInt(result, "byteLength") == data.count,
                  data.starts(with: "%PDF-".utf8), data.suffix(32).range(of: Data("%%EOF".utf8)) != nil
            else { throw RhwpNativeHostError.invalidResponse }
            return data
        }
    }

    public func save(format: String, confirmLoss: @escaping (Int) async -> Bool = { _ in false },
                     write: @escaping (Data) async throws -> Void) async throws {
        try await queued { [self] in
            try await finishCompositionNow()
            let prepared = try await send("prepareSave", ["format": format])
            guard let state, let token = prepared["token"] else { throw RhwpNativeHostError.invalidResponse }
            let transaction: [String: Any] = ["documentId": state.documentID, "token": token]
            do {
                guard let data = prepared["data"] as? Data else { throw RhwpNativeHostError.invalidResponse }
                guard let report = prepared["report"] as? [String: Any],
                      report["schemaVersion"] as? Int == 1, let losses = report["count"] as? Int,
                      losses >= 0 else { throw RhwpNativeHostError.invalidResponse }
                if losses > 0, await !confirmLoss(losses) { throw CocoaError(.userCancelled) }
                try await write(data)
                _ = try await submit(transaction.merging(["op": "acknowledgeSave"]) { _, value in value })
            } catch {
                _ = try? await submit(transaction.merging(["op": "cancelSave"]) { _, value in value })
                throw error
            }
            isUntitled = false
            try await refresh()
        }
    }

    func finishCompositionNow() async throws {
        if let composition = state?.compositionID {
            try await adopt(send("commitComposition", ["compositionId": composition]))
        }
    }

    /// Wait for input callbacks already delivered by the operating system.
    public func drainInput() async { await inputTail?.value }

    public func close() async throws {
        if let closeTask { return try await closeTask.value }
        closing = true
        opening?.cancel()
        didChange = nil
        let task = Task { [owner] in try await owner.close() }
        closeTask = task
        try await task.value
    }
}
