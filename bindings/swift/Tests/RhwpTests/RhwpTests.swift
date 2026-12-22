import XCTest
#if canImport(AppKit)
import AppKit
#endif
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

    func testPDFSignatureChoosesImportMode() throws {
        let pdf = Data("%PDF-1.7".utf8)
        XCTAssertEqual(try NativePDFLayout.detect(pdf, requested: nil), .fidelity)
        XCTAssertEqual(try NativePDFLayout.detect(pdf, requested: .editable), .editable)
        XCTAssertNil(try NativePDFLayout.detect(Data("PK".utf8), requested: nil))
        XCTAssertThrowsError(try NativePDFLayout.detect(Data("PK".utf8), requested: .editable))
    }

    @MainActor func testPDFImportEditAndExportCopy() async throws {
        let capabilities = try Rhwp.sessionCapabilities()
        try XCTSkipUnless(capabilities["documentPdfExport"] as? Bool == true, "Requires native-skia")
        let pdf = try Data(contentsOf: repoRoot().appendingPathComponent("pdf/hwp_table_test-hwp-2020.pdf"))
        let original = try NativeDocumentSession()
        let editable = try NativeDocumentSession()
        let copy = try NativeDocumentSession()
        do {
            try await original.open(pdf)
            XCTAssertEqual(original.state?.pageCount, 3)
            try await editable.open(pdf, pdfLayout: .editable)
            let result = try await editable.query("accessibility", ["request": ["maxNodes": 128]])
            let nodes = try XCTUnwrap((result["snapshot"] as? [String: Any])?["nodes"] as? [[String: Any]])
            let cell = try XCTUnwrap(nodes.first { ($0["text"] as? String)?.contains("편집") == true })
            let start = try XCTUnwrap(cell["start"] as? [String: Any])
            try await editable.edit("setSelection", ["selection": ["anchor": start, "focus": start]])
            try await editable.text("AppKitPDF")
            let revision = editable.state?.revision
            let exported = try await editable.exportDocumentPDF()
            XCTAssertEqual(editable.state?.revision, revision)
            XCTAssertTrue(editable.isDirty)
            XCTAssertEqual(editable.state?.canUndo, true)
            try await copy.open(exported, pdfLayout: .editable)
            XCTAssertEqual(copy.state?.pageCount, 3)
            let reopened = try await copy.query("accessibility", ["request": ["maxNodes": 128]])
            let text = try XCTUnwrap((reopened["snapshot"] as? [String: Any])?["nodes"] as? [[String: Any]])
            XCTAssertTrue(text.contains { ($0["text"] as? String)?.contains("AppKitPDF") == true })
            try await original.close()
            try await editable.close()
            try await copy.close()
        } catch {
            try? await original.close()
            try? await editable.close()
            try? await copy.close()
            throw error
        }
    }

    #if canImport(AppKit)
    @MainActor func testPDFDisguisedAsHWPXIsNeverASaveTarget() async throws {
        let capabilities = try Rhwp.sessionCapabilities()
        try XCTSkipUnless(capabilities["documentPdfExport"] as? Bool == true, "Requires native-skia")
        let pdf = try Data(contentsOf: repoRoot().appendingPathComponent("pdf/hwp_table_test-hwp-2020.pdf"))
        let source = FileManager.default.temporaryDirectory.appendingPathComponent("\(UUID().uuidString).hwpx")
        try pdf.write(to: source, options: .withoutOverwriting)
        defer { try? FileManager.default.removeItem(at: source) }
        let document = RhwpDocument()
        defer { document.close() }
        document.fileURL = source
        document.fileType = RhwpDocument.hwpxType
        try document.read(from: pdf, ofType: RhwpDocument.hwpxType)
        try await document.load()
        XCTAssertNil(document.fileURL)
        let error: Error? = await withCheckedContinuation { continuation in
            document.save(to: source, ofType: RhwpDocument.hwpxType, for: .saveAsOperation) {
                continuation.resume(returning: $0)
            }
        }
        XCTAssertNotNil(error)
        XCTAssertEqual(try Data(contentsOf: source), pdf)
    }
    #endif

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
