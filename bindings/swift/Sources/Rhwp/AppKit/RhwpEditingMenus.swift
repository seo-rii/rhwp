#if canImport(AppKit)
import AppKit

/// What a menu item of the shared editing menu runs.
final class EditingMenuEntry: NSObject {
    let request: EditingRequest
    init(_ request: EditingRequest) { self.request = request }
}

extension NSMenu {
    /// Adds the entries of one shared menu, keeping their groups.
    @MainActor func addEditingActions(_ id: String, except own: Set<String> = [],
                                      where offered: (EditingAction) -> Bool = { _ in true },
                                      request: (String) -> EditingRequest = { EditingRequest(name: $0) }) {
        guard let menu = EditingCatalog.shared.menus.first(where: { $0.id == id }) else { return }
        var separate = numberOfItems > 0
        for name in menu.actions {
            guard let name else { separate = numberOfItems > 0; continue }
            guard !own.contains(name), let action = EditingCatalog.shared.actions[name], offered(action) else { continue }
            if separate { addItem(.separator()); separate = false }
            let item = NSMenuItem(title: action.label, action: #selector(RhwpDocumentWindowController.startEditingAction(_:)),
                                  keyEquivalent: "")
            item.representedObject = EditingMenuEntry(request(name))
            if let (key, modifiers) = action.keys.lazy.compactMap(Self.macShortcut).first {
                item.keyEquivalent = key
                item.keyEquivalentModifierMask = modifiers
            }
            addItem(item)
        }
    }

    /// ⌥ alone types characters on a Mac, so an Alt shortcut becomes ⌥⌘.
    /// The canvas handles Tab, Return and Space itself.
    static func macShortcut(_ keys: String) -> (String, NSEvent.ModifierFlags)? {
        let parts = keys.split(separator: "+").map(String.init)
        guard let key = parts.last else { return nil }
        var modifiers: NSEvent.ModifierFlags = []
        if parts.contains("Mod") || parts.contains("Alt") { modifiers.insert(.command) }
        if parts.contains("Alt") { modifiers.insert(.option) }
        if parts.contains("Shift") { modifiers.insert(.shift) }
        switch key {
        case "Tab", "Space": return nil
        case "Enter": return modifiers.contains(.command) ? ("\r", modifiers) : nil
        case "F7": return UnicodeScalar(UInt32(NSF7FunctionKey)).map { (String($0), modifiers) }
        default: return (key.lowercased(), modifiers)
        }
    }
}

extension RhwpDocumentWindowController {
    @objc func startEditingAction(_ sender: NSMenuItem) {
        if let entry = sender.representedObject as? EditingMenuEntry { start(entry.request) }
    }

    func canStart(_ item: NSMenuItem) -> Bool {
        guard let request = (item.representedObject as? EditingMenuEntry)?.request, let session = file?.session,
              let action = EditingCatalog.shared.actions[request.name],
              !isSelectingPageContent, window?.attachedSheet == nil else { return false }
        guard let object = request.object else { return session.offers(action) }
        return session.offers(action, on: object, with: request.objects)
    }

    func start(_ request: EditingRequest) {
        guard let session = file?.session, let action = EditingCatalog.shared.actions[request.name],
              !isSelectingPageContent, window?.attachedSheet == nil else { return }
        if canvas.hasMarkedText() { canvas.unmarkText() }
        let page = visiblePage
        Task { @MainActor [weak self] in
            do {
                var start = try await session.start(request, page: page)
                guard let self, let window else { return }
                if case let .form(form) = start, let rows = form.rows, let pick = action.pick {
                    guard let row = await choose(rows.map { EditingAction.rowLabel($0, pick.label) }, title: action.title, on: window)
                    else { return }
                    var chosen = request
                    chosen.row = rows[row]
                    start = try await session.start(chosen, page: page)
                }
                guard case let .form(form) = start else { finishEditing(action); return }
                guard window.attachedSheet == nil else { return }
                let dialog = RhwpEditingDialog(form, action: action, session: session) { [weak self] applied in
                    self?.editingDialog = nil
                    if applied { self?.finishEditing(action) }
                }
                editingDialog = dialog
                dialog.present(on: window)
            } catch { self?.report(error) }
        }
    }

    private func choose(_ labels: [String], title: String, on window: NSWindow) async -> Int? {
        guard window.attachedSheet == nil else { return nil }
        let list = NSPopUpButton(frame: NSRect(x: 0, y: 0, width: 300, height: 26))
        for label in labels { list.menu?.addItem(NSMenuItem(title: label, action: nil, keyEquivalent: "")) }
        list.setAccessibilityLabel(title)
        let alert = NSAlert()
        alert.messageText = title
        alert.accessoryView = list
        alert.addButton(withTitle: "고르기")
        alert.addButton(withTitle: "취소")
        alert.window.initialFirstResponder = list
        guard await alert.beginSheetModal(for: window) == .alertFirstButtonReturn else { return nil }
        return labels.indices.contains(list.indexOfSelectedItem) ? list.indexOfSelectedItem : nil
    }

    private func finishEditing(_ action: EditingAction) {
        window?.makeFirstResponder(canvas)
        canvas.revealCaret()
        if let done = action.done { show(done) }
    }

    /// The menu of an object that was right-clicked, or of the text around it.
    func contextMenu(for object: EditingObject?) -> NSMenu {
        let menu = NSMenu()
        guard let session = file?.session else { return menu }
        guard let object else {
            menu.addItem(withTitle: "잘라내기", action: #selector(cutText(_:)), keyEquivalent: "")
            menu.addItem(withTitle: "복사", action: #selector(copyText(_:)), keyEquivalent: "")
            menu.addItem(withTitle: "붙여넣기", action: #selector(pasteText(_:)), keyEquivalent: "")
            if session.isInCell { menu.addEditingActions("table", where: session.offers) }
            return menu
        }
        let state = session.state
        groupedObjects.removeAll { !$0.isCurrent(state) }
        let chosen = groupedObjects.contains { $0.address == object.address }
        let objects = chosen ? groupedObjects : groupedObjects + [object]
        menu.addEditingActions("object", where: { session.offers($0, on: object, with: objects) }) {
            EditingRequest(name: $0, object: object, objects: objects)
        }
        menu.addItem(.separator())
        if object.isPicture && session.clipboardFragmentLimit > 0 {
            let copy = menu.addItem(withTitle: "그림 복사", action: #selector(copyPicture(_:)), keyEquivalent: "")
            copy.representedObject = EditingMenuEntry(EditingRequest(name: "", object: object))
        }
        let group = menu.addItem(withTitle: chosen ? "묶을 개체에서 빼기" : "묶을 개체로 고르기",
                                 action: #selector(chooseForGroup(_:)), keyEquivalent: "")
        group.representedObject = EditingMenuEntry(EditingRequest(name: "", object: object))
        return menu
    }

    @objc private func chooseForGroup(_ sender: NSMenuItem) {
        guard let object = (sender.representedObject as? EditingMenuEntry)?.request.object else { return }
        if let index = groupedObjects.firstIndex(where: { $0.address == object.address }) { groupedObjects.remove(at: index) }
        else { groupedObjects.append(object) }
        show("묶을 개체를 \(groupedObjects.count)개 골랐습니다. 다른 개체를 오른쪽 클릭해 묶을 수 있습니다.")
    }

    @objc private func copyPicture(_ sender: NSMenuItem) {
        guard let object = (sender.representedObject as? EditingMenuEntry)?.request.object else { return }
        copyObject(["kind": "picture", "address": object.address.request])
    }

    @objc func copyTable(_ sender: Any?) {
        guard let position = file?.session?.state?.selection?["focus"] else { return }
        copyObject(["kind": "table", "position": position])
    }

    private func copyObject(_ source: [String: Any]) {
        guard let session = file?.session else { return }
        Task { @MainActor [weak self] in
            do {
                let item = NSPasteboardItem()
                item.setData(try await session.copyObject(source), forType: Self.fragmentType)
                NSPasteboard.general.clearContents()
                guard NSPasteboard.general.writeObjects([item]) else {
                    throw RhwpNativeHostError.failed(code: "clipboard", message: "클립보드에 복사하지 못했습니다.")
                }
            } catch { self?.report(error) }
        }
    }
}
#endif
