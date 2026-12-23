import Foundation

/// Text outside the body that holds the caret: a header, footer or note.
public struct EditingStory: Equatable {
    let kind: String
    let page: Int
    /// A longer cell path is inside a table or text box of this story.
    private let pathLength: Int

    init?(caret: [String: Any]) {
        guard let story = caret["story"] as? [String: Any], let kind = story["kind"] as? String,
              let pathLength = story["pathLength"] as? Int, let page = caret["page"] as? Int else { return nil }
        self.kind = kind
        self.page = page
        self.pathLength = pathLength
    }

    var isHeaderFooter: Bool { kind == "header" || kind == "footer" }
    public var title: String { ["header": "머리말", "footer": "꼬리말", "footnote": "각주"][kind] ?? "미주" }

    /// Tables between the text of this story and the position. Negative outside of it.
    func depth(_ position: [String: Any]) -> Int { (position["cellPath"] as? [Any] ?? []).count - pathLength }
    func contains(_ position: [String: Any]) -> Bool { depth(position) >= 0 }
}

struct EditingCells {
    let revision: UInt64
    let endpoints: [String: Any]
    let count: Int
    let rects: [[String: Any]]

    /// The positions are in different cells of one table.
    static func areInOneTable(_ first: [String: Any], _ second: [String: Any]) -> Bool {
        guard first["section"] as? Int == second["section"] as? Int,
              first["paragraph"] as? Int == second["paragraph"] as? Int,
              let one = first["cellPath"] as? [[String: Any]], let other = second["cellPath"] as? [[String: Any]],
              let cell = one.last, let otherCell = other.last, one.count == other.count,
              NSArray(array: one.dropLast()).isEqual(to: Array(other.dropLast())) else { return false }
        return cell["control"] as? Int == otherCell["control"] as? Int && cell["cell"] as? Int != otherCell["cell"] as? Int
    }
}

/// A picture, shape, equation or chart that was pointed at.
struct EditingObject {
    let address: EditingValue
    fileprivate let opened: NativeDocumentState
    fileprivate let hit: EditingValue
    fileprivate let status: EditingValue

    func isCurrent(_ state: NativeDocumentState?) -> Bool {
        opened.documentID == state?.documentID && opened.revision == state?.revision
    }

    /// Only pictures can be copied on their own.
    var isPicture: Bool { hit.at("properties.originalWidth") != nil }

    /// Whether this object has what the entry works on.
    func accepts(_ action: EditingAction) -> Bool {
        guard let path = action.when else { return true }
        let found = EditingValue.object(["hit": hit, "state": status]).at(path) ?? .null
        return found != .null && found != .bool(false)
    }
}

struct EditingRequest {
    let name: String
    var object: EditingObject?
    var objects: [EditingObject] = []
    /// The chosen row of an entry that starts with a list.
    var row: EditingValue?
}

/// What an entry needs from the user before it can run.
struct EditingForm {
    let request: EditingRequest
    let scope: EditingValue
    /// Rows to choose from. The entry is opened again with the chosen one.
    let rows: [EditingValue]?
    fileprivate let opened: NativeDocumentState
}

enum EditingStart {
    case form(EditingForm)
    case done
}

extension NativeDocumentSession {
    private static func failure(_ message: String) -> RhwpNativeHostError {
        .failed(code: "invalidArgument", message: message)
    }

    var isInCell: Bool {
        guard let focus = state?.selection?["focus"] as? [String: Any] else { return false }
        return story.map { $0.depth(focus) > 0 } ?? ((focus["cellPath"] as? [Any])?.isEmpty == false)
    }

    var hasTextSelection: Bool {
        guard let selection = state?.selection, let anchor = selection["anchor"] as? NSDictionary,
              let focus = selection["focus"] as? [String: Any] else { return false }
        return !anchor.isEqual(to: focus)
    }

    /// Whether the entry can run where the caret is. Entries for objects need one that was pointed at.
    func offers(_ action: EditingAction) -> Bool {
        guard state?.pageCountComplete == true, features.contains(action.capability) else { return false }
        let caret = state?.selection != nil
        switch action.needs {
        case .page: return true
        case .caret: return caret
        case .selection: return hasTextSelection
        case .cell: return isInCell
        case .body: return caret && !isInCell && story == nil
        case .story: return story != nil
        case .object, .objects: return false
        }
    }

    func offers(_ action: EditingAction, on object: EditingObject, with objects: [EditingObject]) -> Bool {
        features.contains(action.capability) && object.accepts(action)
            && (action.needs == .object || action.needs == .objects && objects.count > 1)
    }

    func selectCells(page: Int, from anchor: [String: Any], to focus: [String: Any]) async throws {
        guard features.contains("tableCellSelection"), let state else { throw RhwpNativeHostError.invalidResponse }
        let reply = try await send("tableCellSelection", [
            "page": page, "fontGeneration": state.fontGeneration, "anchor": anchor, "focus": focus,
        ])
        guard let block = reply["selection"] as? [String: Any], let count = block["selectedCellCount"] as? Int,
              count > 1, let bounds = block["bounds"] as? [[String: Any]],
              let first = block["anchor"], let last = block["focus"] else { return }
        cells = EditingCells(revision: state.revision, endpoints: ["anchor": first, "focus": last], count: count,
                             rects: bounds.map { ["page": page, "bounds": $0] })
        // The text selection stays in the first cell, where typing goes.
        try await adopt(send("setSelection", ["selection": ["anchor": anchor, "focus": anchor]]))
    }

    /// Puts the caret in a header or footer, or in the text of a note number, that was
    /// clicked twice. Returns false when the click was on ordinary text.
    func submitStoryEntry(page: Int, x: Double, y: Double) -> Task<Bool, Error> {
        enqueue { [self] in
            guard story == nil, features.contains("storyTextEditing") else { return false }
            try await finishCompositionNow()
            let reply = try await send("hitTest", ["page": page, "x": x, "y": y, "headerFooter": true])
            guard let hit = reply["hit"] as? [String: Any], let position = hit["position"] as? [String: Any],
                  let caret = hit["caret"] as? [String: Any] else { return false }
            if EditingStory(caret: caret)?.isHeaderFooter == true {
                try await place(position)
                return true
            }
            for isHeader in [true, false] {
                let area = try await send("headerFooter", ["page": page, "isHeader": isHeader])["headerFooter"] as? [String: Any]
                guard let bounds = area?["bounds"] as? [String: Any], let left = bounds["x"] as? Double,
                      let top = bounds["y"] as? Double, let width = bounds["width"] as? Double,
                      let height = bounds["height"] as? Double,
                      (left...left + width).contains(x), (top...top + height).contains(y) else { continue }
                try await beginEditing(page: page)
                try await editStory(["kind": "openHeaderFooter", "page": page, "isHeader": isHeader])
                return true
            }
            // The number is as wide as about half of its line height.
            guard caret["page"] as? Int == page, let at = caret["x"] as? Double,
                  let height = caret["height"] as? Double, abs(at - x) <= height * 0.6,
                  let note = try await send("documentQuery", ["query": ["kind": "noteAt", "position": position]])["data"]
                      as? [String: Any], note["note"] is [String: Any] else { return false }
            try await place(position)
            try await editStory(["kind": "openNote"])
            return true
        }
    }

    private func place(_ position: [String: Any]) async throws {
        try await adopt(send(state?.selection == nil ? "beginEdit" : "setSelection",
                             ["selection": ["anchor": position, "focus": position]]))
    }

    private func editStory(_ action: [String: Any]) async throws {
        try await adopt(send("executeCommand", ["command": ["command": "editStory", "action": action]]))
    }

    /// A header or an object can be edited before the body has a caret.
    private func beginEditing(page: Int) async throws {
        guard state?.selection == nil else { return }
        let setup = try await send("pageSetup", ["page": page])["pageSetup"] as? [String: Any]
        guard let position = setup?["startPosition"] as? [String: Any] else {
            throw Self.failure("이 쪽에는 편집을 시작할 자리가 없습니다.")
        }
        try await place(position)
    }

    /// The object at a point, for entries of the "object" menu.
    func object(page: Int, x: Double, y: Double) async throws -> EditingObject? {
        try await queued { [self] in
            guard features.contains("objectArrange"), let opened = state else { return nil }
            let reply = try await send("pictureObjectAt", [
                "page": page, "x": x, "y": y, "includeShapes": true, "includeEquations": true,
            ])
            guard let hit = ["picture", "shape", "equation"].compactMap({ reply[$0] as? [String: Any] }).first,
                  let address = hit["address"] else { return nil }
            let status = try await send("documentQuery", ["query": ["kind": "objectState", "object": address]])
            return EditingObject(address: try EditingValue(address), opened: opened,
                                 hit: try EditingValue(hit), status: try EditingValue(status["data"] ?? NSNull()))
        }
    }

    /// Opens an entry: reads what it shows, or runs it when nothing has to be asked.
    func start(_ request: EditingRequest, page: Int) async throws -> EditingStart {
        guard let action = EditingCatalog.shared.actions[request.name] else { throw Self.failure("편집 메뉴에 없는 동작입니다.") }
        return try await queued { [self] in
            try await finishCompositionNow()
            guard ([request.object].compactMap { $0 } + request.objects).allSatisfy({ $0.isCurrent(state) }) else {
                throw Self.failure("문서가 바뀌었습니다. 개체를 다시 골라 주세요.")
            }
            if state?.selection == nil {
                guard [.page, .object, .objects].contains(action.needs) else {
                    throw Self.failure("편집할 자리를 먼저 클릭해 주세요.")
                }
                try await beginEditing(page: page)
            }
            guard let opened = state else { throw RhwpNativeHostError.invalidResponse }
            var scope = try editingScope(request, page: page)
            if let pick = action.pick, request.row == nil {
                let rows = try await ask(pick.read, scope).at(pick.rows)?.list ?? []
                guard !rows.isEmpty else { throw Self.failure(pick.empty) }
                return .form(EditingForm(request: request, scope: .object(scope), rows: rows, opened: opened))
            }
            if let read = action.read {
                scope["read"] = try await ask(read, scope)
                if let missing = action.missing, let at = action.inputs.at,
                   (EditingValue.object(scope).at(at) ?? .null) == .null { throw Self.failure(missing) }
            }
            if let repeated = action.repeated {
                let rows = scope["read"]?.at(repeated.rows)?.list ?? []
                guard !rows.isEmpty else { throw Self.failure(repeated.empty) }
                scope["rows"] = .list(rows)
            }
            if let template = action.send, action.inputs.isEmpty, action.repeated == nil {
                try await sendEditing(template.filled(from: .object(scope)))
                return .done
            }
            return .form(EditingForm(request: request, scope: .object(scope), rows: nil, opened: opened))
        }
    }

    /// Runs a filled-in entry on the document that its dialog was opened for.
    func send(_ filled: EditingValue, from form: EditingForm) async throws {
        try await queued { [self] in
            guard form.opened.documentID == state?.documentID, form.opened.revision == state?.revision else {
                throw Self.failure("창을 연 뒤 문서가 바뀌었습니다. 다시 열어 주세요.")
            }
            try await sendEditing(filled)
        }
    }

    private func editingScope(_ request: EditingRequest, page: Int) throws -> [String: EditingValue] {
        guard let selection = state?.selection, let focus = selection["focus"] as? [String: Any] else {
            throw RhwpNativeHostError.invalidResponse
        }
        var scope: [String: EditingValue] = [
            "page": try EditingValue(page),
            "section": try EditingValue(focus["section"] ?? 0),
            "selection": try EditingValue(selection),
            "position": try EditingValue(focus),
            "cells": try EditingValue(cells?.endpoints ?? selection),
            "cellBlock": .bool(cells != nil),
        ]
        // A new header may not be drawn on any page yet, so the caret can have no page.
        if let page = caret?["page"] { scope["caretPage"] = try EditingValue(page) }
        if let object = request.object {
            scope["object"] = object.address
            scope["hit"] = object.hit
            scope["state"] = object.status
        }
        if !request.objects.isEmpty { scope["objects"] = .list(request.objects.map(\.address)) }
        scope["row"] = request.row
        return scope
    }

    private func ask(_ template: EditingValue, _ scope: [String: EditingValue]) async throws -> EditingValue {
        guard var request = try template.filled(from: .object(scope)).request as? [String: Any],
              let op = request.removeValue(forKey: "op") as? String else { throw RhwpNativeHostError.invalidResponse }
        return try EditingValue(try await send(op, request).filter { $0.key != "data" || !($0.value is Data) })
    }

    /// A template without `op` is an editing command.
    private func sendEditing(_ filled: EditingValue) async throws {
        guard var request = filled.request as? [String: Any] else { throw RhwpNativeHostError.invalidResponse }
        if request["command"] is String { request = ["op": "executeCommand", "command": request] }
        guard let op = request.removeValue(forKey: "op") as? String else { throw RhwpNativeHostError.invalidResponse }
        if op == "setSelection" { cells = nil }
        try await adopt(send(op, request))
    }

    /// Reads one picture or table as a fragment that keeps its look in other documents.
    func copyObject(_ source: [String: Any]) async throws -> Data {
        try await queued { [self] in
            try await finishCompositionNow()
            let reply = try await send("copyFragment", ["source": source])
            guard let data = reply["data"] as? Data, !data.isEmpty, data.count <= clipboardFragmentLimit else {
                throw RhwpNativeHostError.invalidResponse
            }
            return data
        }
    }

    /// Pastes HTML from another app with its tables and `data:` pictures.
    func submitPasteHTML(_ html: String) -> Task<Void, Error> {
        enqueue { [self] in
            try await finishCompositionNow()
            guard htmlLimit > 0 else { return try await adopt(send("pasteHtml", ["html": html])) }
            let data = Data(html.utf8)
            guard data.count <= htmlLimit else { throw Self.failure("붙여넣을 내용이 너무 큽니다.") }
            try await pasteData("workerPasteHtml", data)
        }
    }

    func submitPastePicture(_ data: Data) -> Task<Void, Error> {
        enqueue { [self] in
            try await finishCompositionNow()
            try await pasteData("workerInsertPicture", data)
        }
    }

    private func pasteData(_ op: String, _ data: Data) async throws {
        guard let state else { throw RhwpNativeHostError.invalidResponse }
        try await adopt(owner.request(["op": op, "target": state.target], data: data))
    }

    /// Writes the document in a format other programs read. The open document keeps its own file.
    func exportMarkup(_ format: String) async throws -> Data {
        try await queued { [self] in
            try await finishCompositionNow()
            let reply = try await send("exportDocumentMarkup", ["format": format, "maxOutputBytes": markupLimit])
            guard let data = reply["data"] as? Data, !data.isEmpty, data.count <= markupLimit else {
                throw RhwpNativeHostError.invalidResponse
            }
            return data
        }
    }
}
