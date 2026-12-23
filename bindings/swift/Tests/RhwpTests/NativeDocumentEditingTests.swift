import XCTest
@testable import Rhwp

/// Drives a document the way the window does.
@MainActor private final class Editor {
    let session: NativeDocumentSession
    private let catalog = EditingCatalog.shared

    init() async throws {
        session = try NativeDocumentSession()
        try await session.open()
    }

    func command(_ command: [String: Any]) async throws {
        try await session.edit("executeCommand", ["command": command])
    }

    func form(_ name: String, object: EditingObject? = nil, objects: [EditingObject] = [],
              row: EditingValue? = nil) async throws -> EditingForm? {
        let request = EditingRequest(name: name, object: object, objects: objects, row: row)
        guard case let .form(form) = try await session.start(request, page: 0) else { return nil }
        return form
    }

    /// Runs an entry, typing `texts` into its fields by label.
    func run(_ name: String, _ texts: [String: String] = [:], button: String? = nil,
             object: EditingObject? = nil, row: EditingValue? = nil) async throws {
        guard let form = try await form(name, object: object, row: row) else { return }
        let action = catalog.actions[name]!
        var values = EditingFormValues(action.inputs, choices: catalog.choices, scope: form.scope)
        for (label, text) in texts {
            values.texts[try XCTUnwrap(values.fields.firstIndex { $0.label == label }, label)] = text
        }
        let send = button == nil ? action.send : action.buttons.first { $0.label == button }?.send
        try await session.send(XCTUnwrap(send).filled(from: values.result()), from: form)
    }

    var caret: (x: Double, y: Double) {
        get throws {
            let caret = try XCTUnwrap(session.caret)
            let height = try XCTUnwrap(caret["height"] as? Double)
            return (try XCTUnwrap(caret["x"] as? Double) + 1, try XCTUnwrap(caret["y"] as? Double) + height / 2)
        }
    }

    func click(_ point: (x: Double, y: Double), extend: Bool = false) async throws {
        try await session.submitSelection(page: 0, x: point.x, y: point.y, extend: extend).value
    }

    func text() async throws -> String {
        let reply = try await session.query("accessibility", ["request": ["maxNodes": 128]])
        let nodes = (reply["snapshot"] as? [String: Any])?["nodes"] as? [[String: Any]]
        return (nodes ?? []).compactMap { $0["text"] as? String }.joined(separator: "\n")
    }
}

final class NativeDocumentEditingTests: XCTestCase {
    @MainActor private func edit(_ body: (Editor) async throws -> Void) async throws {
        let capabilities = try Rhwp.sessionCapabilities()
        try XCTSkipUnless(capabilities["renderTiledRegion"] as? Bool == true, "Requires native-skia")
        let editor = try await Editor()
        do { try await body(editor) } catch { try? await editor.session.close(); throw error }
        try await editor.session.close()
    }

    @MainActor func testHeaderAndNoteAreEditedInTheDocument() async throws {
        try await edit { editor in
            let session = editor.session
            try await session.text("본문")
            try await editor.run("header")
            XCTAssertEqual(session.story?.title, "머리말")
            try await session.text("머리글")
            let header = try editor.caret
            try await editor.run("leaveStory")
            XCTAssertNil(session.story)
            // A double click on the header edits it again.
            let entered = try await session.submitStoryEntry(page: 0, x: header.x, y: header.y).value
            XCTAssertTrue(entered)
            XCTAssertEqual(session.story?.title, "머리말")
            XCTAssertEqual(session.ime?.text, "머리글")
            try await session.submitSelection(page: 0, x: header.x - 8, y: header.y, extend: false, unit: "word").value
            XCTAssertTrue(session.hasTextSelection)
            try await editor.run("leaveStory")
            try await editor.run("footnote")
            XCTAssertEqual(session.story?.title, "각주")
            try await session.text("풀이")
            try await editor.run("leaveStory")
            XCTAssertNil(session.story)
            let body = try editor.caret
            let ordinary = try await session.submitStoryEntry(page: 0, x: body.x - 40, y: body.y).value
            XCTAssertFalse(ordinary)
            try await session.edit("undo")
            XCTAssertTrue(session.isDirty)
        }
    }

    @MainActor func testCellsAreChosenByDraggingAndChangedTogether() async throws {
        try await edit { editor in
            let session = editor.session
            try await session.text("앞")
            try await editor.run("table")
            try await session.edit("undo")
            XCTAssertFalse(session.isInCell)
            XCTAssertEqual(session.ime?.text, "앞")
            try await editor.run("table", ["줄 수": "3", "칸 수": "3"])
            XCTAssertTrue(session.isInCell)
            let first = try editor.caret
            try await session.text("1")
            try await editor.command(["command": "navigateTableCell", "direction": "next"])
            let second = try editor.caret
            try await session.text("2")
            try await editor.click(first)
            try await editor.click(second, extend: true)
            XCTAssertEqual(session.cells?.count, 2)
            XCTAssertEqual(session.selectionRects.count, 2)
            XCTAssertFalse(session.hasTextSelection)
            try await editor.run("mergeCells")
            XCTAssertNil(session.cells)
            let merged = try await editor.text()
            XCTAssertTrue(merged.contains("1") && merged.contains("2"), merged)

            try await editor.run("cellShape", ["배경색": "#FFEECC"])
            let shape = try await editor.form("cellShape")
            let action = try XCTUnwrap(EditingCatalog.shared.actions["cellShape"])
            let values = EditingFormValues(action.inputs, choices: EditingCatalog.shared.choices,
                                           scope: try XCTUnwrap(shape?.scope))
            XCTAssertTrue(values.shown.contains { $0.caseInsensitiveCompare("#FFEECC") == .orderedSame })

            let position = try XCTUnwrap(session.state?.selection?["focus"])
            let fragment = try await session.copyObject(["kind": "table", "position": position])
            let other = try await Editor()
            try await other.session.submitPasteFragment(fragment).value
            let pasted = try await other.text()
            XCTAssertTrue(pasted.contains("2"), pasted)
            try await other.session.close()
        }
    }

    @MainActor func testListsAndDialogsHoldTheCurrentValues() async throws {
        try await edit { editor in
            let session = editor.session
            try await editor.run("pageSetup", ["왼쪽 여백 (mm)": "25"])
            let form = try await editor.form("pageSetup")
            let action = try XCTUnwrap(EditingCatalog.shared.actions["pageSetup"])
            let values = EditingFormValues(action.inputs, choices: EditingCatalog.shared.choices,
                                           scope: try XCTUnwrap(form?.scope))
            let left = try XCTUnwrap(values.fields.firstIndex { $0.label == "왼쪽 여백 (mm)" })
            XCTAssertEqual(values.shown[left], "25")

            try await session.text("메모할 글")
            try await editor.command(["command": "moveWordLeft", "extendSelection": true])
            try await editor.run("memo", ["메모": "확인"])
            var rows = try await editor.form("memos")?.rows ?? []
            XCTAssertEqual(rows.count, 1)
            try await editor.run("memos", ["메모": "고침"], button: "메모 글 바꾸기", row: rows[0])
            rows = try await editor.form("memos")?.rows ?? []
            XCTAssertTrue("\(rows)".contains("고침"))
            // A dialog must not change a document that was edited meanwhile.
            let opened = try await editor.form("pageSetup")
            try await session.text("더")
            do {
                try await session.send(.object(["command": .text("selectAll")]), from: try XCTUnwrap(opened))
                XCTFail("A stale dialog was applied.")
            } catch let error as RhwpNativeHostError { XCTAssertNotNil(error.errorDescription) }
        }
    }

    @MainActor func testObjectsUnderThePointerAreMovedGroupedAndCopied() async throws {
        try await edit { editor in
            let session = editor.session
            try await session.text("도형")
            for size in ["20", "30"] {
                try await editor.run("shape", ["너비 (mm)": size, "높이 (mm)": "10"])
                for _ in 0..<3 { try await editor.command(["command": "splitParagraph"]) }
            }
            func shapes() async throws -> [EditingObject] {
                var found: [EditingObject] = []
                for y in stride(from: 60.0, to: 500, by: 12) {
                    for x in stride(from: 80.0, to: 400, by: 24) {
                        if let object = try await session.object(page: 0, x: x, y: y),
                           !found.contains(where: { $0.address == object.address }) { found.append(object) }
                    }
                }
                return found
            }
            let objects = try await shapes()
            XCTAssertEqual(objects.count, 2)
            let group = try XCTUnwrap(EditingCatalog.shared.actions["group"])
            XCTAssertFalse(session.offers(group, on: objects[0], with: [objects[0]]))
            XCTAssertTrue(session.offers(group, on: objects[0], with: objects))
            _ = try await editor.form("group", object: objects[0], objects: objects)
            let grouped = try await shapes()
            XCTAssertEqual(grouped.count, 1)
            let ungroup = try XCTUnwrap(EditingCatalog.shared.actions["ungroup"])
            XCTAssertTrue(session.offers(ungroup, on: grouped[0], with: []))
            XCTAssertFalse(session.offers(ungroup, on: objects[0], with: []))
            _ = try await editor.form("ungroup", object: grouped[0])
            let released = try await shapes()
            XCTAssertEqual(released.count, 2)
        }
    }

    @MainActor func testTablesFromOtherAppsArePastedAndTheDocumentIsExported() async throws {
        try await edit { editor in
            let session = editor.session
            try await session.submitPasteHTML("<p>앞</p><table><tr><td>가</td><td>나</td></tr></table>").value
            let text = try await editor.text()
            XCTAssertTrue(text.contains("나"), text)
            let picture = try Data(contentsOf: repositoryRoot().appendingPathComponent("assets/logo/logo-32.png"))
            try await session.submitPastePicture(picture).value
            let html = try await session.exportMarkup("html")
            XCTAssertTrue(String(decoding: html, as: UTF8.self).contains("<table"))
            let word = try await session.exportMarkup("docx")
            XCTAssertTrue(word.starts(with: "PK".utf8))
            XCTAssertTrue(session.isDirty)
        }
    }
}
