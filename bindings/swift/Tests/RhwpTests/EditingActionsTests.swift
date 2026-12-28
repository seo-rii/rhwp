import XCTest
@testable import Rhwp

final class EditingActionsTests: XCTestCase {
    private struct Cases: Decodable {
        struct Evaluation: Decodable {
            let scope: EditingValue
            let template: EditingValue
            let result: EditingValue?
            let missing: Bool?
        }
        struct Form: Decodable {
            let action: EditingInputs
            let scope: EditingValue
            let shown: [String: String]
            let input: [String: String]
            let values: EditingValue?
            let changes: EditingValue?
            let merged: EditingValue?
            let invalid: String?
        }
        let choices: [String: EditingValue]
        let evaluate: [Evaluation]
        let forms: [Form]
    }

    func testSharedCasesMatchTheOtherApps() throws {
        let file = repositoryRoot().appendingPathComponent("apps/Shared/editing-actions.cases.json")
        let cases = try JSONDecoder().decode(Cases.self, from: Data(contentsOf: file))
        XCTAssertFalse(cases.evaluate.isEmpty || cases.forms.isEmpty)
        for item in cases.evaluate {
            if item.missing == true {
                XCTAssertThrowsError(try item.template.filled(from: item.scope)) { XCTAssertTrue($0 is EditingValueMissing) }
            } else {
                XCTAssertEqual(try item.template.filled(from: item.scope), item.result ?? .null)
            }
        }
        for item in cases.forms {
            var form = EditingFormValues(item.action, choices: cases.choices, scope: item.scope)
            let keys = form.fields.map(\.key)
            XCTAssertEqual(Dictionary(uniqueKeysWithValues: zip(keys, form.shown)), item.shown)
            for (key, text) in item.input { form.texts[try XCTUnwrap(keys.firstIndex(of: key))] = text }
            do {
                let scope = try form.result()
                XCTAssertNil(item.invalid)
                XCTAssertEqual(scope.at("values"), item.values)
                XCTAssertEqual(scope.at("changes"), item.changes)
                XCTAssertEqual(scope.at("merged"), item.merged)
            } catch let error as EditingFormValues.Invalid {
                XCTAssertEqual(error.field.label, item.invalid)
            }
        }
    }

    func testEveryMenuEntryCanBeDrawnAndSent() {
        let catalog = EditingCatalog.shared
        for name in catalog.menus.flatMap(\.actions).compactMap({ $0 }) {
            XCTAssertNotNil(catalog.actions[name], name)
        }
        for (name, action) in catalog.actions {
            XCTAssertNotEqual(action.send == nil, action.buttons.isEmpty, name)
            for field in EditingFormValues(action.inputs, choices: catalog.choices, scope: .object([:])).fields {
                XCTAssertEqual(field.kind == .choice, !field.items(catalog.choices).isEmpty, "\(name) \(field.key)")
            }
        }
    }

    func testOnlyChangedFormFieldsAreFilled() throws {
        let fields = try XCTUnwrap(EditingCatalog.shared.actions["fillFields"]?.repeated)
        let rows = try EditingValue([["fieldId": 3, "name": "이름", "value": "홍길동"],
                                     ["fieldId": 4, "name": "", "value": ""]]).list ?? []
        XCTAssertEqual(try fields.filled(rows, ["홍길동", "서울"]), try EditingValue([["fieldId": 4, "value": "서울"]]))
        XCTAssertThrowsError(try fields.filled(rows, ["홍길동", ""]))
        XCTAssertEqual(EditingAction.rowLabel(rows[0], ["name"]), "이름")
        XCTAssertEqual(EditingAction.rowLabel(rows[1], ["name"]), "이름 없음")
    }
}

func repositoryRoot() -> URL {
    (0..<5).reduce(URL(fileURLWithPath: #filePath)) { url, _ in url.deletingLastPathComponent() }
}
