#if canImport(AppKit)
import AppKit

/// The dialog of one editing entry, shown as a sheet. It stays open until the
/// document has taken the change, so a refused value can be corrected.
@MainActor final class RhwpEditingDialog: NSObject {
    private let session: NativeDocumentSession
    private let action: EditingAction
    private let opened: EditingForm
    private let onClose: (_ applied: Bool) -> Void
    private let panel = NSPanel(contentRect: NSRect(x: 0, y: 0, width: 400, height: 200),
                                styleMask: [.titled], backing: .buffered, defer: true)
    private let message = NSTextField(wrappingLabelWithString: "")
    private var form: EditingFormValues
    private var inputs: [EditingInput] = []
    private let rows: [EditingValue]
    private var rowInputs: [NSTextField] = []
    private var buttons: [NSButton] = []

    init(_ opened: EditingForm, action: EditingAction, session: NativeDocumentSession,
         onClose: @escaping (_ applied: Bool) -> Void) {
        self.session = session
        self.action = action
        self.opened = opened
        self.onClose = onClose
        form = EditingFormValues(action.inputs, choices: EditingCatalog.shared.choices, scope: opened.scope)
        rows = action.repeated == nil ? [] : opened.scope.at("rows")?.list ?? []
        super.init()
        layout()
    }

    func present(on window: NSWindow) {
        window.beginSheet(panel)
    }

    private func layout() {
        let grid = NSGridView(numberOfColumns: 2, rows: 0)
        grid.rowSpacing = 8
        grid.columnSpacing = 10
        grid.column(at: 0).xPlacement = .trailing
        grid.column(at: 1).xPlacement = .leading
        func add(_ label: String?, _ view: NSView, multiline: Bool = false) {
            let title = label.map { NSTextField(labelWithString: $0) } ?? NSGridCell.emptyContentView
            let row = grid.addRow(with: [title, view])
            row.rowAlignment = multiline ? .none : .firstBaseline
        }
        for (field, text) in zip(form.fields, form.texts) {
            let input = EditingInput(field, text: text)
            inputs.append(input)
            // A check box carries its own label.
            add(field.kind == .check ? nil : field.label, input.view, multiline: field.kind == .lines || field.kind == .chart)
        }
        if let repeated = action.repeated {
            for row in rows {
                let field = NSTextField(string: row.at(repeated.value)?.text ?? "")
                let label = EditingAction.rowLabel(row, [repeated.label])
                field.setAccessibilityLabel(label)
                field.widthAnchor.constraint(equalToConstant: 260).isActive = true
                rowInputs.append(field)
                add(label, field)
            }
        }

        let content = FlippedView()
        let scroll = NSScrollView()
        scroll.documentView = content
        scroll.drawsBackground = false
        scroll.hasVerticalScroller = true
        scroll.autohidesScrollers = true
        content.addSubview(grid)
        message.textColor = .systemRed
        message.isHidden = true
        let cancel = NSButton(title: "취소", target: self, action: #selector(cancel(_:)))
        cancel.keyEquivalent = "\u{1b}"
        buttons = action.send == nil
            ? action.buttons.enumerated().map { index, item in button(item.label, tag: index, destructive: item.destructive == true) }
            : [button("확인", tag: 0, destructive: false)]
        buttons.first?.keyEquivalent = "\r"
        let footer = NSStackView(views: [cancel] + buttons.reversed())
        footer.orientation = .horizontal
        let title = NSTextField(labelWithString: action.title)
        title.font = .boldSystemFont(ofSize: NSFont.systemFontSize)
        let root = NSView()
        panel.contentView = root
        panel.title = action.title
        for view in [title, scroll, message, footer] {
            view.translatesAutoresizingMaskIntoConstraints = false
            root.addSubview(view)
        }
        content.translatesAutoresizingMaskIntoConstraints = false
        grid.translatesAutoresizingMaskIntoConstraints = false
        let size = grid.fittingSize
        NSLayoutConstraint.activate([
            title.topAnchor.constraint(equalTo: root.topAnchor, constant: 16),
            title.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 20),
            scroll.topAnchor.constraint(equalTo: title.bottomAnchor, constant: 12),
            scroll.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 20),
            scroll.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -12),
            // Room for the scroll bar beside a long form.
            scroll.widthAnchor.constraint(equalToConstant: max(320, size.width + 24)),
            scroll.heightAnchor.constraint(equalToConstant: min(460, size.height + 8)),
            content.topAnchor.constraint(equalTo: scroll.contentView.topAnchor),
            content.leadingAnchor.constraint(equalTo: scroll.contentView.leadingAnchor),
            content.widthAnchor.constraint(equalToConstant: size.width + 8),
            content.heightAnchor.constraint(equalToConstant: size.height + 8),
            grid.topAnchor.constraint(equalTo: content.topAnchor, constant: 4),
            grid.leadingAnchor.constraint(equalTo: content.leadingAnchor, constant: 4),
            message.topAnchor.constraint(equalTo: scroll.bottomAnchor, constant: 8),
            message.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 20),
            message.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -20),
            footer.topAnchor.constraint(equalTo: message.bottomAnchor, constant: 12),
            footer.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -20),
            footer.leadingAnchor.constraint(greaterThanOrEqualTo: root.leadingAnchor, constant: 20),
            footer.bottomAnchor.constraint(equalTo: root.bottomAnchor, constant: -16),
        ])
        panel.setContentSize(root.fittingSize)
        panel.initialFirstResponder = inputs.first?.focus ?? rowInputs.first
    }

    private func button(_ title: String, tag: Int, destructive: Bool) -> NSButton {
        let button = NSButton(title: title, target: self, action: #selector(apply(_:)))
        button.tag = tag
        button.hasDestructiveAction = destructive
        return button
    }

    @objc private func apply(_ sender: NSButton) {
        guard let template = action.send ?? (action.buttons.indices.contains(sender.tag) ? action.buttons[sender.tag].send : nil)
        else { return }
        // Ends an open field editor, including its text composition.
        panel.makeFirstResponder(nil)
        form.texts = inputs.map(\.text)
        do {
            var scope = try form.result()
            if let repeated = action.repeated {
                scope.store(try repeated.filled(rows, rowInputs.map(\.stringValue)), at: "filled")
            }
            let filled = try template.filled(from: scope)
            setBusy(true)
            Task { @MainActor in
                do {
                    try await session.send(filled, from: opened)
                    close(applied: true)
                } catch {
                    setBusy(false)
                    show(error)
                }
            }
        } catch { show(error) }
    }

    @objc private func cancel(_ sender: Any?) { close(applied: false) }

    private func setBusy(_ busy: Bool) {
        for button in buttons { button.isEnabled = !busy }
        message.isHidden = true
    }

    private func show(_ error: Error) {
        message.stringValue = error.localizedDescription
        message.isHidden = false
        panel.contentView?.layoutSubtreeIfNeeded()
        panel.setContentSize(panel.contentView?.fittingSize ?? panel.frame.size)
        NSAccessibility.post(element: message, notification: .valueChanged)
    }

    private func close(applied: Bool) {
        for case let .color(field) in inputs { field.end() }
        panel.sheetParent?.endSheet(panel)
        panel.orderOut(nil)
        onClose(applied)
    }
}

private final class FlippedView: NSView {
    override var isFlipped: Bool { true }
}

/// The control of one field. An empty text means that nothing is set, as for a mixed selection.
@MainActor private enum EditingInput {
    case line(NSTextField)
    case lines(NSScrollView, NSTextView)
    case check(NSButton)
    case choice(NSPopUpButton)
    case color(RhwpColorField)

    init(_ field: EditingField, text: String) {
        switch field.kind {
        case .text, .number:
            let input = NSTextField(string: text)
            input.widthAnchor.constraint(equalToConstant: field.kind == .number ? 90 : 260).isActive = true
            self = .line(input)
        case .color: self = .color(RhwpColorField(text))
        case .lines, .chart:
            let input = NSTextView(frame: NSRect(x: 0, y: 0, width: 320, height: 90))
            input.isRichText = false
            input.allowsUndo = true
            input.isAutomaticQuoteSubstitutionEnabled = false
            input.isAutomaticDashSubstitutionEnabled = false
            input.isAutomaticTextReplacementEnabled = false
            input.isAutomaticSpellingCorrectionEnabled = false
            input.isVerticallyResizable = true
            input.autoresizingMask = [.width]
            input.textContainer?.widthTracksTextView = true
            input.font = field.kind == .chart
                ? .monospacedSystemFont(ofSize: NSFont.systemFontSize, weight: .regular)
                : .systemFont(ofSize: NSFont.systemFontSize)
            input.string = text
            let scroll = NSScrollView()
            scroll.borderType = .bezelBorder
            scroll.hasVerticalScroller = true
            scroll.documentView = input
            scroll.widthAnchor.constraint(equalToConstant: 320).isActive = true
            scroll.heightAnchor.constraint(equalToConstant: 90).isActive = true
            self = .lines(scroll, input)
        case .check:
            let input = NSButton(checkboxWithTitle: field.label, target: nil, action: nil)
            input.allowsMixedState = text.isEmpty
            input.state = text.isEmpty ? .mixed : text == "true" ? .on : .off
            self = .check(input)
        case .choice:
            let input = NSPopUpButton()
            // Menu items keep choices that share one name apart.
            for item in field.items(EditingCatalog.shared.choices) {
                input.menu?.addItem(NSMenuItem(title: item.label, action: nil, keyEquivalent: ""))
            }
            input.selectItem(at: Int(text) ?? -1)
            self = .choice(input)
        }
        focus.setAccessibilityLabel(field.label)
    }

    var view: NSView {
        switch self {
        case let .lines(scroll, _): return scroll
        case let .color(field): return field
        default: return focus
        }
    }

    var focus: NSView {
        switch self {
        case let .line(input): return input
        case let .lines(_, input): return input
        case let .check(input): return input
        case let .choice(input): return input
        case let .color(field): return field.text
        }
    }

    var text: String {
        switch self {
        case let .line(input): return input.stringValue
        case let .lines(_, input): return input.string
        case let .check(input): return input.state == .mixed ? "" : String(input.state == .on)
        case let .choice(input): return input.indexOfSelectedItem < 0 ? "" : String(input.indexOfSelectedItem)
        case let .color(field): return field.text.stringValue
        }
    }
}

/// A color as `#RRGGBB`, beside a well that opens the system color panel.
@MainActor private final class RhwpColorField: NSStackView, NSTextFieldDelegate {
    let text: NSTextField
    private let well = NSColorWell(frame: NSRect(x: 0, y: 0, width: 44, height: 22))

    init(_ value: String) {
        text = NSTextField(string: value)
        super.init(frame: .zero)
        orientation = .horizontal
        alignment = .centerY
        text.placeholderString = "#RRGGBB"
        text.delegate = self
        text.widthAnchor.constraint(equalToConstant: 90).isActive = true
        well.widthAnchor.constraint(equalToConstant: 44).isActive = true
        well.heightAnchor.constraint(equalToConstant: 22).isActive = true
        well.color = Self.color(value) ?? .white
        well.target = self
        well.action = #selector(pick(_:))
        addArrangedSubview(text)
        addArrangedSubview(well)
    }

    required init?(coder: NSCoder) { nil }

    func controlTextDidChange(_ notification: Notification) {
        if let color = Self.color(text.stringValue) { well.color = color }
    }

    @objc private func pick(_ sender: NSColorWell) {
        guard let color = sender.color.usingColorSpace(.sRGB) else { return }
        let parts = [color.redComponent, color.greenComponent, color.blueComponent].map { Int((min(1, max(0, $0)) * 255).rounded()) }
        text.stringValue = String(format: "#%02X%02X%02X", parts[0], parts[1], parts[2])
    }

    func end() {
        guard well.isActive else { return }
        well.deactivate()
        NSColorPanel.shared.orderOut(nil)
    }

    private static func color(_ text: String) -> NSColor? {
        guard text.count == 7, text.hasPrefix("#"), let value = UInt32(text.dropFirst(), radix: 16) else { return nil }
        return NSColor(srgbRed: CGFloat(value >> 16) / 255, green: CGFloat(value >> 8 & 255) / 255,
                       blue: CGFloat(value & 255) / 255, alpha: 1)
    }
}
#endif
