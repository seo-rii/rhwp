#if canImport(AppKit)
import AppKit

@MainActor final class RhwpPageContentEditor: NSScrollView, NSTextViewDelegate {
    let original: NativePageContentEdit
    let text = NSTextView(frame: .zero)
    let paragraphs = NSPopUpButton()
    let draftUndo = UndoManager()
    var onChange: (() -> Void)?
    var onCancel: (() -> Void)?
    private var drafts: [Int: String] = [:]
    private var selected = 0
    private let canEdit: Bool
    var isApplying = false { didSet { updateAccess() } }

    init(_ original: NativePageContentEdit) {
        self.original = original
        canEdit = original.state.selection != nil || original.startPosition != nil
        super.init(frame: .zero)
        borderType = .bezelBorder
        hasVerticalScroller = true
        autohidesScrollers = true
        text.isRichText = false
        text.allowsUndo = true
        text.isAutomaticQuoteSubstitutionEnabled = false
        text.isAutomaticDashSubstitutionEnabled = false
        text.isAutomaticTextReplacementEnabled = false
        text.isAutomaticSpellingCorrectionEnabled = false
        text.textContainerInset = CGSize(width: 4, height: 3)
        text.isVerticallyResizable = true
        text.autoresizingMask = [.width]
        text.textContainer?.widthTracksTextView = true
        text.delegate = self
        documentView = text
        if original.paragraphs.count > 1 {
            paragraphs.addItems(withTitles: original.paragraphs.enumerated().map { index, paragraph in
                "문단 \(index + 1)" + (paragraph.editable ? "" : " (읽기 전용)")
            })
            paragraphs.setAccessibilityLabel("편집할 문단")
            paragraphs.target = self
            paragraphs.action = #selector(selectPageContentParagraph(_:))
        }
        selected = original.paragraphs.firstIndex(where: \.editable) ?? 0
        if paragraphs.numberOfItems > 0 { paragraphs.selectItem(at: selected) }
        loadSelectedParagraph()
    }

    required init?(coder: NSCoder) { nil }

    var hasChanges: Bool {
        currentDrafts.contains { index, draft in draft != original.paragraphs[index].text }
    }

    var currentDrafts: [Int: String] {
        var values = drafts
        if canEdit, original.paragraphs[selected].editable { values[selected] = text.string }
        return values
    }

    override func tile() {
        super.tile()
        text.minSize = CGSize(width: 0, height: contentSize.height)
        if text.frame.width != contentSize.width { text.setFrameSize(CGSize(width: contentSize.width, height: text.frame.height)) }
    }

    func finishComposition() {
        if text.hasMarkedText() { text.unmarkText() }
    }

    func textDidChange(_ notification: Notification) { onChange?() }

    func undoManager(for view: NSTextView) -> UndoManager? { draftUndo }

    func textView(_ textView: NSTextView, doCommandBy commandSelector: Selector) -> Bool {
        if commandSelector == #selector(NSResponder.cancelOperation(_:)), !text.hasMarkedText() {
            onCancel?()
            return true
        }
        if original.kind == .watermark, commandSelector == #selector(NSResponder.insertNewline(_:)), !text.hasMarkedText() {
            return true
        }
        return false
    }

    @objc private func selectPageContentParagraph(_ sender: NSPopUpButton) {
        let index = sender.indexOfSelectedItem
        guard original.paragraphs.indices.contains(index), index != selected else { return }
        finishComposition()
        drafts = currentDrafts
        selected = index
        loadSelectedParagraph()
        window?.makeFirstResponder(text)
        onChange?()
    }

    private func loadSelectedParagraph() {
        text.string = drafts[selected] ?? original.paragraphs[selected].text
        text.font = .systemFont(ofSize: NSFont.systemFontSize)
        text.setSelectedRange(NSRange(location: 0, length: 0))
        draftUndo.removeAllActions()
        updateAccess()
    }

    private func updateAccess() {
        let editable = canEdit && original.paragraphs[selected].editable
        text.isEditable = editable && !isApplying
        paragraphs.isEnabled = !isApplying
        let label = paragraphs.numberOfItems > 1 ? "문단 \(selected + 1)" : original.kind.title
        text.setAccessibilityLabel(editable ? label : label + " (읽기 전용)")
    }
}
#endif
