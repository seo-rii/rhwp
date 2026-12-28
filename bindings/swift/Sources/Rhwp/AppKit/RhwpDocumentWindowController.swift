#if canImport(AppKit)
import AppKit

@MainActor final class RhwpDocumentWindowController: NSWindowController, NSToolbarDelegate, NSMenuItemValidation {
    weak var file: RhwpDocument?
    let canvas = RhwpDocumentCanvas()
    let scroll = NSScrollView()
    private let status = NSTextField(labelWithString: "문서를 여는 중…")
    private let modeControls = NSStackView()
    private lazy var modeApply = NSButton(title: "적용", target: self, action: #selector(applyPageContent(_:)))
    private lazy var modeCancel = NSButton(title: "취소", target: self, action: #selector(cancelPageContent(_:)))
    private(set) var pageContent: RhwpPageContentEditor?
    private var pageContentRequest: Task<Void, Never>?
    private var pageContentApply: Task<Void, Error>?
    var isSelectingPageContent: Bool { pageContentRequest != nil || pageContent != nil }
    var hasPageContentDraft: Bool { pageContent?.hasChanges == true }
    /// Shown in place of the page number until the document changes.
    private var notice: String?
    /// Objects picked one by one for a group.
    var groupedObjects: [EditingObject] = []
    var editingDialog: RhwpEditingDialog?
    static let fragmentType = NSPasteboard.PasteboardType("org.rhwp.clipboard.fragment.v1")

    init(document: RhwpDocument) {
        file = document
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 920, height: 760),
                              styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)
        super.init(window: window)
        window.minSize = NSSize(width: 420, height: 340)
        window.toolbarStyle = .unifiedCompact
        window.isReleasedWhenClosed = false
        window.tabbingMode = .preferred
        canvas.editor = self
        canvas.setAccessibilityElement(true)
        canvas.setAccessibilityRole(.textArea)
        canvas.setAccessibilityLabel("문서 편집 영역")
        scroll.documentView = canvas
        scroll.hasVerticalScroller = true
        scroll.hasHorizontalScroller = true
        scroll.autohidesScrollers = true
        scroll.allowsMagnification = true
        scroll.minMagnification = 0.35
        scroll.maxMagnification = 4
        scroll.contentView.postsBoundsChangedNotifications = true
        NotificationCenter.default.addObserver(self, selector: #selector(viewportChanged),
            name: NSView.boundsDidChangeNotification, object: scroll.contentView)
        let root = NSView()
        window.contentView = root
        let footer = NSStackView(views: [status, modeControls])
        footer.orientation = .horizontal
        footer.alignment = .centerY
        footer.spacing = 8
        modeControls.orientation = .horizontal
        modeControls.alignment = .centerY
        modeControls.isHidden = true
        modeApply.bezelStyle = .rounded
        modeCancel.bezelStyle = .rounded
        modeControls.addArrangedSubview(modeApply)
        modeControls.addArrangedSubview(modeCancel)
        root.addSubview(scroll); root.addSubview(footer)
        status.font = .systemFont(ofSize: NSFont.smallSystemFontSize)
        status.textColor = .secondaryLabelColor
        status.lineBreakMode = .byTruncatingTail
        scroll.translatesAutoresizingMaskIntoConstraints = false
        footer.translatesAutoresizingMaskIntoConstraints = false
        NSLayoutConstraint.activate([
            scroll.leadingAnchor.constraint(equalTo: root.leadingAnchor),
            scroll.trailingAnchor.constraint(equalTo: root.trailingAnchor),
            scroll.topAnchor.constraint(equalTo: root.topAnchor),
            scroll.bottomAnchor.constraint(equalTo: footer.topAnchor, constant: -4),
            footer.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 12),
            footer.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -12),
            footer.bottomAnchor.constraint(equalTo: root.bottomAnchor, constant: -4)
        ])
        let toolbar = NSToolbar(identifier: "RHWP.DocumentToolbar")
        toolbar.displayMode = .iconOnly
        toolbar.delegate = self
        toolbar.allowsUserCustomization = true
        toolbar.autosavesConfiguration = true
        window.toolbar = toolbar
        window.center()
        window.initialFirstResponder = canvas
    }

    required init?(coder: NSCoder) { nil }

    func invalidate() {
        NotificationCenter.default.removeObserver(self)
        pageContentRequest?.cancel()
        pageContentApply?.cancel()
        canvas.invalidate()
    }

    func documentChanged() {
        notice = nil
        canvas.documentChanged()
        canvas.setAccessibilityValue(file?.session?.ime?.text ?? "")
        updateStatus()
    }

    @objc private func viewportChanged() {
        canvas.refreshViewport()
        updateStatus()
    }

    func report(_ error: Error) {
        show(error.localizedDescription)
    }

    func show(_ text: String) {
        notice = text
        updateStatus()
        NSAccessibility.post(element: status, notification: .valueChanged)
    }

    /// The page in the middle of the window.
    var visiblePage: Int {
        let y = canvas.visibleRect.midY
        return canvas.pageRects.firstIndex(where: { $0.maxY >= y }) ?? max(0, canvas.pageRects.count - 1)
    }

    private func updateStatus() {
        if let notice { status.stringValue = notice; return }
        if let mode = pageContent {
            status.stringValue = "\(mode.original.kind.title) 편집 · \(mode.original.scope)"
            return
        }
        guard let session = file?.session, let state = session.state else { return }
        let count = state.pageCountComplete ? String(state.pageCount) : "?"
        var parts = ["\(visiblePage + 1) / \(count)쪽", "\(Int((scroll.magnification * 100).rounded()))%"]
        if let story = session.story { parts.append("\(story.title) 편집 중 (Esc로 본문)") }
        if let cells = session.cells { parts.append("셀 \(cells.count)개 선택") }
        status.stringValue = parts.joined(separator: "     ")
    }

    // An engine without in-place editing gets a text box over the page instead.
    @objc func editPageHeader(_ sender: Any?) {
        if editsStoriesInPlace { start(EditingRequest(name: "header")) } else { openPageContent(.header) }
    }
    @objc func editPageFooter(_ sender: Any?) {
        if editsStoriesInPlace { start(EditingRequest(name: "footer")) } else { openPageContent(.footer) }
    }
    private var editsStoriesInPlace: Bool { file?.session?.features.contains("storyTextEditing") == true }
    @objc func editPageWatermark(_ sender: Any?) { openPageContent(.watermark) }

    private func openPageContent(_ kind: NativePageContentKind) {
        guard let session = file?.session, session.supportsPageContent(kind), !isSelectingPageContent,
              window?.attachedSheet == nil, !canvas.pageRects.isEmpty else { return }
        if canvas.hasMarkedText() { canvas.unmarkText() }
        pageContentRequest = Task { @MainActor [weak self] in
            guard let self else { return }
            defer { pageContentRequest = nil }
            do {
                try await session.finishComposition()
                guard !Task.isCancelled, let displayed = canvas.displayedState, !canvas.pageRects.isEmpty else { return }
                let content = try await session.pageContent(kind, page: visiblePage, expected: displayed)
                if !Task.isCancelled { showPageContent(content) }
            } catch { if !Task.isCancelled { report(error) } }
        }
    }

    func editPageContentAtPoint(_ point: CGPoint, on page: Int) -> Bool {
        guard let session = file?.session, !isSelectingPageContent, window?.attachedSheet == nil else { return false }
        if editsStoriesInPlace {
            guard session.story == nil else { return false }
            if canvas.hasMarkedText() { canvas.unmarkText() }
            let entry = session.submitStoryEntry(page: page, x: point.x, y: point.y)
            canvas.observe(Task { @MainActor in
                guard try await !entry.value else { return }
                try await session.submitSelection(page: page, x: point.x, y: point.y, extend: false, unit: "word").value
            })
            return true
        }
        guard session.supportsPageContent(.header) else { return false }
        guard let displayed = canvas.displayedState else { return true }
        if canvas.hasMarkedText() { canvas.unmarkText() }
        pageContentRequest = Task { @MainActor [weak self] in
            guard let self else { return }
            defer { pageContentRequest = nil }
            for kind in [NativePageContentKind.header, .footer] {
                guard !Task.isCancelled, displayed.matchesPageContentContext(session.state) else { return }
                if let content = try? await session.pageContent(kind, page: page, expected: displayed),
                   !Task.isCancelled, let bounds = content.bounds, !bounds.isEmpty, bounds.contains(point) {
                    showPageContent(content)
                    return
                }
            }
            guard !Task.isCancelled, displayed.matchesPageContentContext(session.state) else { return }
            canvas.observe(session.submitSelection(page: page, x: point.x, y: point.y, extend: false,
                                                   unit: "word", expected: displayed))
        }
        return true
    }

    func cancelPageContentLookup() { pageContentRequest?.cancel() }

    private func showPageContent(_ content: NativePageContentEdit) {
        guard content.state.matchesPageContentContext(file?.session?.state),
              content.state.matchesPageContentContext(canvas.displayedState),
              canvas.pageRects.indices.contains(content.page) else { return }
        let mode = RhwpPageContentEditor(content)
        pageContent = mode
        mode.onChange = { [weak self] in self?.pageContentChanged() }
        mode.onCancel = { [weak self] in self?.cancelPageContent(nil) }
        if mode.paragraphs.numberOfItems > 1 { modeControls.insertArrangedSubview(mode.paragraphs, at: 0) }
        modeControls.isHidden = false
        canvas.addSubview(mode)
        canvas.positionPageContentEditor()
        canvas.setAccessibilityElement(false)
        window?.contentView?.layoutSubtreeIfNeeded()
        canvas.scrollToVisible(mode.frame.insetBy(dx: -8, dy: -6))
        canvas.needsDisplay = true
        window?.makeFirstResponder(mode.text)
        pageContentChanged()
    }

    private func pageContentChanged() {
        file?.refreshEditedStatus()
        notice = nil
        modeApply.isEnabled = hasPageContentDraft && pageContent?.isApplying == false
        modeCancel.isEnabled = pageContent?.isApplying == false
        updateStatus()
    }

    @objc private func applyPageContent(_ sender: Any?) {
        Task { @MainActor in
            do { try await commitPageContent() }
            catch { report(error) }
        }
    }

    @objc private func cancelPageContent(_ sender: Any?) {
        guard let mode = pageContent, !mode.isApplying else { return }
        dismissPageContent(mode)
    }

    func commitPageContent() async throws {
        if let pageContentApply { return try await pageContentApply.value }
        guard let mode = pageContent, let session = file?.session else { return }
        mode.finishComposition()
        let drafts = mode.currentDrafts
        if !mode.hasChanges { dismissPageContent(mode); return }
        mode.isApplying = true
        pageContentChanged()
        let work = Task { @MainActor in
            defer { pageContentApply = nil }
            do {
                try await session.applyPageContent(mode.original, drafts: drafts)
                dismissPageContent(mode)
            } catch {
                mode.isApplying = false
                pageContentChanged()
                throw error
            }
        }
        pageContentApply = work
        try await work.value
    }

    private func dismissPageContent(_ mode: RhwpPageContentEditor) {
        guard pageContent === mode else { return }
        pageContent = nil
        if mode.paragraphs.superview === modeControls {
            modeControls.removeArrangedSubview(mode.paragraphs)
            mode.paragraphs.removeFromSuperview()
        }
        mode.removeFromSuperview()
        modeControls.isHidden = true
        canvas.setAccessibilityElement(true)
        window?.makeFirstResponder(canvas)
        canvas.needsDisplay = true
        pageContentChanged()
    }

    private static let toolbarItems: [(String, String, String, Selector)] = [
        ("save", "저장", "square.and.arrow.down", #selector(saveFromToolbar(_:))),
        ("undo", "실행 취소", "arrow.uturn.backward", #selector(undoEdit(_:))),
        ("redo", "다시 실행", "arrow.uturn.forward", #selector(redoEdit(_:))),
        ("bold", "굵게", "bold", #selector(boldEdit(_:))),
        ("italic", "기울임", "italic", #selector(italicEdit(_:))),
        ("smaller", "축소", "minus.magnifyingglass", #selector(zoomOut(_:))),
        ("larger", "확대", "plus.magnifyingglass", #selector(zoomIn(_:)))
    ]

    func toolbarAllowedItemIdentifiers(_ toolbar: NSToolbar) -> [NSToolbarItem.Identifier] {
        Self.toolbarItems.map { NSToolbarItem.Identifier($0.0) } + [.space, .flexibleSpace]
    }
    func toolbarDefaultItemIdentifiers(_ toolbar: NSToolbar) -> [NSToolbarItem.Identifier] {
        ["save", "undo", "redo", "bold", "italic"].map { NSToolbarItem.Identifier($0) }
            + [.flexibleSpace, NSToolbarItem.Identifier("smaller"), NSToolbarItem.Identifier("larger")]
    }
    func toolbar(_ toolbar: NSToolbar, itemForItemIdentifier id: NSToolbarItem.Identifier,
                 willBeInsertedIntoToolbar flag: Bool) -> NSToolbarItem? {
        guard let definition = Self.toolbarItems.first(where: { $0.0 == id.rawValue }) else { return nil }
        let item = NSToolbarItem(itemIdentifier: id)
        item.label = definition.1; item.paletteLabel = definition.1; item.toolTip = definition.1
        item.image = NSImage(systemSymbolName: definition.2, accessibilityDescription: definition.1)
        item.target = self; item.action = definition.3
        return item
    }

    @objc private func saveFromToolbar(_ sender: Any?) {
        if file?.session?.state?.pageCountComplete == true { file?.save(sender) }
    }
    @objc func undoEdit(_ sender: Any?) {
        if let pageContent { pageContent.draftUndo.undo() } else { perform("undo") }
    }
    @objc func redoEdit(_ sender: Any?) {
        if let pageContent { pageContent.draftUndo.redo() } else { perform("redo") }
    }
    @objc func selectAllText(_ sender: Any?) {
        if let pageContent { pageContent.text.selectAll(sender) }
        else { perform("executeCommand", ["command": ["command": "selectAll"]]) }
    }
    @objc func boldEdit(_ sender: Any?) { toggle("bold") }
    @objc func italicEdit(_ sender: Any?) { toggle("italic") }
    @objc func underlineEdit(_ sender: Any?) { toggle("underline") }
    @objc func zoomIn(_ sender: Any?) { zoom(scroll.magnification * 1.2) }
    @objc func zoomOut(_ sender: Any?) { zoom(scroll.magnification / 1.2) }
    @objc func resetZoom(_ sender: Any?) { zoom(1) }
    @objc func cutText(_ sender: Any?) {
        if let pageContent { pageContent.text.cut(sender) } else { copy(cut: true) }
    }
    @objc func copyText(_ sender: Any?) {
        if let pageContent { pageContent.text.copy(sender) } else { copy(cut: false) }
    }
    @objc func pasteText(_ sender: Any?) {
        guard file?.session?.state?.pageCountComplete == true else { return }
        if let pageContent { pageContent.text.pasteAsPlainText(sender); return }
        let pasteboard = NSPasteboard.general
        if let session = file?.session, session.clipboardFragmentLimit > 0, let data = pasteboard.data(forType: Self.fragmentType) {
            canvas.observe(session.submitPasteFragment(data), reveal: true)
        } else if let session = file?.session, let html = pasteboard.string(forType: .html) {
            canvas.observe(session.submitPasteHTML(html), reveal: true)
        } else if let text = pasteboard.string(forType: .string) { perform("pasteText", ["text": text]) }
        else if let session = file?.session, let picture = Self.picture(in: pasteboard) {
            canvas.observe(session.submitPastePicture(picture), reveal: true)
        }
    }

    @objc func pastePlainText(_ sender: Any?) {
        guard file?.session?.state?.pageCountComplete == true, pageContent == nil,
              let text = NSPasteboard.general.string(forType: .string) else { return }
        perform("pasteText", ["text": text])
    }

    /// A screenshot is often TIFF only, which documents cannot hold.
    private static func picture(in pasteboard: NSPasteboard) -> Data? {
        if let png = pasteboard.data(forType: .png) { return png }
        guard let tiff = pasteboard.data(forType: .tiff) else { return nil }
        return NSBitmapImageRep(data: tiff)?.representation(using: .png, properties: [:])
    }

    private func copy(cut: Bool) {
        guard let session = file?.session, session.state?.pageCountComplete == true else { return }
        canvas.observe(session.submitCopy(cut: cut) { payload in
            let item = NSPasteboardItem()
            if let fragment = payload["fragment"] as? Data { item.setData(fragment, forType: Self.fragmentType) }
            if let text = payload["plainText"] as? String { item.setString(text, forType: .string) }
            if let html = payload["html"] as? String { item.setString(html, forType: .html) }
            let pasteboard = NSPasteboard.general
            guard !item.types.isEmpty else { throw RhwpNativeHostError.invalidResponse }
            pasteboard.clearContents()
            guard pasteboard.writeObjects([item]) else {
                throw RhwpNativeHostError.failed(code: "clipboard", message: "선택한 내용을 클립보드에 복사하지 못했습니다.")
            }
        })
    }

    private func perform(_ operation: String, _ arguments: [String: Any] = [:]) {
        guard !isSelectingPageContent, let session = file?.session, session.state?.pageCountComplete == true else { return }
        if canvas.hasMarkedText() { canvas.unmarkText() }
        canvas.observe(session.submitEdit(operation, arguments), reveal: true)
    }

    private func toggle(_ property: String) {
        guard !isSelectingPageContent, let session = file?.session, session.state?.pageCountComplete == true else { return }
        canvas.observe(session.submitToggle(property))
    }

    private func zoom(_ value: CGFloat) {
        let center = CGPoint(x: canvas.visibleRect.midX, y: canvas.visibleRect.midY)
        scroll.setMagnification(min(scroll.maxMagnification, max(scroll.minMagnification, value)), centeredAt: center)
    }

    func validateMenuItem(_ item: NSMenuItem) -> Bool {
        guard file?.session?.state?.pageCountComplete == true else {
            switch item.action {
            case #selector(zoomIn(_:)), #selector(zoomOut(_:)), #selector(resetZoom(_:)): return true
            default: return false
            }
        }
        if let mode = pageContent {
            switch item.action {
            case #selector(undoEdit(_:)): return !mode.isApplying && mode.draftUndo.canUndo
            case #selector(redoEdit(_:)): return !mode.isApplying && mode.draftUndo.canRedo
            case #selector(copyText(_:)): return mode.text.selectedRange().length > 0
            case #selector(cutText(_:)): return mode.text.isEditable && mode.text.selectedRange().length > 0
            case #selector(pasteText(_:)): return mode.text.isEditable && NSPasteboard.general.string(forType: .string) != nil
            case #selector(selectAllText(_:)): return !mode.text.string.isEmpty
            default: break
            }
        }
        switch item.action {
        case #selector(editPageHeader(_:)), #selector(editPageFooter(_:)):
            return !isSelectingPageContent && file?.session?.supportsPageContent(.header) == true
        case #selector(editPageWatermark(_:)):
            return !isSelectingPageContent && file?.session?.supportsPageContent(.watermark) == true
        case #selector(undoEdit(_:)): return file?.session?.state?.canUndo == true
        case #selector(redoEdit(_:)): return file?.session?.state?.canRedo == true
        case #selector(startEditingAction(_:)): return canStart(item)
        case #selector(copyText(_:)), #selector(cutText(_:)): return file?.session?.hasTextSelection == true
        case #selector(copyTable(_:)): return file?.session?.isInCell == true && (file?.session?.clipboardFragmentLimit ?? 0) > 0
        case #selector(pasteText(_:)):
            return file?.session?.state?.selection != nil
                && NSPasteboard.general.availableType(from: [Self.fragmentType, .string, .html, .png, .tiff]) != nil
        case #selector(pastePlainText(_:)):
            return !isSelectingPageContent && file?.session?.state?.selection != nil
                && NSPasteboard.general.string(forType: .string) != nil
        case #selector(boldEdit(_:)), #selector(italicEdit(_:)), #selector(underlineEdit(_:)), #selector(selectAllText(_:)):
            return !isSelectingPageContent && file?.session?.state?.selection != nil
        default: return true
        }
    }
}
#endif
