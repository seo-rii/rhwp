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

    func testStandardPapersAndDisplayedOrientation() throws {
        let initial = SectionPageSettings(width: 33_333, height: 44_444, marginLeft: 31, marginRight: 93,
                                         marginTop: 11, marginBottom: 7, marginHeader: 91, marginFooter: 13,
                                         marginGutter: 33, landscape: false, binding: 0)
        let sizes: [(SectionPaperPreset, UInt32, UInt32)] = [
            (.a4, 59_528, 84_189), (.a5, 41_953, 59_528), (.b5, 51_591, 72_850),
            (.letter, 61_200, 79_200), (.legal, 61_200, 100_800)
        ]
        XCTAssertEqual(SectionPaperPreset(settings: initial), .custom)
        for (preset, width, height) in sizes {
            var paper = SectionPaperDraft(initial)
            paper.select(preset)
            let portrait = try paper.settings(margins: [:])
            XCTAssertEqual(portrait.width, width)
            XCTAssertEqual(portrait.height, height)
            XCTAssertEqual(SectionPaperPreset(settings: portrait), preset)
            let shownWidth = paper.width, shownHeight = paper.height
            paper.orient(landscape: true)
            XCTAssertEqual(paper.width, shownHeight)
            XCTAssertEqual(paper.height, shownWidth)
            paper.select(preset)
            var rotated = portrait
            rotated.landscape = true
            XCTAssertEqual(try paper.settings(margins: [:]), rotated)
            paper.orient(landscape: false)
            XCTAssertEqual(try paper.settings(margins: [:]), portrait)
        }
    }

    func testCustomPaperBoundsBindingAndExactNoOp() throws {
        // Both values display as A4 in a two-decimal preset selector but neither
        // equals the canonical HWP unit count obtained from 210 × 297 mm.
        let original = SectionPageSettings(width: 59_527, height: 84_188, marginLeft: 1, marginRight: 2,
                                          marginTop: 3, marginBottom: 4, marginHeader: 5, marginFooter: 6,
                                          marginGutter: 7, landscape: true, binding: 1)
        var paper = SectionPaperDraft(original)
        XCTAssertEqual(SectionPaperPreset(settings: original), .a4)
        XCTAssertEqual(try paper.settings(margins: [:]), original)
        paper.select(.a5)
        paper.orient(landscape: false)
        paper.select(.a4)
        paper.orient(landscape: true)
        XCTAssertEqual(try paper.settings(margins: [:]), original)
        for binding: UInt8 in 0...2 {
            paper.binding = binding
            var expected = original
            expected.binding = binding
            XCTAssertEqual(try paper.settings(margins: [:]), expected)
        }
        paper.binding = 3
        XCTAssertThrowsError(try paper.settings(margins: [:]))
        paper.binding = 0
        paper.width = DocumentMeasurement.display(254, unitsPerDisplayUnit: 100)
        paper.height = "1016"
        let custom = try paper.settings(margins: [:])
        XCTAssertEqual(custom.width, 288_000)
        XCTAssertEqual(custom.height, 720)
        XCTAssertEqual(try SectionPaperDraft(custom).settings(margins: [:]), custom)
        XCTAssertThrowsError(try paper.settings(margins: [.left: "3"]))
        for invalid in ["", "abc", "NaN", "∞", "-1", "2", "1017"] {
            paper.width = invalid
            XCTAssertThrowsError(try paper.settings(margins: [:]), invalid)
        }
    }

    func testViewModeStartsAtSectionAndNoOpCreatesNoUndo() throws {
        let viewer = NativeViewer()
        defer { try? viewer.shutdown() }
        let document = try viewer.newDocument()
        let page = try viewer.page(0, document: document)
        let setup = try viewer.sectionPageSetup(on: page)
        let unchanged = try viewer.applySectionPageSetup(on: page, original: setup, settings: SectionPaperDraft(setup.settings).settings(margins: [:]))
        XCTAssertEqual(unchanged.document.revision, document.revision)
        XCTAssertFalse(unchanged.canUndo)
        XCTAssertNil(unchanged.selection)
        var changed = setup.settings
        changed.marginGutter += 97
        let edit = try viewer.applySectionPageSetup(on: page, original: setup, settings: changed)
        XCTAssertEqual(edit.selection?.focus, setup.startPosition)
        XCTAssertTrue(edit.canUndo)
        XCTAssertThrowsError(try viewer.applySectionPageSetup(on: page, original: setup, settings: changed))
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
        XCTAssertThrowsError(try viewer.applySectionPageSetup(on: page, original: setup, settings: changed))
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
        var paper = SectionPaperDraft(second.settings)
        paper.select(.legal)
        paper.orient(landscape: true)
        paper.binding = 2
        let changed = try paper.settings(margins: [.bottom: DocumentMeasurement.display(Int(second.settings.marginBottom) + 123)])
        let state = try viewer.applySectionPageSetup(on: last, original: second, settings: changed)
        XCTAssertEqual(state.selection, selection)
        func settings(_ index: Int) throws -> SectionPageSettings { try viewer.sectionPageSetup(on: page(index)).settings }
        func lastSettings() throws -> SectionPageSettings { try settings(XCTUnwrap(viewer.document).pageCount - 1) }
        XCTAssertEqual(try lastSettings(), changed)
        XCTAssertEqual(try settings(0), first.settings)
        XCTAssertEqual(try viewer.history(false).selection, selection)
        XCTAssertEqual(try lastSettings(), second.settings)
        XCTAssertEqual(try viewer.history(true).selection, selection)
        XCTAssertEqual(try lastSettings(), changed)
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        for ext in ["hwp", "hwpx"] {
            let url = dir.appendingPathComponent("page-settings.\(ext)")
            _ = try viewer.save(to: url)
            let reader = NativeViewer()
            defer { try? reader.shutdown() }
            let reopened = try reader.open(url)
            XCTAssertEqual(try reader.sectionPageSetup(on: reader.page(0, document: reopened)).settings, first.settings, ext)
            XCTAssertEqual(try reader.sectionPageSetup(on: reader.page(reopened.pageCount - 1, document: reopened)).settings, changed, ext)
        }
    }
}
