#if canImport(AppKit)
import AppKit

/// Cocoa can ask about marked text again before the first native preedit returns.
/// Keep those synchronous questions consistent with the exact queued callbacks.
struct InputProjection {
    var text: String
    var selection: NSRange
    var marked: NSRange?
    init(_ ime: NativeImeSnapshot) { text = ime.text; selection = ime.selection; marked = ime.preedit }
}

// AppKit delivers text-system callbacks on the UI thread. Newer compilers
// enforce that actor contract when importing the legacy Objective-C protocol.
#if compiler(>=6.0)
extension RhwpDocumentCanvas: @preconcurrency NSTextInputClient {}
#else
extension RhwpDocumentCanvas: NSTextInputClient {}
#endif

extension RhwpDocumentCanvas {
    private var input: InputProjection? { projectedInput ?? session?.ime.map(InputProjection.init) }
    private var unavailableRange: NSRange { NSRange(location: NSNotFound, length: 0) }
    func hasMarkedText() -> Bool { input?.marked != nil }
    func markedRange() -> NSRange { input?.marked ?? unavailableRange }
    func selectedRange() -> NSRange { input?.selection ?? unavailableRange }
    func validAttributesForMarkedText() -> [NSAttributedString.Key] { [.underlineStyle] }

    func attributedSubstring(forProposedRange range: NSRange, actualRange: NSRangePointer?) -> NSAttributedString? {
        guard let input, (try? NativeImeSnapshot.validate(range, in: input.text)) != nil else {
            actualRange?.pointee = unavailableRange; return nil
        }
        actualRange?.pointee = range
        let result = NSMutableAttributedString(string: (input.text as NSString).substring(with: range))
        if let marked = input.marked {
            let clipped = NSIntersectionRange(range, marked)
            if clipped.length > 0 {
                result.addAttribute(.underlineStyle, value: NSUnderlineStyle.single.rawValue,
                    range: NSRange(location: clipped.location - range.location, length: clipped.length))
            }
        }
        return result
    }

    func insertText(_ value: Any, replacementRange: NSRange) {
        replace(value, marked: false, selected: nil, replacement: replacementRange)
    }

    func setMarkedText(_ value: Any, selectedRange: NSRange, replacementRange: NSRange) {
        replace(value, marked: true, selected: selectedRange, replacement: replacementRange)
    }

    private func replace(_ value: Any, marked: Bool, selected: NSRange?, replacement: NSRange) {
        guard let text = (value as? NSAttributedString)?.string ?? value as? String, let session else { return }
        var explicit = replacement.location != NSNotFound ? replacement : nil
        guard var projection = input else {
            if !marked, explicit == nil { observe(session.submitEdit("pasteText", ["text": text]), reveal: true) }
            return
        }
        if marked, let previous = projection.marked, let relative = explicit {
            guard relative.location >= 0, relative.location <= previous.length,
                  relative.length >= 0, relative.length <= previous.length - relative.location else { return }
            explicit = NSRange(location: previous.location + relative.location, length: relative.length)
        } else if marked, projection.marked == nil { explicit = nil }
        let range = explicit ?? projection.marked ?? projection.selection
        let selection = selected ?? NSRange(location: text.utf16.count, length: 0)
        do {
            try NativeImeSnapshot.validate(range, in: projection.text)
            try NativeImeSnapshot.validate(selection, in: text)
        } catch { editor?.report(error); return }
        projection.text = (projection.text as NSString).replacingCharacters(in: range, with: text)
        projection.selection = NSRange(location: range.location + selection.location, length: selection.length)
        if marked, let previous = projection.marked {
            projection.marked = NSRange(location: previous.location, length: previous.length - range.length + text.utf16.count)
        } else { projection.marked = marked ? NSRange(location: range.location, length: text.utf16.count) : nil }
        projectedInput = projection
        let work = session.submitText(text, marked: marked, replacement: explicit, selected: selection)
        finishInput(work)
    }

    private func finishInput(_ work: Task<Void, Error>) {
        pendingInput += 1
        Task { @MainActor [weak self] in
            guard let self else { return }
            do { try await work.value } catch { editor?.report(error) }
            pendingInput -= 1
            if pendingInput == 0 {
                projectedInput = nil
                inputContext?.invalidateCharacterCoordinates()
                if let rect = nativeCaret, !visibleRect.contains(rect) { scrollToVisible(rect.insetBy(dx: -4, dy: -6)) }
            }
        }
    }

    func unmarkText() {
        guard hasMarkedText(), let session else { return }
        if var projection = input { projection.marked = nil; projectedInput = projection }
        finishInput(session.submitCompositionEnd())
    }

    func firstRect(forCharacterRange range: NSRange, actualRange: NSRangePointer?) -> NSRect {
        guard let window, let caret = nativeCaret, let current = input else {
            actualRange?.pointee = unavailableRange; return .zero
        }
        if pendingInput == 0, range.location != current.selection.location, let ime = session?.ime,
           let position = ime.position(atUTF16: range.location),
           let reply = session?.inputGeometry("caretRect", ["position": position])?["caret"] as? [String: Any],
           let page = reply["page"] as? Int, let x = reply["x"] as? Double, let y = reply["y"] as? Double,
           let height = reply["height"] as? Double,
           let rect = convertFromPage(CGRect(x: x, y: y, width: 1, height: height), page) {
            actualRange?.pointee = NSRange(location: range.location, length: 0)
            return window.convertToScreen(convert(rect, to: nil))
        }
        // The native selection geometry belongs to the live insertion point;
        // declare that exact range so the IME can position its candidate panel.
        actualRange?.pointee = NSRange(location: current.selection.location, length: 0)
        return window.convertToScreen(convert(caret, to: nil))
    }

    func characterIndex(for point: NSPoint) -> Int {
        guard let window, let caret = nativeCaret, let current = input else { return NSNotFound }
        let local = convert(window.convertPoint(fromScreen: point), from: nil)
        if caret.insetBy(dx: -2, dy: 0).contains(local) { return current.selection.location }
        guard pendingInput == 0, let (page, at) = pagePoint(at: local),
              let hit = session?.inputGeometry("hitTest", ["page": page, "x": at.x, "y": at.y])?["hit"] as? [String: Any],
              let position = hit["position"] as? [String: Any] else { return NSNotFound }
        return session?.ime?.offset(of: position) ?? NSNotFound
    }

    func handleEditorCommand(_ name: String) -> Bool {
        guard let session else { return false }
        if name == "cancelOperation:" {
            guard hasMarkedText() else {
                guard session.story != nil else { return false }
                editor?.start(EditingRequest(name: "leaveStory"))
                return true
            }
            if var projection = input { projection.marked = nil; projectedInput = projection }
            finishInput(session.submitCompositionEnd(cancel: true))
            return true
        }
        if hasMarkedText() { unmarkText() }
        let extend = name.contains("AndModifySelection")
        func supports(_ feature: String) -> Bool { session.features.contains(feature) }
        var arguments: [String: Any] = [:]
        let command: String
        switch name.replacingOccurrences(of: "AndModifySelection", with: "") {
        case "moveLeft:", "moveBackward:": command = "moveLeft"
        case "moveRight:", "moveForward:": command = "moveRight"
        case "moveUp:": command = "moveUp"
        case "moveDown:": command = "moveDown"
        case "moveToBeginningOfLine:", "moveToBeginningOfParagraph:": command = "home"
        case "moveToEndOfLine:", "moveToEndOfParagraph:": command = "end"
        case "deleteBackward:": command = "deleteBackward"
        case "deleteForward:": command = "deleteForward"
        case "moveWordLeft:" where supports("wordEditing"), "moveWordBackward:" where supports("wordEditing"):
            command = "moveWordLeft"
        case "moveWordRight:" where supports("wordEditing"), "moveWordForward:" where supports("wordEditing"):
            command = "moveWordRight"
        case "deleteWordBackward:" where supports("wordEditing"): command = "deleteWordBackward"
        case "deleteWordForward:" where supports("wordEditing"): command = "deleteWordForward"
        case "moveToBeginningOfDocument:" where supports("documentEdgeMovement"): command = "moveDocumentStart"
        case "moveToEndOfDocument:" where supports("documentEdgeMovement"): command = "moveDocumentEnd"
        case "insertLineBreak:" where supports("insertTextControls"):
            command = "insertTextControl"
            arguments["control"] = "lineBreak"
        case "insertNewline:", "insertLineBreak:": command = "splitParagraph"
        case "insertTab:", "insertBacktab:":
            let back = name == "insertBacktab:"
            if session.isInCell {
                // The last cell gets a new row below it.
                command = !back && supports("tabKeyCommands") ? "advanceTableCell" : "navigateTableCell"
                if command == "navigateTableCell" { arguments["direction"] = back ? "previous" : "next" }
            } else if back, supports("tabKeyCommands") {
                command = "setHangingIndent"
            } else if !back, supports("insertTextControls") {
                command = "insertTextControl"
                arguments["control"] = "tab"
            } else {
                if back { window?.selectPreviousKeyView(self) } else { window?.selectNextKeyView(self) }
                return true
            }
        default: return false
        }
        arguments["command"] = command
        if extend { arguments["extendSelection"] = true }
        observe(session.submitEdit("executeCommand", ["command": arguments]), reveal: true)
        return true
    }
}
#endif
