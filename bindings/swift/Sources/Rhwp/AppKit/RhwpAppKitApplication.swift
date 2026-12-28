#if canImport(AppKit)
import AppKit

@MainActor public final class RhwpAppKitApplication: NSObject, NSApplicationDelegate {
    private let documents = RhwpDocumentController()
    private static var closures: [UUID: Task<Void, Never>] = [:]

    /// Install the first (shared) NSDocumentController before AppKit finishes
    /// launching so Finder and menu opens share document identity and recents.
    public static func run() {
        let host = RhwpAppKitApplication()
        let app = NSApplication.shared
        app.setActivationPolicy(.regular)
        app.delegate = host
        installMenus(for: app, documents: host.documents)
        withExtendedLifetime(host) { app.run() }
    }

    public func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.activate(ignoringOtherApps: true)
    }

    public func applicationShouldOpenUntitledFile(_ sender: NSApplication) -> Bool { true }
    public func applicationOpenUntitledFile(_ sender: NSApplication) -> Bool {
        do { _ = try documents.openUntitledDocumentAndDisplay(true); return true }
        catch { sender.presentError(error); return false }
    }
    public func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }

    static func close(_ session: NativeDocumentSession) {
        let id = UUID()
        closures[id] = Task { @MainActor in
            defer { closures.removeValue(forKey: id) }
            do { try await session.close() } catch { NSLog("RHWP: %@", error.localizedDescription) }
        }
    }

    public func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        guard !Self.closures.isEmpty else { return .terminateNow }
        let pending = Array(Self.closures.values)
        Task { @MainActor in
            for job in pending { await job.value }
            sender.reply(toApplicationShouldTerminate: true)
        }
        return .terminateLater
    }

    /// The menu bar, which finds the window of the current document by itself.
    public static func installMenus(for app: NSApplication, documents: RhwpDocumentController) {
        let bar = NSMenu()
        func menu(_ name: String) -> NSMenu {
            let holder = NSMenuItem(), menu = NSMenu(title: name)
            holder.submenu = menu; bar.addItem(holder); return menu
        }
        let application = menu("RHWP")
        application.addItem(withTitle: "RHWP 정보", action: #selector(NSApplication.orderFrontStandardAboutPanel(_:)), keyEquivalent: "")
        application.addItem(.separator())
        application.addItem(withTitle: "RHWP 가리기", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h")
        application.addItem(withTitle: "RHWP 종료", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        let file = menu("파일")
        file.addItem(withTitle: "새 문서", action: #selector(NSDocumentController.newDocument(_:)), keyEquivalent: "n").target = documents
        file.addItem(withTitle: "열기…", action: #selector(NSDocumentController.openDocument(_:)), keyEquivalent: "o").target = documents
        file.addItem(withTitle: "PDF 편집용으로 열기…", action: #selector(RhwpDocumentController.openEditablePDF(_:)), keyEquivalent: "").target = documents
        file.addItem(.separator())
        file.addItem(withTitle: "저장", action: #selector(NSDocument.save(_:)), keyEquivalent: "s")
        file.addItem(withTitle: "다른 이름으로 저장…", action: #selector(NSDocument.saveAs(_:)), keyEquivalent: "S")
        file.addItem(withTitle: "문서 전체 PDF…", action: #selector(RhwpDocument.exportPDFCopy(_:)), keyEquivalent: "")
        file.addItem(withTitle: "HTML로 내보내기…", action: #selector(RhwpDocument.exportHTMLCopy(_:)), keyEquivalent: "")
        file.addItem(withTitle: "Word로 내보내기…", action: #selector(RhwpDocument.exportWordCopy(_:)), keyEquivalent: "")
        file.addItem(withTitle: "닫기", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
        let edit = menu("편집")
        typealias Editor = RhwpDocumentWindowController
        edit.addItem(withTitle: "실행 취소", action: #selector(Editor.undoEdit(_:)), keyEquivalent: "z")
        edit.addItem(withTitle: "다시 실행", action: #selector(Editor.redoEdit(_:)), keyEquivalent: "Z")
        edit.addItem(.separator())
        edit.addItem(withTitle: "잘라내기", action: #selector(Editor.cutText(_:)), keyEquivalent: "x")
        edit.addItem(withTitle: "복사", action: #selector(Editor.copyText(_:)), keyEquivalent: "c")
        edit.addItem(withTitle: "붙여넣기", action: #selector(Editor.pasteText(_:)), keyEquivalent: "v")
        let plain = edit.addItem(withTitle: "서식 없이 붙여넣기", action: #selector(Editor.pastePlainText(_:)), keyEquivalent: "V")
        plain.keyEquivalentModifierMask = [.command, .option]
        edit.addItem(withTitle: "모두 선택", action: #selector(Editor.selectAllText(_:)), keyEquivalent: "a")
        edit.addEditingActions("edit")
        menu("입력").addEditingActions("insert")
        let format = menu("서식")
        format.addItem(withTitle: "굵게", action: #selector(Editor.boldEdit(_:)), keyEquivalent: "b")
        format.addItem(withTitle: "기울임", action: #selector(Editor.italicEdit(_:)), keyEquivalent: "i")
        format.addItem(withTitle: "밑줄", action: #selector(Editor.underlineEdit(_:)), keyEquivalent: "u")
        format.addEditingActions("format")
        let page = menu("쪽")
        page.addItem(withTitle: "머리말 편집", action: #selector(Editor.editPageHeader(_:)), keyEquivalent: "")
        page.addItem(withTitle: "꼬리말 편집", action: #selector(Editor.editPageFooter(_:)), keyEquivalent: "")
        page.addItem(withTitle: "워터마크 편집", action: #selector(Editor.editPageWatermark(_:)), keyEquivalent: "")
        page.addEditingActions("page", except: ["header", "footer", "watermark"])
        let table = menu("표")
        table.addEditingActions("table")
        table.addItem(.separator())
        table.addItem(withTitle: "표 전체 복사", action: #selector(Editor.copyTable(_:)), keyEquivalent: "")
        let view = menu("보기")
        view.addItem(withTitle: "확대", action: #selector(Editor.zoomIn(_:)), keyEquivalent: "=")
        view.addItem(withTitle: "축소", action: #selector(Editor.zoomOut(_:)), keyEquivalent: "-")
        view.addItem(withTitle: "실제 크기", action: #selector(Editor.resetZoom(_:)), keyEquivalent: "0")
        let windows = menu("윈도우")
        windows.addItem(withTitle: "최소화", action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m")
        app.windowsMenu = windows
        app.mainMenu = bar
    }
}
#endif
