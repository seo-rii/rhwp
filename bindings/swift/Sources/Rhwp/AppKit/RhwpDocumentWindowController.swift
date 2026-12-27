#if canImport(AppKit)
import AppKit

@MainActor final class RhwpDocumentWindowController: NSWindowController, NSToolbarDelegate, NSMenuItemValidation {
    weak var file: RhwpDocument?
    let canvas = RhwpDocumentCanvas()
    let scroll = NSScrollView()
    private let status = NSTextField(labelWithString: "문서를 여는 중…")
    private var errorText: String?
    private static let fragmentType = NSPasteboard.PasteboardType("org.rhwp.clipboard.fragment.v1")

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
        root.addSubview(scroll); root.addSubview(status)
        status.font = .systemFont(ofSize: NSFont.smallSystemFontSize)
        status.textColor = .secondaryLabelColor
        status.lineBreakMode = .byTruncatingTail
        scroll.translatesAutoresizingMaskIntoConstraints = false
        status.translatesAutoresizingMaskIntoConstraints = false
        NSLayoutConstraint.activate([
            scroll.leadingAnchor.constraint(equalTo: root.leadingAnchor),
            scroll.trailingAnchor.constraint(equalTo: root.trailingAnchor),
            scroll.topAnchor.constraint(equalTo: root.topAnchor),
            scroll.bottomAnchor.constraint(equalTo: status.topAnchor, constant: -4),
            status.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 12),
            status.trailingAnchor.constraint(lessThanOrEqualTo: root.trailingAnchor, constant: -12),
            status.bottomAnchor.constraint(equalTo: root.bottomAnchor, constant: -4)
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
        canvas.invalidate()
    }

    func documentChanged() {
        errorText = nil
        canvas.documentChanged()
        canvas.setAccessibilityValue(file?.session?.ime?.text ?? "")
        updateStatus()
    }

    @objc private func viewportChanged() {
        canvas.refreshViewport()
        updateStatus()
    }

    func report(_ error: Error) {
        errorText = error.localizedDescription
        updateStatus()
        NSAccessibility.post(element: status, notification: .valueChanged)
    }

    private func updateStatus() {
        if let errorText { status.stringValue = errorText; return }
        guard let count = file?.session?.state?.pageCount else { return }
        let y = canvas.visibleRect.midY
        let page = canvas.pageRects.firstIndex(where: { $0.maxY >= y }).map { $0 + 1 } ?? max(1, count)
        status.stringValue = "\(page) / \(count)쪽     \(Int((scroll.magnification * 100).rounded()))%"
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

    @objc private func saveFromToolbar(_ sender: Any?) { file?.save(sender) }
    @objc func undoEdit(_ sender: Any?) { perform("undo") }
    @objc func redoEdit(_ sender: Any?) { perform("redo") }
    @objc func selectAllText(_ sender: Any?) { perform("executeCommand", ["command": ["command": "selectAll"]]) }
    @objc func boldEdit(_ sender: Any?) { toggle("bold") }
    @objc func italicEdit(_ sender: Any?) { toggle("italic") }
    @objc func underlineEdit(_ sender: Any?) { toggle("underline") }
    @objc func zoomIn(_ sender: Any?) { zoom(scroll.magnification * 1.2) }
    @objc func zoomOut(_ sender: Any?) { zoom(scroll.magnification / 1.2) }
    @objc func resetZoom(_ sender: Any?) { zoom(1) }
    @objc func cutText(_ sender: Any?) { copy(cut: true) }
    @objc func copyText(_ sender: Any?) { copy(cut: false) }
    @objc func pasteText(_ sender: Any?) {
        let pasteboard = NSPasteboard.general
        if let session = file?.session, session.clipboardFragmentLimit > 0, let data = pasteboard.data(forType: Self.fragmentType) {
            canvas.observe(session.submitPasteFragment(data), reveal: true)
        } else if let html = pasteboard.string(forType: .html) { perform("pasteHtml", ["html": html]) }
        else if let text = pasteboard.string(forType: .string) { perform("pasteText", ["text": text]) }
    }

    private func copy(cut: Bool) {
        guard let session = file?.session else { return }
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
        guard let session = file?.session else { return }
        if canvas.hasMarkedText() { canvas.unmarkText() }
        canvas.observe(session.submitEdit(operation, arguments), reveal: true)
    }

    private func toggle(_ property: String) {
        guard let session = file?.session else { return }
        canvas.observe(session.submitToggle(property))
    }

    private func zoom(_ value: CGFloat) {
        let center = CGPoint(x: canvas.visibleRect.midX, y: canvas.visibleRect.midY)
        scroll.setMagnification(min(scroll.maxMagnification, max(scroll.minMagnification, value)), centeredAt: center)
    }

    func validateMenuItem(_ item: NSMenuItem) -> Bool {
        switch item.action {
        case #selector(undoEdit(_:)): return file?.session?.state?.canUndo == true
        case #selector(redoEdit(_:)): return file?.session?.state?.canRedo == true
        case #selector(copyText(_:)), #selector(cutText(_:)): return file?.session?.selectionRects.isEmpty == false
        case #selector(pasteText(_:)): return file?.session?.state?.selection != nil && NSPasteboard.general.availableType(from: [Self.fragmentType, .string, .html]) != nil
        case #selector(boldEdit(_:)), #selector(italicEdit(_:)), #selector(underlineEdit(_:)), #selector(selectAllText(_:)):
            return file?.session?.state?.selection != nil
        default: return true
        }
    }
}
#endif
