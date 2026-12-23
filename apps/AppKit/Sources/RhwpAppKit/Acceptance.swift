import Foundation
import Rhwp
#if canImport(AppKit)
import AppKit
#endif

struct AcceptanceFailure: LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}

private func require(_ value: Bool, _ reason: String) throws {
    guard value else { throw AcceptanceFailure(reason) }
}

@MainActor func exerciseHost(fixture: URL) async throws {
    let blank = try NativeDocumentSession()
    let form = try NativeDocumentSession()
    let directory = FileManager.default.temporaryDirectory.appendingPathComponent("rhwp-appkit-\(UUID().uuidString)")
    try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false)
    defer { try? FileManager.default.removeItem(at: directory) }
    do {
        try await blank.open()
        try require(blank.isPristineBlank && !blank.isDirty && blank.ime?.text == "", "blank document")
        let first = blank.submitText("가😀")
        let started = blank.submitText("ㅎ", marked: true)
        let continued = blank.submitText("하", marked: true)
        try await first.value; try await started.value; try await continued.value
        try require(blank.ime?.text == "가😀하" && blank.ime?.preedit == NSRange(location: 3, length: 1), "ordered UTF-16 marked input")
        try await blank.finishComposition(cancel: true)
        try require(blank.ime?.text == "가😀", "Korean composition cancellation")
        try await blank.text("ㅎ", marked: true); try await blank.text("한")
        try require(blank.ime?.text == "가😀한" && blank.ime?.preedit == nil && blank.isDirty, "Korean commit")
        try await blank.edit("undo"); try require(blank.ime?.text == "가😀", "atomic composition undo")
        try await blank.edit("redo"); try require(blank.ime?.text == "가😀한", "composition redo")
        do {
            try await blank.save(format: "hwpx") { _ in throw AcceptanceFailure("injected write failure") }
            throw AcceptanceFailure("write failure was ignored")
        } catch let error as AcceptanceFailure where error.message == "injected write failure" {}
        try require(blank.isDirty, "failed save retains edits")
        for format in ["hwpx", "hwp"] {
            let url = directory.appendingPathComponent("round-trip.\(format)")
            try await blank.save(format: format) { try $0.write(to: url, options: .atomic) }
            try require(!blank.isDirty, "successful save acknowledgement")
            let read = try NativeDocumentSession()
            do {
                try await read.open(Data(contentsOf: url))
                try require(read.ime?.text == "가😀한", "reopened \(format) text")
                try await read.close()
            } catch { try? await read.close(); throw error }
        }
        try await form.open(Data(contentsOf: fixture))
        let result = try await form.query("accessibility", ["request": ["maxNodes": 128]])
        guard let nodes = (result["snapshot"] as? [String: Any])?["nodes"] as? [[String: Any]],
              let position = nodes.compactMap({ $0["start"] as? [String: Any] }).first(where: {
                  (($0["cellPath"] as? [Any])?.count ?? 0) >= 2
              }) else { throw AcceptanceFailure("nested table fixture") }
        try await form.edit("setSelection", ["selection": ["anchor": position, "focus": position]])
        let original = form.ime?.text
        try await form.text("연", marked: true); try await form.text("연구")
        try require(form.ime?.text.contains("연구") == true, "nested cell text input")
        try await form.edit("undo"); try require(form.ime?.text == original, "nested cell undo")
        guard let size = (try await form.query("pageSize", ["page": 0]))["size"] as? [String: Any],
              let width = size["width"] as? Double, let height = size["height"] as? Double else {
            throw AcceptanceFailure("page geometry")
        }
        let painted = try await form.raster(page: 0, x: 0, y: 0, width: width, height: height, scale: 1.25)
        try require(painted.width > 0 && painted.height > 0 && painted.pixels.contains { $0 < 128 }, "native Skia form pixels")
        let sampling = try await form.raster(page: 0, x: 0.25 / 1.25, y: 0.25 / 1.25,
            width: 513.5 / 1.25, height: 513.5 / 1.25, scale: 1.25, displayTile: true)
        try require(sampling.width == 514 && sampling.height == 514, "fractional Retina tile sampling")
        try require(blank.ime?.text == "가😀한", "separate document workers")
        if blank.clipboardFragmentLimit > 0 {
            try await blank.edit("executeCommand", ["command": ["command": "selectAll"]])
            do {
                try await blank.submitCopy(cut: true) { _ in throw AcceptanceFailure("clipboard busy") }.value
                throw AcceptanceFailure("cut ignored a failed publication")
            } catch let error as AcceptanceFailure where error.message == "clipboard busy" {}
            try require(blank.ime?.text == "가😀한", "failed clipboard publication retains the selection")
            var fragment: Data?
            try await blank.submitCopy(cut: false) { fragment = $0["fragment"] as? Data }.value
            guard let fragment else { throw AcceptanceFailure("rich clipboard data") }
            let destination = try NativeDocumentSession()
            do {
                try await destination.open()
                try await destination.submitPasteFragment(fragment).value
                try require(destination.ime?.text == "가😀한", "separate worker fragment paste")
                try await destination.edit("undo")
                try require(destination.ime?.text == "", "fragment paste uses one undo entry")
                try await destination.close()
            } catch { try? await destination.close(); throw error }
        }
        try await form.close(); try await blank.close()
    } catch {
        try? await form.close(); try? await blank.close(); throw error
    }
    let pdf = directory.appendingPathComponent("source.pdf")
    try await exercisePDFImport(pdf)
    #if canImport(AppKit)
    try await exerciseAppKitWindow(directory, pdf: pdf)
    #endif
}

@MainActor private func exercisePDFImport(_ url: URL) async throws {
    let source = try NativeDocumentSession()
    let editable = try NativeDocumentSession()
    do {
        try await source.open()
        try await source.text("RHWP PDF preview")
        let data = try await source.exportDocumentPDF()
        try require(source.isDirty, "PDF export preserves pending edits")
        try data.write(to: url, options: .withoutOverwriting)
        try await editable.open(data, pdfLayout: .editable)
        try require(editable.state?.pageCount == 1, "editable PDF import")
        try await editable.close()
        try await source.close()
    } catch {
        try? await editable.close()
        try? await source.close()
        throw error
    }
}

#if canImport(AppKit)
@MainActor private func exerciseAppKitWindow(_ directory: URL, pdf: URL) async throws {
    _ = NSApplication.shared
    let controller = RhwpDocumentController()
    let original = try Data(contentsOf: pdf)
    let type = try controller.typeForContents(of: pdf)
    guard type == RhwpDocument.pdfType,
          let imported = try controller.makeDocument(withContentsOf: pdf, ofType: type) as? RhwpDocument else {
        throw AcceptanceFailure("AppKit PDF document type")
    }
    defer { imported.close() }
    try await imported.load()
    guard imported.fileURL == nil, imported.fileType == RhwpDocument.hwpxType,
          let reader = imported.session, reader.state?.pageCount == 1 else {
        throw AcceptanceFailure("AppKit PDF must be detached before saving")
    }
    let rejected: Bool = await withCheckedContinuation { continuation in
        imported.save(to: pdf, ofType: RhwpDocument.hwpxType, for: .saveAsOperation) {
            continuation.resume(returning: $0 != nil)
        }
    }
    try require(rejected, "AppKit must reject saving over the source PDF")
    let copy = try await reader.exportDocumentPDF()
    try copy.write(to: directory.appendingPathComponent("copy.pdf"), options: .withoutOverwriting)
    try require(try Data(contentsOf: pdf) == original, "AppKit PDF export preserves its source")

    let closedBeforeLoad = RhwpDocument()
    controller.addDocument(closedBeforeLoad)
    closedBeforeLoad.makeWindowControllers()
    closedBeforeLoad.close()
    await Task.yield()
    do {
        try await closedBeforeLoad.load()
        throw AcceptanceFailure("a closed window started a document worker")
    } catch is CancellationError {}
    try require(closedBeforeLoad.session == nil, "closing during startup releases the worker")

    guard let document = try controller.makeUntitledDocument(ofType: RhwpDocument.hwpxType) as? RhwpDocument else {
        throw AcceptanceFailure("AppKit document type")
    }
    controller.addDocument(document)
    document.makeWindowControllers()
    defer { document.close() }
    try await document.load()
    guard let session = document.session, let window = document.windowControllers.first?.window,
          let root = window.contentView, let scroll = root.subviews.compactMap({ $0 as? NSScrollView }).first,
          let view = scroll.documentView, let input = view as? NSTextInputClient else {
        throw AcceptanceFailure("AppKit window and text input client")
    }
    document.showWindows()
    window.makeFirstResponder(view)
    let unspecified = NSRange(location: NSNotFound, length: 0)
    input.insertText("😀", replacementRange: unspecified)
    input.setMarkedText("ㅎ", selectedRange: NSRange(location: 1, length: 0), replacementRange: unspecified)
    try require(input.hasMarkedText() && input.markedRange() == NSRange(location: 2, length: 1), "synchronous Cocoa preedit")
    input.setMarkedText("한", selectedRange: NSRange(location: 1, length: 0), replacementRange: NSRange(location: 0, length: 1))
    input.insertText("한", replacementRange: unspecified)
    await session.drainInput()
    try require(session.ime?.text == "😀한" && document.isDocumentEdited, "AppKit Korean insert callbacks")
    var located = NSRange()
    let rect = input.firstRect(forCharacterRange: NSRange(location: 3, length: 0), actualRange: &located)
    try require(rect.height > 0 && located.location == 3, "AppKit candidate screen coordinates")
    guard let windowController = window.windowController else { throw AcceptanceFailure("AppKit document controller") }
    try await exerciseEditingMenu(controller, window: window, session: session)
    try await exercisePageContent(in: view, controller: windowController, session: session)
    let destination = directory.appendingPathComponent("appkit-save.hwpx")
    try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
        document.save(to: destination, ofType: RhwpDocument.hwpxType, for: .saveAsOperation) { error in
            if let error { continuation.resume(throwing: error) } else { continuation.resume() }
        }
    }
    try require(!document.isDocumentEdited && FileManager.default.fileExists(atPath: destination.path), "NSDocument coordinated save")
    let reopened = try controller.makeDocument(withContentsOf: destination, ofType: RhwpDocument.hwpxType) as? RhwpDocument
    try await reopened?.load()
    try require(reopened?.session?.ime?.text == "😀한", "NSDocument reopen")
    if let reopenedSession = reopened?.session {
        let header = try await reopenedSession.query("headerFooter", ["page": 0, "isHeader": true])
        let footer = try await reopenedSession.query("headerFooter", ["page": 0, "isHeader": false])
        let watermark = try await reopenedSession.query("watermark", ["page": 0])
        try require(pageStoryText(header) == "머리말 😀", "AppKit header persisted")
        try require(pageStoryText(footer) == "꼬리말", "AppKit footer persisted")
        try require((watermark["watermark"] as? [String: Any])?["text"] as? String == "검토용", "NSDocument saves inline watermark draft")
    }
    reopened?.close()

    let coordinatedRead = RhwpDocument()
    defer { coordinatedRead.close() }
    let read = CoordinatedFileRead(document: coordinatedRead, data: try Data(contentsOf: destination),
                                   type: RhwpDocument.hwpxType)
    try await Task.detached {
        try read.perform()
    }.value
    try await coordinatedRead.load()
    try require(coordinatedRead.session?.ime?.text == "😀한", "NSDocument background read handoff")
}

private func pageStoryText(_ reply: [String: Any]) -> String? {
    let story = reply["headerFooter"] as? [String: Any]
    let paragraphs = story?["paragraphs"] as? [[String: Any]]
    return paragraphs?.first?["text"] as? String
}

/// Makes a table from the menu bar and its dialog, then takes it back.
@MainActor private func exerciseEditingMenu(_ documents: RhwpDocumentController, window: NSWindow,
                                           session: NativeDocumentSession) async throws {
    RhwpAppKitApplication.installMenus(for: NSApplication.shared, documents: documents)
    func item(_ title: String) throws -> NSMenuItem {
        let items = NSApplication.shared.mainMenu?.items.flatMap { $0.submenu?.items ?? [] } ?? []
        guard let item = items.first(where: { $0.title == title }) else { throw AcceptanceFailure("menu item \(title)") }
        return item
    }
    func views(in view: NSView) -> [NSView] { [view] + view.subviews.flatMap { views(in: $0) } }
    func waitFor(_ condition: () -> Bool, _ reason: String) async throws {
        for _ in 0..<300 {
            if condition() { return }
            try await Task.sleep(nanoseconds: 10_000_000)
        }
        throw AcceptanceFailure(reason)
    }
    guard let controller = window.windowController as? NSMenuItemValidation else {
        throw AcceptanceFailure("menu validation")
    }
    let table = try item("표 만들기…"), merge = try item("셀 합치기")
    try require(controller.validateMenuItem(table) && !controller.validateMenuItem(merge),
                "menu items follow the caret")
    guard let action = table.action else { throw AcceptanceFailure("table action") }
    _ = window.windowController?.perform(action, with: table)
    try await waitFor({ window.attachedSheet != nil }, "the table dialog did not open")
    let controls = window.attachedSheet?.contentView.map { views(in: $0) } ?? []
    guard let rows = controls.compactMap({ $0 as? NSTextField }).first(where: { $0.accessibilityLabel() == "줄 수" }),
          let apply = controls.compactMap({ $0 as? NSButton }).first(where: { $0.title == "확인" }) else {
        throw AcceptanceFailure("table dialog controls")
    }
    rows.stringValue = "줄"
    apply.performClick(nil)
    try require(window.attachedSheet != nil, "a wrong value keeps the dialog open")
    rows.stringValue = "3"
    apply.performClick(nil)
    try await waitFor({ window.attachedSheet == nil }, "the table dialog did not close")
    try require(controller.validateMenuItem(merge), "the caret is in the new table")
    try await session.edit("undo")
    try require(!controller.validateMenuItem(merge) && session.ime?.text == "😀한", "undo removes the table")
}

@MainActor private func exercisePageContent(in canvas: NSView, controller: NSWindowController,
                                           session: NativeDocumentSession) async throws {
    func pageEditor() -> NSTextView? {
        canvas.subviews.compactMap { ($0 as? NSScrollView)?.documentView as? NSTextView }.first
    }
    func waitFor(_ condition: () -> Bool, _ reason: String) async throws {
        for _ in 0..<300 {
            if condition() { return }
            try await Task.sleep(nanoseconds: 10_000_000)
        }
        throw AcceptanceFailure(reason)
    }
    func edit(_ action: String, text: String) async throws {
        _ = controller.perform(NSSelectorFromString(action), with: nil)
        try await waitFor({ pageEditor() != nil }, "inline AppKit page editor did not open")
        guard let editor = pageEditor() else { throw AcceptanceFailure("AppKit inline text view") }
        try require(controller.window?.attachedSheet == nil && controller.window?.firstResponder === editor,
                    "AppKit page content edits inside the canvas")
        editor.insertText(text, replacementRange: NSRange(location: 0, length: editor.string.utf16.count))
    }
    func finish(_ action: String) async throws {
        _ = controller.perform(NSSelectorFromString(action), with: nil)
        try await waitFor({ pageEditor() == nil }, "inline AppKit page editor did not close")
    }

    // A header and footer are typed on the page itself, and Escape returns to the body.
    guard let input = canvas as? NSTextInputClient else { throw AcceptanceFailure("AppKit text input client") }
    for (action, title, text) in [("editPageHeader:", "머리말", "머리말 😀"), ("editPageFooter:", "꼬리말", "꼬리말")] {
        _ = controller.perform(NSSelectorFromString(action), with: nil)
        try await waitFor({ session.story?.title == title }, "\(title) did not open in the document")
        try require(pageEditor() == nil && controller.window?.firstResponder === canvas, "\(title) is edited on the canvas")
        input.insertText(text, replacementRange: NSRange(location: NSNotFound, length: 0))
        await session.drainInput()
        try require(session.ime?.text == text, "\(title) takes typed text")
        input.doCommand(by: #selector(NSResponder.cancelOperation(_:)))
        try await waitFor({ session.story == nil }, "Escape did not leave the \(title)")
    }

    try await edit("editPageWatermark:", text: "취소된 워터마크")
    try await finish("cancelPageContent:")
    let unchanged = try await session.query("watermark", ["page": 0])
    try require((unchanged["watermark"] as? [String: Any])?["text"] as? String == "", "AppKit cancels the watermark draft")
    // Saving takes the text of an editor that is still open.
    try await edit("editPageWatermark:", text: "검토용")
}

// The file coordinator can call this one nonisolated NSDocument method on a
// worker thread. The rest of the document stays on the AppKit main actor.
private struct CoordinatedFileRead: @unchecked Sendable {
    let document: RhwpDocument
    let data: Data
    let type: String

    func perform() throws { try document.read(from: data, ofType: type) }
}
#endif
