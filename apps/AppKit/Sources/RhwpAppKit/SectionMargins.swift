import Foundation

struct SectionPageSettings: Codable, Equatable {
    var width, height: UInt32
    var marginLeft, marginRight, marginTop, marginBottom: UInt32
    var marginHeader, marginFooter, marginGutter: UInt32
    var landscape: Bool
    var binding: UInt8

    enum Margin: CaseIterable {
        case top, bottom, left, right, header, footer, gutter

        var title: String {
            switch self {
            case .top: return "위쪽"
            case .bottom: return "아래쪽"
            case .left: return "왼쪽"
            case .right: return "오른쪽"
            case .header: return "머리말"
            case .footer: return "꼬리말"
            case .gutter: return "제본"
            }
        }

        var value: WritableKeyPath<SectionPageSettings, UInt32> {
            switch self {
            case .top: return \.marginTop
            case .bottom: return \.marginBottom
            case .left: return \.marginLeft
            case .right: return \.marginRight
            case .header: return \.marginHeader
            case .footer: return \.marginFooter
            case .gutter: return \.marginGutter
            }
        }
    }

    func replacingMargins(_ text: [Margin: String]) throws -> Self {
        var updated = self
        for (margin, input) in text {
            guard let units = DocumentMeasurement.read(input, original: Int(self[keyPath: margin.value]),
                                                       range: 0...Int(UInt32.max)) else {
                throw ViewerError.native("\(margin.title) 여백에 0 이상의 길이(mm)를 입력해 주세요.")
            }
            updated[keyPath: margin.value] = UInt32(units)
        }
        let sides = UInt64(updated.marginLeft) + UInt64(updated.marginRight) + UInt64(updated.marginGutter)
        let ends = UInt64(updated.marginTop) + UInt64(updated.marginBottom)
            + UInt64(updated.marginHeader) + UInt64(updated.marginFooter)
        guard sides < UInt64(landscape ? height : width), ends < UInt64(landscape ? width : height) else {
            throw ViewerError.native("여백을 줄여 본문이 들어갈 공간을 남겨 주세요.")
        }
        return updated
    }
}

enum SectionPaperPreset: String, CaseIterable {
    case custom = "사용자 지정", a4 = "A4", a5 = "A5", b5 = "B5 (JIS)", letter = "Letter", legal = "Legal"

    // Hundredths of a millimetre, in the unrotated order used by the Native API.
    var size: (width: Int, height: Int)? {
        switch self {
        case .custom: return nil
        case .a4: return (21_000, 29_700)
        case .a5: return (14_800, 21_000)
        case .b5: return (18_200, 25_700)
        case .letter: return (21_590, 27_940)
        case .legal: return (21_590, 35_560)
        }
    }

    init(settings: SectionPageSettings) {
        func hundredths(_ units: UInt32) -> Int { Int((Double(units) * 2540 / 7200).rounded()) }
        let dimensions = (hundredths(settings.width), hundredths(settings.height))
        self = Self.allCases.first { $0.size.map { ($0.width, $0.height) == dimensions } ?? false } ?? .custom
    }
}

struct SectionPaperDraft {
    let original: SectionPageSettings
    var width, height: String
    private(set) var landscape: Bool
    var binding: UInt8

    init(_ original: SectionPageSettings) {
        self.original = original
        landscape = original.landscape
        binding = original.binding
        width = DocumentMeasurement.display(Int(landscape ? original.height : original.width))
        height = DocumentMeasurement.display(Int(landscape ? original.width : original.height))
        select(SectionPaperPreset(settings: original))
    }

    mutating func select(_ preset: SectionPaperPreset) {
        guard let size = preset.size else { return }
        width = DocumentMeasurement.display(landscape ? size.height : size.width, unitsPerDisplayUnit: 100)
        height = DocumentMeasurement.display(landscape ? size.width : size.height, unitsPerDisplayUnit: 100)
    }

    mutating func orient(landscape newValue: Bool) {
        guard landscape != newValue else { return }
        (width, height) = (height, width)
        landscape = newValue
    }

    func settings(margins: [SectionPageSettings.Margin: String]) throws -> SectionPageSettings {
        let nominal = SectionPaperPreset(settings: original).size
        func dimension(_ input: String, previous: UInt32, nominal: Int?) throws -> UInt32 {
            let scanner = Scanner(string: input.trimmingCharacters(in: .whitespacesAndNewlines))
            scanner.locale = Locale.current
            guard let mm = scanner.scanDouble(), scanner.isAtEnd, (2.54...1016.0).contains(mm) else {
                throw ViewerError.native("용지의 너비와 높이는 2.54~1016 mm로 입력해 주세요.")
            }
            // A standard sheet can differ from the nominal dimensions by one HWP unit.
            if let nominal, mm == Double(nominal) / 100, (720...288_000).contains(previous) {
                return previous
            }
            return UInt32((mm * 7200 / 25.4).rounded())
        }

        var updated = original
        updated.width = try dimension(landscape ? height : width, previous: original.width, nominal: nominal?.width)
        updated.height = try dimension(landscape ? width : height, previous: original.height, nominal: nominal?.height)
        updated.landscape = landscape
        guard binding <= 2 else { throw ViewerError.native("제본 방식을 선택해 주세요.") }
        updated.binding = binding
        return try updated.replacingMargins(margins)
    }
}

struct SectionPageSetup: Decodable {
    let section: UInt32
    let settings: SectionPageSettings
    let startPosition: TextPosition?
}

extension NativeViewer {
    func sectionPageSetup(on page: ViewerPage) throws -> SectionPageSetup {
        try requireCapability("pageSetup")
        guard document?.matchesEditingContext(page.document) == true else { throw ViewerError.invalidReply }
        let reply = try editorRequest("pageSetup", ["page": page.index])
        let target = reply["target"] as? [String: Any]
        guard reply["kind"] as? String == "pageSetup", target?["documentId"] as? UInt64 == page.document.id,
              target?["revision"] as? UInt64 == page.document.revision else { throw ViewerError.invalidReply }
        let setup: SectionPageSetup = try decodeReply(reply["pageSetup"])
        if let start = setup.startPosition, start.section != setup.section || !start.cellPath.isEmpty {
            throw ViewerError.invalidReply
        }
        return setup
    }

    func applySectionPageSetup(on page: ViewerPage, original: SectionPageSetup, settings: SectionPageSettings) throws -> ViewerEditorState {
        let info = try currentInfo()
        guard document?.matchesEditingContext(page.document) == true else {
            throw ViewerError.native("문서가 바뀌었습니다. 쪽 설정을 다시 열어 주세요.")
        }
        guard settings != original.settings else { return try editorState(committedEdit: false) }
        if info["editing"] as? Bool != true {
            guard let start = original.startPosition else { throw ViewerError.native("이 구역에 편집할 본문 위치가 없습니다.") }
            _ = try select(TextSelection(anchor: start, focus: start))
        }
        return try execute("setPageSetup", fields: ["section": original.section, "settings": encodeRequest(settings)])
    }
}

#if canImport(AppKit)
import AppKit

@MainActor
private final class SectionPageForm: NSObject, NSTextFieldDelegate {
    private var paper: SectionPaperDraft
    let grid = NSGridView()
    let message = NSTextField(labelWithString: "")
    let apply: NSButton
    private let preset = NSPopUpButton()
    private let orientation = NSPopUpButton()
    private let binding = NSPopUpButton()
    private let width = NSTextField()
    private let height = NSTextField()
    private var fields = [SectionPageSettings.Margin: NSTextField]()
    private(set) var settings: SectionPageSettings?

    init(original: SectionPageSettings, editable: Bool, apply: NSButton) {
        self.paper = SectionPaperDraft(original)
        self.apply = apply
        super.init()
        grid.columnSpacing = 12
        grid.rowSpacing = 6
        func addMenu(_ menu: NSPopUpButton, _ title: String, choices: [String], selected: Int, action: Selector) {
            menu.addItems(withTitles: choices)
            menu.selectItem(at: selected)
            menu.setAccessibilityLabel(title)
            menu.target = self
            menu.action = action
            menu.isEnabled = editable
            grid.addRow(with: [NSTextField(labelWithString: title), menu])
        }
        func addLength(_ field: NSTextField, _ title: String, value: String) {
            field.stringValue = value
            field.widthAnchor.constraint(equalToConstant: 110).isActive = true
            field.setAccessibilityLabel("\(title) (밀리미터)")
            field.isEditable = editable
            field.delegate = self
            grid.addRow(with: [NSTextField(labelWithString: "\(title) (mm)"), field])
        }
        let presets = SectionPaperPreset.allCases
        addMenu(preset, "용지 종류", choices: presets.map(\.rawValue),
                selected: presets.firstIndex(of: SectionPaperPreset(settings: original)) ?? 0, action: #selector(changePreset))
        addMenu(orientation, "용지 방향", choices: ["세로", "가로"], selected: original.landscape ? 1 : 0,
                action: #selector(changeOrientation))
        addLength(width, "용지 너비", value: paper.width)
        addLength(height, "용지 높이", value: paper.height)
        addMenu(binding, "제본 방식", choices: ["한쪽 편집", "맞쪽 편집", "위로 넘기기"], selected: Int(original.binding),
                action: #selector(changeBinding))
        for margin in SectionPageSettings.Margin.allCases {
            let field = NSTextField()
            fields[margin] = field
            addLength(field, "\(margin.title) 여백", value: DocumentMeasurement.display(Int(original[keyPath: margin.value])))
        }
        message.textColor = .secondaryLabelColor
        message.stringValue = editable ? " " : "이 구역에 편집할 본문 위치가 없습니다."
        apply.isEnabled = false
    }

    @objc private func changePreset() {
        let index = preset.indexOfSelectedItem
        guard SectionPaperPreset.allCases.indices.contains(index) else { return }
        paper.select(SectionPaperPreset.allCases[index])
        showDimensions()
    }

    @objc private func changeOrientation() {
        paper.orient(landscape: orientation.indexOfSelectedItem == 1)
        showDimensions()
    }

    @objc private func changeBinding() {
        guard let value = UInt8(exactly: binding.indexOfSelectedItem) else { return }
        paper.binding = value
        validate()
    }

    private func showDimensions() {
        width.stringValue = paper.width
        height.stringValue = paper.height
        validate()
    }

    func controlTextDidChange(_ notification: Notification) {
        if let field = notification.object as? NSTextField, field === width || field === height {
            paper.width = width.stringValue
            paper.height = height.stringValue
            preset.selectItem(at: 0)
        }
        validate()
    }

    private func validate() {
        do {
            let updated = try paper.settings(margins: fields.mapValues(\.stringValue))
            settings = updated
            apply.isEnabled = updated != paper.original
            message.stringValue = " "
        } catch {
            settings = nil
            apply.isEnabled = false
            message.stringValue = error.localizedDescription
        }
    }
}

extension ViewerWindow {
    @objc func showSectionPageSetup(_ sender: Any?) {
        guard window.attachedSheet == nil, settleComposition(), let page else { return }
        do {
            let original = try owner.performAndWait { try $0.sectionPageSetup(on: page) }
            let alert = NSAlert()
            alert.messageText = "쪽 설정"
            alert.informativeText = "현재 \(page.index + 1)쪽이 속한 \(original.section + 1)구역에 적용합니다."
            let form = SectionPageForm(original: original.settings, editable: editor?.selection != nil || original.startPosition != nil,
                                          apply: alert.addButton(withTitle: "적용"))
            alert.addButton(withTitle: "취소")
            let stack = NSStackView(views: [form.grid, form.message])
            stack.orientation = .vertical
            stack.alignment = .leading
            stack.frame = NSRect(origin: .zero, size: NSSize(width: max(360, stack.fittingSize.width),
                                                             height: stack.fittingSize.height))
            alert.accessoryView = stack
            alert.beginSheetModal(for: window) { [weak self] response in
                guard let self, response == .alertFirstButtonReturn, let settings = form.settings else { return }
                guard let current = self.page, current.index == page.index, current.document.matchesEditingContext(page.document) else {
                    self.showEditorError(ViewerError.native("현재 쪽이 바뀌었습니다. 쪽 설정을 다시 열어 주세요."))
                    return
                }
                self.performEdit(followCaret: false) { try $0.applySectionPageSetup(on: page, original: original, settings: settings) }
            }
        } catch { showEditorError(error) }
    }
}
#endif
