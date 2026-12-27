import XCTest
@testable import Rhwp

final class RhwpTests: XCTestCase {
    func testPageEncoding() {
        XCTAssertEqual(RhwpPage.all.ffiValue, -1)
        XCTAssertEqual(RhwpPage.index(0).ffiValue, 0)
        XCTAssertEqual(RhwpPage.index(7).ffiValue, 7)
    }

    func testResultOutputFiles() {
        let result = RhwpExportResult(
            ok: true,
            pageCount: 1,
            files: ["/tmp/page.txt"],
            imageCount: nil,
            error: nil
        )

        XCTAssertEqual(result.outputFiles, [URL(fileURLWithPath: "/tmp/page.txt")])
    }

    func testLegacyHeaderStillSupportsExplicitPageEditing() throws {
        let state = try NativeDocumentState(["documentId": 1, "revision": 2, "fontGeneration": 3, "pageCount": 1])
        let edit = try NativePageContentEdit(kind: .header, page: 0, state: state, payload: [
            "section": 0,
            "applyTo": 0,
            "paragraphs": [["editable": true, "text": "기존 머리말"]],
        ])

        XCTAssertNil(edit.bounds)
        XCTAssertEqual(try edit.command(drafts: [0: "수정한 머리말"])?["command"] as? String, "setHeaderFooterText")
    }

    func testPageContentContextRequiresSameDocumentRevisionAndFonts() throws {
        let original = try NativeDocumentState(["documentId": 1, "revision": 2, "fontGeneration": 3, "pageCount": 1])
        XCTAssertTrue(original.matchesPageContentContext(original))
        XCTAssertFalse(original.matchesPageContentContext(nil))
        for value in [["documentId": 0, "revision": 2, "fontGeneration": 3, "pageCount": 1],
                      ["documentId": 1, "revision": 3, "fontGeneration": 3, "pageCount": 1],
                      ["documentId": 1, "revision": 2, "fontGeneration": 4, "pageCount": 1]] {
            XCTAssertFalse(original.matchesPageContentContext(try NativeDocumentState(value)))
        }
    }

    func testReadTextCallsNativeLibraryWithoutExportingTxt() throws {
        let inputFile = repoRoot().appendingPathComponent("samples/basic/KTX.hwp")

        let document = try Rhwp.readText(inputFile: inputFile, page: .index(0))

        XCTAssertTrue(document.ok)
        XCTAssertGreaterThan(document.pageCount ?? 0, 0)
        XCTAssertEqual(document.pages?.count, 1)
        XCTAssertEqual(document.pages?.first?.index, 0)
        XCTAssertFalse(document.text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
    }

    func testExportTextCallsNativeLibrary() throws {
        let inputFile = repoRoot().appendingPathComponent("samples/basic/KTX.hwp")
        let outputDirectory = FileManager.default.temporaryDirectory
            .appendingPathComponent("rhwp-swift-\(UUID().uuidString)")

        let result = try Rhwp.exportText(
            inputFile: inputFile,
            outputDirectory: outputDirectory,
            page: .index(0)
        )

        XCTAssertTrue(result.ok)
        XCTAssertGreaterThan(result.pageCount ?? 0, 0)
        XCTAssertEqual(result.outputFiles.count, 1)
        XCTAssertTrue(FileManager.default.fileExists(atPath: result.outputFiles[0].path))
    }

    private func repoRoot() -> URL {
        URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
    }
}
