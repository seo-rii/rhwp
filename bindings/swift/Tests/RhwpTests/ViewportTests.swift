import XCTest
@testable import Rhwp

final class ViewportTests: XCTestCase {
    private func fixture() throws -> Data {
        let root = (0..<5).reduce(URL(fileURLWithPath: #filePath)) { url, _ in url.deletingLastPathComponent() }
        return try Data(contentsOf: root.appendingPathComponent("samples/hwp3-sample14-hwp5.hwpx"))
    }

    func testLayoutStampsAndLegacyState() throws {
        var info: [String: Any] = ["documentId": 1, "revision": 0, "fontGeneration": 0, "pageCount": 1]
        let legacy = try NativeDocumentState(info)
        XCTAssertTrue(legacy.pageCountComplete)
        XCTAssertEqual(legacy.layoutGeneration, 0)
        info["pageCountComplete"] = false
        XCTAssertThrowsError(try NativeDocumentState(info))
        info["layoutGeneration"] = 0
        let first = try NativeDocumentState(info)
        XCTAssertFalse(first.matchesPageContentContext(first))
        info["pageCount"] = 4
        XCTAssertTrue(first.matchesLayout(try NativeDocumentState(info)))
        info["layoutGeneration"] = 1
        info["pageCount"] = 2
        XCTAssertFalse(first.matchesLayout(try NativeDocumentState(info)))
        info["pageCountComplete"] = true
        XCTAssertFalse(legacy.matchesPageContentContext(try NativeDocumentState(info)))
    }

    @MainActor func testProgressiveOpenThenEditAndReplace() async throws {
        let capabilities = try Rhwp.sessionCapabilities()
        try XCTSkipUnless(capabilities["workerOpenViewport"] as? Bool == true &&
                          capabilities["renderTiledRegion"] as? Bool == true, "Requires viewport and native-skia")
        let session = try NativeDocumentSession()
        do {
            var first: NativeDocumentState?
            var blocked: Task<Void, Error>?
            var save: Task<Void, Error>?
            var preview: Task<[CGSize], Error>?
            session.didChange = {
                guard first == nil, let state = session.state, !state.pageCountComplete else { return }
                first = state
                blocked = session.submitEdit("beginEdit")
                save = Task {
                    try await session.save(format: "hwpx") { _ in XCTFail("A partial document was saved") }
                }
                preview = Task { try await session.pageSizes(from: 0, count: 1, expected: state) }
            }
            try await session.openForDisplay(fixture())
            let partial = try XCTUnwrap(first)
            let complete = try XCTUnwrap(session.state)
            XCTAssertGreaterThan(partial.pageCount, 0)
            XCTAssertLessThan(partial.pageCount, complete.pageCount)
            XCTAssertNil(partial.selection)
            XCTAssertEqual(partial.documentID, complete.documentID)
            XCTAssertEqual(partial.revision, complete.revision)
            XCTAssertTrue(complete.pageCountComplete)
            XCTAssertGreaterThan(complete.layoutGeneration, partial.layoutGeneration)
            XCTAssertNotNil(complete.selection)
            for action in [blocked, save] {
                do {
                    try await XCTUnwrap(action).value
                    XCTFail("Editing or saving was accepted before layout completed")
                } catch RhwpNativeHostError.failed(code: "layoutPending", message: _) {}
            }
            let initial = try await XCTUnwrap(preview).value
            let sizes = try await session.pageSizes(from: 0, count: 3, expected: complete)
            XCTAssertEqual(sizes.count, 3)
            XCTAssertEqual(initial.first, sizes.first)
            let frame = try await session.raster(page: 0, x: 0, y: 0, width: 8, height: 8, scale: 1, displayTile: true)
            XCTAssertEqual(frame.layoutGeneration, complete.layoutGeneration)
            do {
                _ = try await session.pageSizes(from: 0, count: 1, expected: partial)
                XCTFail("Adopted a size from an earlier layout generation")
            } catch is CancellationError {}
            try await session.open()
            XCTAssertNotEqual(session.state?.documentID, complete.documentID)
            do {
                _ = try await session.pageSizes(from: 0, count: 1, expected: complete)
                XCTFail("Old page sizes adopted for the new document")
            } catch is CancellationError {}
            try await session.close()
        } catch {
            try? await session.close()
            throw error
        }
    }

    @MainActor func testPageSizeFailureIsIsolatedToTheAffectedPage() async throws {
        let capabilities = try Rhwp.sessionCapabilities()
        try XCTSkipUnless(capabilities["pageSizes"] as? Bool == true &&
                          capabilities["renderTiledRegion"] as? Bool == true, "Requires pageSizes and native-skia")
        let session = try NativeDocumentSession()
        try await session.open(fixture())
        let current = try XCTUnwrap(session.state)
        let good = ["width": 720.0, "height": 900.0]
        let bad = ["width": 0.0, "height": 900.0]
        var requests: [String] = []
        let sizes = try await session.readPageSizes(from: 1, count: 2, expected: current) { op, args in
            requests.append(op)
            if op == "pageSizes" {
                XCTAssertEqual(args["firstPage"] as? Int, 1)
                XCTAssertEqual(args["pageCount"] as? Int, 2)
                return ["kind": op, "firstPage": 1, "sizes": [good, bad], "target": current.target]
            }
            XCTAssertEqual(args["page"] as? Int, 1)
            return ["kind": op, "page": 1, "size": good, "target": current.target]
        }
        XCTAssertEqual(sizes, [CGSize(width: 720, height: 900)])
        XCTAssertEqual(requests, ["pageSizes", "pageSize"])
        requests.removeAll()
        do {
            _ = try await session.readPageSizes(from: 2, count: 1, expected: current) { op, _ in
                requests.append(op)
                return ["kind": op, "firstPage": 2, "sizes": [bad], "target": current.target]
            }
            XCTFail("An invalid page was accepted")
        } catch RhwpNativeHostError.invalidResponse {}
        XCTAssertEqual(requests, ["pageSizes"])
        requests.removeAll()
        do {
            _ = try await session.readPageSizes(from: 1, count: 2, expected: current) { op, _ in
                requests.append(op)
                var old = current.target
                old["revision"] = current.revision + 1
                return ["kind": op, "firstPage": 1, "sizes": [good, bad], "target": old]
            }
            XCTFail("Stale response was retried")
        } catch is CancellationError {}
        XCTAssertEqual(requests, ["pageSizes"])
        try await session.close()
    }

    @MainActor func testCloseDrainsInputWithoutWaitingForLayout() async throws {
        let capabilities = try Rhwp.sessionCapabilities()
        try XCTSkipUnless(capabilities["workerOpenViewport"] as? Bool == true &&
                          capabilities["renderTiledRegion"] as? Bool == true, "Requires viewport and native-skia")
        let session = try NativeDocumentSession()
        var closing: Task<Void, Error>?
        session.didChange = {
            guard closing == nil, session.state?.pageCountComplete == false else { return }
            closing = Task { @MainActor in
                // RhwpDocument.canClose waits for delivered input before asking
                // AppKit to close, even while a read-only preview is visible.
                await session.drainInput()
                XCTAssertEqual(session.state?.pageCountComplete, false)
                try await session.close()
            }
        }
        do {
            try await session.openForDisplay(fixture())
            XCTFail("The close request waited for full pagination")
        } catch is CancellationError {}
        try await XCTUnwrap(closing).value
        XCTAssertNil(session.state?.selection)

        let editable = try NativeDocumentSession()
        try await editable.open()
        let input = editable.submitText("한")
        await editable.drainInput()
        XCTAssertTrue(editable.isDirty, "The save prompt must see the last delivered input")
        try await input.value
        try await editable.close()
    }

    @MainActor func testFailedReplacementResumesVisiblePreview() async throws {
        let capabilities = try Rhwp.sessionCapabilities()
        try XCTSkipUnless(capabilities["workerOpenViewport"] as? Bool == true &&
                          capabilities["renderTiledRegion"] as? Bool == true, "Requires viewport and native-skia")
        let session = try NativeDocumentSession()
        var replacement: Task<Void, Error>?
        var first: NativeDocumentState?
        session.didChange = {
            guard first == nil, let preview = session.state, !preview.pageCountComplete else { return }
            first = preview
            replacement = Task { try await session.openForDisplay(Data("invalid".utf8)) }
        }
        do {
            do { try await session.openForDisplay(fixture()) } catch is CancellationError {}
            let attempt = try XCTUnwrap(replacement)
            do {
                try await attempt.value
                XCTFail("Invalid replacement was accepted")
            } catch is RhwpNativeHostError {}
            let visible = try XCTUnwrap(session.state)
            XCTAssertEqual(visible.documentID, first?.documentID)
            XCTAssertTrue(visible.pageCountComplete)
            XCTAssertNotNil(visible.selection)
            try await session.text("한")
            XCTAssertTrue(session.isDirty)
            try await session.close()
        } catch {
            try? await session.close()
            throw error
        }
    }

    @MainActor func testFailedReplacementPublishesFinalPreviewDuringRefresh() async throws {
        let capabilities = try Rhwp.sessionCapabilities()
        try XCTSkipUnless(capabilities["workerOpenViewport"] as? Bool == true &&
                          capabilities["renderTiledRegion"] as? Bool == true, "Requires viewport and native-skia")
        let session = try NativeDocumentSession()
        var displayed: NativeDocumentState?
        session.didChange = { displayed = session.state }
        do {
            let data = try fixture()
            var finished = false
            let opening = Task { @MainActor in
                defer { finished = true }
                try await session.openForDisplay(data)
            }
            // refresh() adopts the selection before awaiting caret and IME geometry.
            // Request a replacement while observers still see the partial layout.
            while session.state?.selection == nil && !finished { await Task.yield() }
            let preview = try XCTUnwrap(displayed)
            XCTAssertFalse(preview.pageCountComplete)
            XCTAssertEqual(session.state?.pageCountComplete, true)
            do {
                try await session.openForDisplay(Data("invalid".utf8))
                XCTFail("Invalid replacement was accepted")
            } catch is RhwpNativeHostError {}
            do {
                try await opening.value
                XCTFail("The replacement did not interrupt activation")
            } catch is CancellationError {}
            let completed = try XCTUnwrap(displayed)
            XCTAssertEqual(completed.documentID, preview.documentID)
            XCTAssertTrue(completed.matchesPageContentContext(session.state))
            XCTAssertNotNil(completed.selection)
            try await session.close()
        } catch {
            try? await session.close()
            throw error
        }
    }

    @MainActor func testCancelPreviewAndFallbackToLegacyOpen() async throws {
        var capabilities = try Rhwp.sessionCapabilities()
        try XCTSkipUnless(capabilities["workerOpenViewport"] as? Bool == true &&
                          capabilities["renderTiledRegion"] as? Bool == true, "Requires viewport and native-skia")
        let data = try fixture()
        let session = try NativeDocumentSession()
        var opening: Task<Void, Error>?
        session.didChange = { if session.state?.pageCountComplete == false { opening?.cancel() } }
        opening = Task { try await session.openForDisplay(data) }
        do {
            try await opening?.value
            XCTFail("Cancelled preview entered the editor")
        } catch is CancellationError {}
        XCTAssertNil(session.state?.selection)
        try await session.close()

        capabilities.removeValue(forKey: "workerOpenViewport")
        capabilities.removeValue(forKey: "pageSizes")
        let legacy = try NativeDocumentSession(capabilities: capabilities)
        do {
            legacy.didChange = { XCTAssertEqual(legacy.state?.pageCountComplete, true) }
            try await legacy.openForDisplay(data)
            let state = try XCTUnwrap(legacy.state)
            let sizes = try await legacy.pageSizes(from: 0, count: 3, expected: state)
            XCTAssertEqual(sizes.count, 1)
            XCTAssertGreaterThan(sizes[0].width, 0)
            try await legacy.close()
        } catch {
            try? await legacy.close()
            throw error
        }
    }
}
