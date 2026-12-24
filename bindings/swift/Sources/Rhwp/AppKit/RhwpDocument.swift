#if canImport(AppKit)
import AppKit
import UniformTypeIdentifiers
import Foundation

/// NSDocument owns URL coordination, save panels and the unsaved-change prompt.
/// Only completed atomic filesystem writes acknowledge a native save token.
@MainActor
@objc(RhwpDocument)
public final class RhwpDocument: NSDocument {
    public static let hwpxType = "org.rhwp.hwpx"
    public static let hwpType = "org.rhwp.hwp"
    public static let pdfType = "com.adobe.pdf"
    fileprivate var requestedLayout: NativePDFLayout?
    private var pdfSource: URL?
    public private(set) var session: NativeDocumentSession?
    private nonisolated let pendingRead = DocumentDataBuffer()
    private var loading: Task<Void, Error>?
    private nonisolated let saveBuffer = DocumentDataBuffer()
    private var lastDirty = false
    private var closed = false

    public override init() {
        super.init()
        hasUndoManager = false // Native history owns text, objects and composition together.
    }
    public override class var autosavesInPlace: Bool { false }
    public override class var readableTypes: [String] { [hwpxType, hwpType, pdfType] }
    public override class var writableTypes: [String] { [hwpxType, hwpType] }
    public override var isDocumentEdited: Bool {
        session?.isDirty == true || windowControllers.contains {
            ($0 as? RhwpDocumentWindowController)?.hasPageContentDraft == true
        }
    }

    public nonisolated override func read(from data: Data, ofType typeName: String) throws {
        guard !data.isEmpty, data.count <= 128 * 1024 * 1024 else {
            throw RhwpNativeHostError.failed(code: "limitExceeded", message: "열 수 있는 파일 크기를 초과했습니다.")
        }
        pendingRead.store(data)
    }

    public override func makeWindowControllers() {
        let controller = RhwpDocumentWindowController(document: self)
        addWindowController(controller)
        Task { @MainActor [weak self] in
            guard let self else { return }
            do { try await load() }
            catch {
                guard !closed else { return }
                presentError(error)
                close()
            }
        }
    }

    public func load() async throws {
        guard !closed else { throw CancellationError() }
        if let loading { return try await loading.value }
        let task = Task { @MainActor [self] in
            try Task.checkCancellation()
            let session = try NativeDocumentSession()
            self.session = session
            session.didChange = { [weak self] in self?.documentChanged() }
            let data = pendingRead.take()
            let layout = try NativePDFLayout.detect(data, requested: requestedLayout ?? (fileType == Self.pdfType ? .fidelity : nil))
            if let layout {
                // Detach the import even for a PDF disguised as HWP/HWPX. Save and
                // the close prompt must both enter the untitled-document path.
                pdfSource = fileURL
                fileURL = nil
                fileType = Self.hwpxType
                let mode = layout == .editable ? "PDF 편집용" : "PDF 원래 배치"
                for controller in windowControllers {
                    controller.window?.subtitle = "\(pdfSource?.lastPathComponent ?? "PDF") [\(mode)]"
                }
            }
            try await session.openForDisplay(data, pdfLayout: layout)
            if !closed { documentChanged() }
        }
        loading = task
        try await task.value
    }

    private func documentChanged() {
        refreshEditedStatus()
        for controller in windowControllers {
            (controller as? RhwpDocumentWindowController)?.documentChanged()
        }
    }

    func refreshEditedStatus() {
        let dirty = isDocumentEdited
        if dirty != lastDirty {
            lastDirty = dirty
            updateChangeCount(dirty ? .changeDone : .changeCleared)
        }
    }

    public override func data(ofType typeName: String) throws -> Data {
        guard let data = saveBuffer.read() else {
            throw RhwpNativeHostError.failed(code: "invalidState", message: "저장할 문서 스냅샷이 준비되지 않았습니다.")
        }
        return data
    }

    public override func save(to url: URL, ofType typeName: String, for operation: NSDocument.SaveOperationType,
                              completionHandler: @escaping (Error?) -> Void) {
        Task { @MainActor [self] in
            do {
                guard session?.state?.pageCountComplete != false else {
                    throw RhwpNativeHostError.failed(code: "layoutPending", message: "문서의 쪽 구성을 완료한 뒤 저장해 주세요.")
                }
                try await load()
                guard let session else { throw RhwpNativeHostError.invalidResponse }
                guard Self.writableTypes.contains(typeName) else {
                    throw RhwpNativeHostError.failed(code: "unsupported", message: "HWP 또는 HWPX로 저장해 주세요.")
                }
                try validateDestination(url)
                try await commitPageContent()
                try await session.save(format: typeName == Self.hwpType ? "hwp" : "hwpx", confirmLoss: { [weak self] count in
                    guard let window = self?.windowForSheet else { return false }
                    let alert = NSAlert()
                    alert.messageText = "이 형식으로 저장할 때 일부 내용이 달라집니다."
                    alert.informativeText = "현재 문서의 항목 \(count)개를 모두 보존할 수 없습니다."
                    alert.addButton(withTitle: "취소")
                    alert.addButton(withTitle: "계속 저장")
                    return await alert.beginSheetModal(for: window) == .alertSecondButtonReturn
                }) { [self] data in
                    try await writePrepared(data, to: url, type: typeName, operation: operation)
                }
                completionHandler(nil)
            } catch { completionHandler(error) }
        }
    }

    private func commitPageContent() async throws {
        for controller in windowControllers {
            try await (controller as? RhwpDocumentWindowController)?.commitPageContent()
        }
    }

    private func validateDestination(_ url: URL) throws {
        guard let pdfSource else { return }
        let destination = url.standardizedFileURL.resolvingSymlinksInPath()
        let current = fileURL?.standardizedFileURL.resolvingSymlinksInPath()
        guard destination != pdfSource.standardizedFileURL.resolvingSymlinksInPath(),
              destination == current || !FileManager.default.fileExists(atPath: url.path) else {
            throw RhwpNativeHostError.failed(code: "invalidArgument", message: "원본을 보호하려면 새 파일 이름을 선택해 주세요.")
        }
    }

    @objc func exportPDFCopy(_ sender: Any?) {
        exportCopy(.pdf, message: "현재 문서 전체를 새 PDF 파일로 내보냅니다.") { try await $0.exportDocumentPDF() }
    }

    @objc func exportHTMLCopy(_ sender: Any?) {
        exportCopy(.html, message: "고급 개체와 쪽 배치는 HTML에서 다르게 보일 수 있습니다.") { try await $0.exportMarkup("html") }
    }

    @objc func exportWordCopy(_ sender: Any?) {
        guard let type = UTType(filenameExtension: "docx") else { return }
        exportCopy(type, message: "고급 개체와 쪽 배치는 Word에서 다르게 보일 수 있습니다.") { try await $0.exportMarkup("docx") }
    }

    public override func validateUserInterfaceItem(_ item: any NSValidatedUserInterfaceItem) -> Bool {
        switch item.action {
        case #selector(exportPDFCopy(_:)): return session?.state?.pageCountComplete == true
        case #selector(exportHTMLCopy(_:)):
            return session?.state?.pageCountComplete == true && (session?.markupLimit ?? 0) > 0
        case #selector(exportWordCopy(_:)):
            return session?.state?.pageCountComplete == true && (session?.markupLimit ?? 0) > 0
                && session?.features.contains("documentDocxExport") == true
        default: return super.validateUserInterfaceItem(item)
        }
    }

    private func exportCopy(_ type: UTType, message: String,
                            _ export: @escaping @MainActor (NativeDocumentSession) async throws -> Data) {
        guard let window = windowForSheet, let session, session.state?.pageCountComplete == true else { return }
        let panel = NSSavePanel()
        panel.allowedContentTypes = [type]
        let name = (fileURL ?? pdfSource)?.deletingPathExtension().lastPathComponent ?? "문서"
        panel.nameFieldStringValue = name + (pdfSource == nil ? "" : " 수정본") + "." + (type.preferredFilenameExtension ?? "")
        panel.message = message
        Task { @MainActor [self] in
            guard await panel.beginSheetModal(for: window) == .OK, !closed, let url = panel.url else { return }
            do {
                try validateDestination(url)
                try await commitPageContent()
                let data = try await export(session)
                guard !closed else { return }
                try await Task.detached { try data.write(to: url, options: .withoutOverwriting) }.value
            } catch {
                if !closed { presentError(error) }
            }
        }
    }

    private func writePrepared(_ data: Data, to url: URL, type: String,
                               operation: NSDocument.SaveOperationType) async throws {
        try validateDestination(url)
        saveBuffer.store(data)
        defer { saveBuffer.store(nil) }
        try await withCheckedThrowingContinuation { (finished: CheckedContinuation<Void, Error>) in
            // Preserve NSDocument's file coordination and safe-write lifecycle.
            super.save(to: url, ofType: type, for: operation) { error in
                if let error { finished.resume(throwing: error) }
                else { finished.resume() }
            }
        }
    }

    public override func canClose(withDelegate delegate: Any, shouldClose selector: Selector?,
                                  contextInfo: UnsafeMutableRawPointer?) {
        Task { @MainActor in
            await self.session?.drainInput()
            super.canClose(withDelegate: delegate, shouldClose: selector, contextInfo: contextInfo)
        }
    }

    public override func close() {
        guard !closed else { return }
        closed = true
        loading?.cancel()
        pendingRead.store(nil)
        for controller in windowControllers {
            (controller as? RhwpDocumentWindowController)?.invalidate()
        }
        if let session {
            RhwpAppKitApplication.close(session)
            self.session = nil
        }
        super.close()
    }
}

/// NSDocument can read or write on a file coordination thread. Only immutable
/// document bytes cross into the main-actor session through these buffers.
private final class DocumentDataBuffer: @unchecked Sendable {
    private let lock = NSLock()
    private var value: Data?
    func store(_ data: Data?) { lock.lock(); defer { lock.unlock() }; value = data }
    func read() -> Data? { lock.lock(); defer { lock.unlock() }; return value }
    func take() -> Data? {
        lock.lock()
        defer { lock.unlock() }
        let data = value
        value = nil
        return data
    }
}

@MainActor
@objc(RhwpDocumentController)
public final class RhwpDocumentController: NSDocumentController {
    @objc func openEditablePDF(_ sender: Any?) {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.pdf]
        panel.message = "인식한 본문을 문단으로 가져옵니다. 글꼴과 쪽 배치가 달라질 수 있습니다."
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            guard let document = try makeDocument(withContentsOf: url, ofType: RhwpDocument.pdfType) as? RhwpDocument
            else { throw RhwpNativeHostError.invalidResponse }
            document.requestedLayout = .editable
            addDocument(document)
            document.makeWindowControllers()
            document.showWindows()
        } catch { NSApp.presentError(error) }
    }

    public override var defaultType: String? { RhwpDocument.hwpxType }
    public override func documentClass(forType typeName: String) -> AnyClass? {
        RhwpDocument.readableTypes.contains(typeName) ? RhwpDocument.self : super.documentClass(forType: typeName)
    }
    public override func typeForContents(of url: URL) throws -> String {
        switch url.pathExtension.lowercased() {
        case "hwp": return RhwpDocument.hwpType
        case "hwpx": return RhwpDocument.hwpxType
        case "pdf": return RhwpDocument.pdfType
        default: throw RhwpNativeHostError.failed(code: "unsupported", message: "HWP, HWPX 또는 PDF 파일을 선택해 주세요.")
        }
    }
}
#endif
