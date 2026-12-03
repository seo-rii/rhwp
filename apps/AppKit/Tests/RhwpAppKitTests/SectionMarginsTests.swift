import Foundation
import XCTest
@testable import RhwpAppKit

final class SectionMarginsTests: XCTestCase {
    func testMillimetersPreserveExactUnitsAndLeaveBodySpace() throws {
        let original = SectionPageSettings(width: 7_200, height: 14_400, marginLeft: 31, marginRight: 93,
                                          marginTop: 11, marginBottom: 7, marginHeader: 91, marginFooter: 13,
                                          marginGutter: 33, landscape: true, binding: 2)
        var fields = Dictionary(uniqueKeysWithValues: SectionPageSettings.Margin.allCases.map {
            ($0, DocumentMeasurement.display(Int(original[keyPath: $0.value])))
        })
        XCTAssertEqual(try original.replacingMargins(fields), original)
        fields[.left] = DocumentMeasurement.display(7_200)
        fields[.footer] = "0"
        var expected = original
        expected.marginLeft = 7_200
        expected.marginFooter = 0
        XCTAssertEqual(try original.replacingMargins(fields), expected)
        for invalid in ["-1", "NaN", "abc", "1mm", "1e100"] {
            XCTAssertThrowsError(try original.replacingMargins([.left: invalid]))
        }
        XCTAssertThrowsError(try original.replacingMargins([.gutter: DocumentMeasurement.display(14_400)]))
        XCTAssertThrowsError(try original.replacingMargins([.header: DocumentMeasurement.display(7_200)]))
    }

    func testViewModeStartsAtSectionAndNoOpCreatesNoUndo() throws {
        let viewer = NativeViewer()
        defer { try? viewer.shutdown() }
        let document = try viewer.newDocument()
        let page = try viewer.page(0, document: document)
        let setup = try viewer.sectionPageSetup(on: page)
        let unchanged = try viewer.applySectionMargins(on: page, original: setup, settings: setup.settings)
        XCTAssertEqual(unchanged.document.revision, document.revision)
        XCTAssertFalse(unchanged.canUndo)
        XCTAssertNil(unchanged.selection)
        var changed = setup.settings
        changed.marginGutter += 97
        let edit = try viewer.applySectionMargins(on: page, original: setup, settings: changed)
        XCTAssertEqual(edit.selection?.focus, setup.startPosition)
        XCTAssertTrue(edit.canUndo)
        XCTAssertThrowsError(try viewer.applySectionMargins(on: page, original: setup, settings: changed))
    }

    func testSectionWithoutEditableBodyDoesNotStartAnEdit() throws {
        let viewer = NativeViewer()
        defer { try? viewer.shutdown() }
        let url = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
            .appendingPathComponent("Fixtures/picture-without-editable-body.hwpx")
        let document = try viewer.open(url)
        let page = try viewer.page(0, document: document)
        let setup = try viewer.sectionPageSetup(on: page)
        XCTAssertNil(setup.startPosition)
        var changed = setup.settings
        changed.marginGutter += 97
        XCTAssertThrowsError(try viewer.applySectionMargins(on: page, original: setup, settings: changed))
        XCTAssertEqual(try viewer.sectionPageSetup(on: page).settings, setup.settings)
        XCTAssertFalse(try viewer.editorState().canUndo)
    }

    func testVisibleSectionPreservesOtherSectionAndSelectionAcrossHistoryAndSave() throws {
        let viewer = NativeViewer()
        defer { try? viewer.shutdown() }
        let fixture = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
            .appendingPathComponent("../../../../samples/semanticist21-20261124-rework/b5-no-column.hwpx").standardizedFileURL
        let original = try viewer.open(fixture)
        func page(_ index: Int) throws -> ViewerPage { try viewer.page(index, document: XCTUnwrap(viewer.document)) }
        let first = try viewer.sectionPageSetup(on: page(0))
        let last = try page(original.pageCount - 1)
        let second = try viewer.sectionPageSetup(on: last)
        XCTAssertEqual(first.section, 0)
        XCTAssertEqual(second.section, 1)
        let caret = try XCTUnwrap(first.startPosition)
        var end = caret
        end.scalarOffset += 1
        let selection = TextSelection(anchor: caret, focus: end)
        _ = try viewer.select(selection)
        var changed = second.settings
        changed.marginBottom += 123
        let state = try viewer.applySectionMargins(on: last, original: second, settings: changed)
        XCTAssertEqual(state.selection, selection)
        func settings(_ index: Int) throws -> SectionPageSettings { try viewer.sectionPageSetup(on: page(index)).settings }
        XCTAssertEqual(try settings(last.index), changed)
        XCTAssertEqual(try settings(0), first.settings)
        XCTAssertEqual(try viewer.history(false).selection, selection)
        XCTAssertEqual(try settings(last.index), second.settings)
        XCTAssertEqual(try viewer.history(true).selection, selection)
        XCTAssertEqual(try settings(last.index), changed)
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        for ext in ["hwp", "hwpx"] {
            let url = dir.appendingPathComponent("margins.\(ext)")
            _ = try viewer.save(to: url)
            let reader = NativeViewer()
            defer { try? reader.shutdown() }
            let reopened = try reader.open(url)
            XCTAssertEqual(try reader.sectionPageSetup(on: reader.page(0, document: reopened)).settings, first.settings, ext)
            XCTAssertEqual(try reader.sectionPageSetup(on: reader.page(reopened.pageCount - 1, document: reopened)).settings, changed, ext)
        }
    }
}
