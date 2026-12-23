import Foundation

struct AccessibilityPageID: Equatable {
    let document: UInt64
    let revision: UInt64
    let fontGeneration: UInt64
    let page: Int

    init(_ page: ViewerPage) {
        document = page.document.id
        revision = page.document.revision
        fontGeneration = page.document.fontGeneration
        self.page = page.index
    }
}

struct AccessibilityCell: Decodable {
    let row: Int
    let column: Int
    let rowCount: Int
    let columnCount: Int
    let rowSpan: Int
    let columnSpan: Int

    var valid: Bool {
        row >= 0 && column >= 0 && row < rowCount && column < columnCount &&
            rowSpan > 0 && rowSpan <= rowCount - row && columnSpan > 0 && columnSpan <= columnCount - column
    }
}

struct AccessibleParagraph: Decodable {
    let key: String
    let role: String
    let text: String
    let start: TextPosition
    let textComplete: Bool
    let pageBounds: [PageBounds]?
    let cellLayout: AccessibilityCell?
    var headingLevel: Int? = nil
    var marker: String? = nil

    func nativeSelection(_ range: NSRange) -> TextSelection? {
        let count = text.utf16.count
        guard range.location != NSNotFound, range.location >= 0, range.length >= 0,
              range.location <= count, range.length <= count - range.location else { return nil }
        func position(_ utf16: Int) -> TextPosition? {
            let index = String.Index(utf16Offset: utf16, in: text)
            guard let scalar = index.samePosition(in: text.unicodeScalars),
                  let delta = UInt32(exactly: text.unicodeScalars.distance(from: text.unicodeScalars.startIndex, to: scalar))
            else { return nil }
            var pos = start
            let (offset, overflow) = start.scalarOffset.addingReportingOverflow(delta)
            guard !overflow else { return nil }
            pos.scalarOffset = offset
            return pos
        }
        guard let anchor = position(range.location), let focus = position(NSMaxRange(range)) else { return nil }
        return TextSelection(anchor: anchor, focus: focus)
    }

    func selectedRange(_ selection: TextSelection?) -> NSRange? {
        guard let selection, start.sharesParagraph(with: selection.anchor),
              start.sharesParagraph(with: selection.focus) else { return nil }
        // A paragraph split between pages has one element per page. Report the
        // part of the selection that this page shows.
        let scalars = text.unicodeScalars
        let end = start.scalarOffset + UInt32(scalars.count)
        let selectedLow = min(selection.anchor.scalarOffset, selection.focus.scalarOffset)
        let selectedHigh = max(selection.anchor.scalarOffset, selection.focus.scalarOffset)
        let low = max(selectedLow, start.scalarOffset)
        let high = min(selectedHigh, end)
        guard low < high || (low == high && selectedLow == selectedHigh) else { return nil }
        let first = scalars.index(scalars.startIndex, offsetBy: Int(low - start.scalarOffset))
        let last = scalars.index(first, offsetBy: Int(high - low))
        return NSRange(first..<last, in: text)
    }

    var bounds: CGRect {
        (pageBounds ?? []).reduce(.null) { $0.union($1.rect) }
    }
}

enum FormControlType: String, Decodable {
    case pushButton, checkBox, comboBox, radioButton, edit
}

/// The state of a form control. A password arrives masked.
struct FormControlState: Decodable {
    let type: FormControlType
    /// 0 off, 1 on, 2 mixed.
    var value: Int? = nil
    var text: String? = nil
    let enabled: Bool
    let readOnly: Bool
    let password: Bool
    let multiLine: Bool
    var items: [String]? = nil
}

struct FormControlAddress: Codable, Equatable {
    let position: TextPosition
    let control: UInt32
}

enum FormControlChange: Equatable {
    case value(Int)
    case text(String)

    var fields: [String: Any] {
        switch self {
        case let .value(value): return ["value": value]
        case let .text(text): return ["text": text]
        }
    }
}

/// A form control on the page. Controls in headers and text boxes have no
/// address and are read-only.
struct AccessibleForm {
    let name: String
    let state: FormControlState
    let address: FormControlAddress?
    let bounds: CGRect

    var editable: Bool { address != nil && state.enabled && !state.readOnly }

    /// What pressing the control does. A button may run a script of the
    /// document, which this app does not.
    var press: FormControlChange? {
        guard editable else { return nil }
        switch state.type {
        case .checkBox: return .value(state.value == 1 ? 0 : 1)
        case .radioButton: return .value(1)
        case .pushButton, .comboBox, .edit: return nil
        }
    }

    /// The next or previous choice of a combo box.
    func step(_ delta: Int) -> FormControlChange? {
        guard editable, state.type == .comboBox, let items = state.items else { return nil }
        let next = (items.firstIndex(of: state.text ?? "") ?? (delta > 0 ? -1 : items.count)) + delta
        return items.indices.contains(next) ? .text(items[next]) : nil
    }

    func entry(_ text: String) -> FormControlChange? {
        guard editable else { return nil }
        switch state.type {
        case .edit: return .text(text)
        case .comboBox: return state.items?.isEmpty != false || state.items?.contains(text) == true ? .text(text) : nil
        case .pushButton, .checkBox, .radioButton: return nil
        }
    }
}

/// Headers, notes, text boxes, captions, pictures and equations. Their text is
/// what the page shows and has no editing position.
struct AccessibleRegion: Decodable {
    struct Item: Decodable {
        let kind: String
        let text: String
        let pageBounds: [PageBounds]
    }

    struct Entry {
        let name: String
        let text: String?
        let isImage: Bool
        let bounds: CGRect
    }

    let kind: String
    /// Number of page nodes read before this region.
    let nodeIndex: Int
    var label: String? = nil
    let items: [Item]
    let pageBounds: [PageBounds]
    var form: FormControlState? = nil
    var anchor: FormControlAddress? = nil

    private static let names = [
        "masterPage": "바탕쪽",
        "header": "머리말",
        "footer": "꼬리말",
        "footnotes": "각주",
        "endnotes": "미주",
        "noteReference": "주석 번호",
        "textBox": "글상자",
        "caption": "캡션",
        "table": "표 설명",
        "picture": "그림",
        "equation": "수식",
        "drawing": "그리기 개체",
        "object": "개체",
        "form": "양식 개체",
    ]

    var content: [AccessiblePageContent] {
        guard let form else { return entries.map(AccessiblePageContent.region) }
        return [.form(AccessibleForm(name: label ?? "양식 개체", state: form, address: anchor,
                                     bounds: pageBounds.reduce(.null) { $0.union($1.rect) }))]
    }

    var entries: [Entry] {
        let name = Self.names[kind] ?? "개체"
        func union(_ bounds: [PageBounds]) -> CGRect { bounds.reduce(.null) { $0.union($1.rect) } }
        var result: [Entry] = []
        if items.isEmpty || label != nil {
            result.append(Entry(name: name, text: label, isImage: items.isEmpty && kind != "table" && kind != "noteReference",
                                bounds: union(pageBounds)))
        }
        return result + items.map { item in
            let picture = item.kind == "picture"
            return Entry(name: picture ? "\(name) 그림" : name, text: item.text.isEmpty ? nil : item.text,
                         isImage: picture, bounds: union(item.pageBounds))
        }
    }
}

enum AccessiblePageContent {
    case paragraph(AccessibleParagraph)
    case region(AccessibleRegion.Entry)
    case form(AccessibleForm)
}

struct PageAccessibilitySnapshot: Decodable {
    let revision: UInt64
    let fontGeneration: UInt64
    let scope: String
    let page: Int
    let nodes: [AccessibleParagraph]
    let complete: Bool
    let truncated: Bool
    var limitations: [String]? = nil
    var nextNodeOffset: Int? = nil
    var regions: [AccessibleRegion]? = nil

    /// Paragraphs and regions in reading order.
    var content: [AccessiblePageContent] {
        var result: [AccessiblePageContent] = []
        var rest = (regions ?? [])[...]
        for (index, node) in nodes.enumerated() {
            while let region = rest.first, region.nodeIndex <= index {
                result += region.content
                rest.removeFirst()
            }
            result.append(.paragraph(node))
        }
        return result + rest.flatMap(\.content)
    }

    /// Reaching a request limit is not an omission when the page continues.
    var continues: Bool {
        nextNodeOffset != nil && nodes.allSatisfy(\.textComplete) &&
            limitations?.allSatisfy { $0 == "nodeLimit" || $0 == "textLimit" } == true
    }
}

extension NativeViewer {
    /// Changes a form control as one undoable edit and keeps the text selection.
    func setFormControl(_ address: FormControlAddress, to change: FormControlChange) throws -> ViewerEditorState {
        if try currentInfo()["editing"] as? Bool != true {
            _ = try select(TextSelection(anchor: address.position, focus: address.position))
        }
        return try execute("setFormControl", fields: ["form": encodeRequest(address), "change": change.fields])
    }

    /// Read the page in bounded requests until its text ends.
    func accessibilitySnapshot(for page: ViewerPage, nodeLimit: Int = 512) throws -> PageAccessibilitySnapshot {
        let batchLimit = 8
        var nodes: [AccessibleParagraph] = []
        var regions: [AccessibleRegion] = []
        var complete = true
        var truncated = false
        for batch in 1... {
            let part = try accessibilitySnapshot(for: page, from: nodes.count, nodeLimit: nodeLimit)
            nodes += part.nodes
            regions += part.regions ?? []
            complete = complete && (part.complete || part.continues)
            truncated = truncated || (part.truncated && !part.continues)
            guard let next = part.nextNodeOffset else { break }
            if batch == batchLimit || next != nodes.count {
                complete = false
                truncated = true
                break
            }
        }
        let identity = AccessibilityPageID(page)
        return PageAccessibilitySnapshot(revision: identity.revision, fontGeneration: identity.fontGeneration,
                                         scope: "bodyAndTableCellText", page: identity.page, nodes: nodes,
                                         complete: complete, truncated: truncated, regions: regions)
    }

    private func accessibilitySnapshot(for page: ViewerPage, from offset: Int,
                                       nodeLimit: Int) throws -> PageAccessibilitySnapshot {
        let identity = AccessibilityPageID(page)
        let textLimit = 512 * 1024
        let depthLimit = 8
        let boundsLimit = 10_000
        guard document?.id == identity.document, document?.revision == identity.revision,
              document?.fontGeneration == identity.fontGeneration else { throw ViewerError.invalidReply }
        var request: [String: Any] = [
            "page": identity.page, "includeCellLayout": true, "includeSemantics": true,
            "maxNodes": nodeLimit, "maxTextBytes": textLimit, "maxDepth": depthLimit,
        ]
        if offset > 0 { request["nodeOffset"] = offset }
        let reply = try editorRequest("accessibility", ["request": request])
        guard reply["kind"] as? String == "accessibility",
              let target = reply["target"] as? [String: Any],
              target["documentId"] as? UInt64 == identity.document,
              target["revision"] as? UInt64 == identity.revision else { throw ViewerError.invalidReply }
        let snapshot: PageAccessibilitySnapshot = try decodeReply(reply["snapshot"])
        guard snapshot.revision == identity.revision, snapshot.fontGeneration == identity.fontGeneration,
              snapshot.page == identity.page, snapshot.scope == "bodyAndTableCellText",
              snapshot.nodes.count <= nodeLimit else { throw ViewerError.invalidReply }
        var keys = Set<String>()
        var textBytes = 0
        var boundsCount = 0
        for node in snapshot.nodes {
            let depth = node.start.cellPath.count
            guard !node.key.isEmpty, keys.insert(node.key).inserted, depth <= depthLimit,
                  node.role == (depth == 0 ? "bodyParagraph" : "tableCellParagraph"),
                  node.cellLayout.map({ $0.valid && depth > 0 }) ?? true else { throw ViewerError.invalidReply }
            textBytes += node.text.utf8.count
            let bounds = node.pageBounds ?? []
            boundsCount += bounds.count
            guard textBytes <= textLimit, boundsCount <= boundsLimit,
                  bounds.allSatisfy({ bound in
                      bound.x.isFinite && bound.y.isFinite && bound.width.isFinite && bound.height.isFinite &&
                          bound.width > 0 && bound.height > 0 && (bound.x + bound.width).isFinite &&
                          (bound.y + bound.height).isFinite
                  }) else { throw ViewerError.invalidReply }
        }
        let regions = snapshot.regions ?? []
        guard regions.count <= 1_000, regions.allSatisfy({ $0.nodeIndex >= 0 }),
              regions.reduce(0, { $0 + $1.items.reduce(0) { $0 + $1.text.utf8.count } }) <= 1024 * 1024,
              regions.lazy.flatMap(\.entries).allSatisfy({ entry in
                  let bounds = entry.bounds
                  return bounds.isNull || (bounds.minX.isFinite && bounds.minY.isFinite &&
                      bounds.maxX.isFinite && bounds.maxY.isFinite)
              }) else { throw ViewerError.invalidReply }
        return snapshot
    }
}

func runAccessibilitySmoke(_ viewer: NativeViewer, fixture: URL) throws {
    let document = try viewer.open(fixture)
    let page = try viewer.page(0, document: document)
    let snapshot = try viewer.accessibilitySnapshot(for: page)
    guard let first = snapshot.nodes.first, first.role == "bodyParagraph", !first.bounds.isEmpty,
          first.text.contains("제9호"),
          let name = snapshot.nodes.first(where: { $0.text.replacingOccurrences(of: " ", with: "") == "성명" }),
          name.role == "tableCellParagraph", name.start.cellPath.count == 2,
          let layout = name.cellLayout, layout.row == 1, layout.column == 0,
          !name.bounds.isEmpty, document.revision == snapshot.revision else { throw ViewerError.invalidReply }
    _ = try viewer.select(TextSelection(anchor: first.start, focus: first.start))
    let edited = try viewer.replaceText("접근성")
    do {
        _ = try viewer.accessibilitySnapshot(for: page)
        throw ViewerError.native("이전 revision의 접근성 요청을 거절하지 않았습니다.")
    } catch ViewerError.invalidReply { }
    let newPage = try viewer.page(0, document: edited.document)
    let refreshed = try viewer.accessibilitySnapshot(for: newPage)
    guard refreshed.revision == edited.document.revision,
          refreshed.nodes.first?.text.hasPrefix("접근성") == true else { throw ViewerError.invalidReply }
    print("AppKit accessibility passed: page reading order, nested table cell layout and bounds, stale revision rejection")
}

#if canImport(AppKit)
import AppKit

final class ParagraphAccessibilityText: NSAccessibilityElement {
    weak var pageView: PageView?
    var paragraph: AccessibleParagraph?
    var pageIdentity: AccessibilityPageID?

    private var controller: ViewerWindow? {
        guard let controller = pageView?.controller, let page = controller.page,
              AccessibilityPageID(page) == pageIdentity else { return nil }
        return controller
    }

    override func accessibilityNumberOfCharacters() -> Int { paragraph?.text.utf16.count ?? 0 }

    override func accessibilitySelectedTextRange() -> NSRange {
        paragraph?.selectedRange(controller?.editor?.selection) ?? NSRange(location: NSNotFound, length: 0)
    }

    override func accessibilitySelectedText() -> String? {
        let range = accessibilitySelectedTextRange()
        guard range.location != NSNotFound else { return nil }
        return paragraph.map { ($0.text as NSString).substring(with: range) }
    }

    override func setAccessibilitySelectedTextRange(_ range: NSRange) {
        guard let controller, let selection = paragraph?.nativeSelection(range),
              controller.settleComposition(), let page = controller.page,
              AccessibilityPageID(page) == pageIdentity else { return }
        pageView?.window?.makeFirstResponder(pageView)
        controller.performEdit { try $0.select(selection) }
    }

    override func isAccessibilitySelectorAllowed(_ selector: Selector) -> Bool {
        switch NSStringFromSelector(selector) {
        case "setAccessibilitySelectedTextRange:": return controller != nil
        case "accessibilitySelectedText", "accessibilitySelectedTextRange", "accessibilityNumberOfCharacters": return true
        case "setAccessibilitySelectedText:", "setAccessibilityValue:": return false
        default: return super.isAccessibilitySelectorAllowed(selector)
        }
    }
}

final class FormAccessibilityElement: NSAccessibilityElement {
    weak var pageView: PageView?
    var form: AccessibleForm?
    var pageIdentity: AccessibilityPageID?

    private func apply(_ change: FormControlChange?) -> Bool {
        guard let change, let address = form?.address, let controller = pageView?.controller,
              controller.settleComposition(), let page = controller.page,
              AccessibilityPageID(page) == pageIdentity else { return false }
        return controller.performEdit(followCaret: false) { try $0.setFormControl(address, to: change) }
    }

    override func accessibilityPerformPress() -> Bool { apply(form?.press) }
    override func accessibilityPerformIncrement() -> Bool { apply(form?.step(1)) }
    override func accessibilityPerformDecrement() -> Bool { apply(form?.step(-1)) }

    override func setAccessibilityValue(_ value: Any?) {
        guard let text = value as? String else { return }
        _ = apply(form?.entry(text))
    }

    /// The value shown to assistive technology, without the edit above.
    func describe(_ value: Any?) { super.setAccessibilityValue(value) }

    override func isAccessibilitySelectorAllowed(_ selector: Selector) -> Bool {
        switch NSStringFromSelector(selector) {
        case "accessibilityPerformPress": return form?.press != nil
        case "accessibilityPerformIncrement": return form?.step(1) != nil
        case "accessibilityPerformDecrement": return form?.step(-1) != nil
        case "setAccessibilityValue:":
            return form.map { $0.editable && ($0.state.type == .edit || $0.state.type == .comboBox) } ?? false
        default: return super.isAccessibilitySelectorAllowed(selector)
        }
    }
}

struct AccessiblePageElement {
    let element: NSAccessibilityElement
    let bounds: CGRect

    init(paragraph: AccessibleParagraph, parent: PageView, identity: AccessibilityPageID) {
        let cell = paragraph.role == "tableCellParagraph"
        let label = paragraph.cellLayout.map { "표 \($0.row + 1)행 \($0.column + 1)열" } ?? (cell ? "표 셀" : paragraph.headingLevel.map { "제목 \($0)수준" })
        let element = ParagraphAccessibilityText()
        element.pageView = parent
        element.pageIdentity = identity
        element.paragraph = paragraph
        element.setAccessibilityRole(.staticText)
        element.setAccessibilityParent(parent)
        element.setAccessibilityLabel(label)
        element.setAccessibilityValue(paragraph.text)
        if paragraph.text.isEmpty { element.setAccessibilityPlaceholderValue(cell ? "빈 셀" : "빈 문단") }
        var metadata: [String] = []
        if let marker = paragraph.marker { metadata.append(marker) }
        if let layout = paragraph.cellLayout, layout.rowSpan > 1 || layout.columnSpan > 1 {
            metadata.append("\(layout.rowSpan)행 \(layout.columnSpan)열 병합")
        }
        if !paragraph.textComplete { metadata.append("텍스트 일부") }
        let bounds = paragraph.bounds
        if bounds.isEmpty { metadata.append("화면 위치 정보 없음") }
        if !metadata.isEmpty { element.setAccessibilityHelp(metadata.joined(separator: ", ")) }
        self.element = element
        self.bounds = bounds
    }

    init(entry: AccessibleRegion.Entry, parent: PageView) {
        let element = ParagraphAccessibilityText()
        element.setAccessibilityRole(entry.isImage ? .image : .staticText)
        element.setAccessibilityParent(parent)
        if entry.isImage {
            element.setAccessibilityLabel(entry.text ?? entry.name)
            if entry.text != nil { element.setAccessibilityHelp(entry.name) }
        } else {
            element.setAccessibilityLabel(entry.name)
            element.setAccessibilityValue(entry.text ?? "")
        }
        self.element = element
        self.bounds = entry.bounds
    }

    init(form: AccessibleForm, parent: PageView, identity: AccessibilityPageID) {
        let element = FormAccessibilityElement()
        element.pageView = parent
        element.pageIdentity = identity
        element.form = form
        element.setAccessibilityParent(parent)
        element.setAccessibilityLabel(form.name)
        element.setAccessibilityEnabled(form.state.enabled)
        switch form.state.type {
        case .pushButton: element.setAccessibilityRole(.button)
        case .checkBox: element.setAccessibilityRole(.checkBox)
        case .radioButton: element.setAccessibilityRole(.radioButton)
        case .comboBox: element.setAccessibilityRole(.comboBox)
        case .edit:
            element.setAccessibilityRole(form.state.multiLine ? .textArea : .textField)
            if form.state.password { element.setAccessibilitySubrole(.secureTextField) }
        }
        if form.state.type == .checkBox || form.state.type == .radioButton {
            element.describe(NSNumber(value: form.state.value ?? 0))
        } else {
            element.describe(form.state.text ?? "")
        }
        if let items = form.state.items, !items.isEmpty {
            element.setAccessibilityHelp(items.joined(separator: ", "))
        } else if form.state.readOnly {
            element.setAccessibilityHelp("읽기 전용")
        }
        self.element = element
        self.bounds = form.bounds
    }

    init(content: AccessiblePageContent, parent: PageView, identity: AccessibilityPageID) {
        switch content {
        case let .paragraph(paragraph): self.init(paragraph: paragraph, parent: parent, identity: identity)
        case let .region(entry): self.init(entry: entry, parent: parent)
        case let .form(form): self.init(form: form, parent: parent, identity: identity)
        }
    }
}
#endif
