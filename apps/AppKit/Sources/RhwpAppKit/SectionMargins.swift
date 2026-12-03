import Foundation

struct SectionPageSettings: Codable, Equatable {
    let width, height: UInt32
    var marginLeft, marginRight, marginTop, marginBottom: UInt32
    var marginHeader, marginFooter, marginGutter: UInt32
    let landscape: Bool
    let binding: UInt8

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

    func applySectionMargins(on page: ViewerPage, original: SectionPageSetup, settings: SectionPageSettings) throws -> ViewerEditorState {
        let info = try currentInfo()
        guard document?.matchesEditingContext(page.document) == true else {
            throw ViewerError.native("문서가 바뀌었습니다. 쪽 여백을 다시 열어 주세요.")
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
private final class SectionMarginsForm: NSObject, NSTextFieldDelegate {
    private let original: SectionPageSettings
    let grid = NSGridView()
    let message = NSTextField(labelWithString: "")
    let apply: NSButton
    private var fields = [SectionPageSettings.Margin: NSTextField]()
    private(set) var settings: SectionPageSettings?

    init(original: SectionPageSettings, editable: Bool, apply: NSButton) {
        self.original = original
        self.apply = apply
        super.init()
        grid.columnSpacing = 12
        grid.rowSpacing = 6
        for margin in SectionPageSettings.Margin.allCases {
            let title = "\(margin.title) 여백 (mm)"
            let field = NSTextField(string: DocumentMeasurement.display(Int(original[keyPath: margin.value])))
            field.widthAnchor.constraint(equalToConstant: 110).isActive = true
            field.setAccessibilityLabel("\(margin.title) 여백 (밀리미터)")
            field.isEditable = editable
            field.delegate = self
            fields[margin] = field
            grid.addRow(with: [NSTextField(labelWithString: title), field])
        }
        message.textColor = .secondaryLabelColor
        message.stringValue = editable ? " " : "이 구역에 편집할 본문 위치가 없습니다."
        apply.isEnabled = false
    }

    func controlTextDidChange(_ notification: Notification) {
        do {
            let updated = try original.replacingMargins(fields.mapValues(\.stringValue))
            settings = updated
            apply.isEnabled = updated != original
            message.stringValue = " "
        } catch {
            settings = nil
            apply.isEnabled = false
            message.stringValue = error.localizedDescription
        }
    }
}

extension ViewerWindow {
    @objc func showSectionMargins(_ sender: Any?) {
        guard window.attachedSheet == nil, settleComposition(), let page else { return }
        do {
            let original = try owner.performAndWait { try $0.sectionPageSetup(on: page) }
            let alert = NSAlert()
            alert.messageText = "쪽 여백"
            alert.informativeText = "현재 \(page.index + 1)쪽이 속한 \(original.section + 1)구역에 적용합니다."
            let form = SectionMarginsForm(original: original.settings, editable: editor?.selection != nil || original.startPosition != nil,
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
                    self.showEditorError(ViewerError.native("현재 쪽이 바뀌었습니다. 쪽 여백을 다시 열어 주세요."))
                    return
                }
                self.performEdit(followCaret: false) { try $0.applySectionMargins(on: page, original: original, settings: settings) }
            }
        } catch { showEditorError(error) }
    }
}
#endif
