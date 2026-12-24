#!/usr/bin/env python3
"""Type tabs, words and overwrites, and paste HTML objects through the native ABI."""

import argparse
from pathlib import Path

from native_equation_contract import NativeWorker, caret, point
from native_host import NativeCallError
from native_story_editing_contract import Editor

PIXEL = ("data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk"
         "+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==")


class TypingEditor(Editor):
    def start(self, text):
        self.new()
        self.begin(caret(0))
        return self.type(text)

    def text(self, length, paragraph=0):
        selection = {"anchor": point(paragraph), "focus": point(paragraph, length)}
        kept = self.focus()
        self.accepted(op="setSelection", target=self.target, selection=selection)
        payload = self.accepted(op="copyFragment", target=self.target,
                                source={"kind": "text", "selection": selection})
        self.worker.copy_buffer(payload)
        self.select(kept)
        return payload["payload"]["plainText"]

    def paste_html(self, html, target=None):
        request = self.worker.host.host_request(op="workerPasteHtml", worker=self.worker.worker,
                                                target=target or self.target, data=html)
        return self.worker.wait(request["requestId"])


def keyboard(editor):
    editor.start("하나 둘 셋")
    stops = [editor.command(command="moveWordLeft")["selection"]["focus"]["scalarOffset"] for _ in range(4)]
    assert stops == [5, 3, 0, 0], stops
    moved = editor.command(command="moveWordRight", extendSelection=True)["selection"]
    assert (moved["anchor"]["scalarOffset"], moved["focus"]["scalarOffset"]) == (0, 3), moved
    edges = [editor.command(command=command)["selection"]["focus"]["scalarOffset"]
             for command in ("moveDocumentEnd", "moveDocumentStart")]
    assert edges == [6, 0], edges
    editor.command(command="moveWordRight", extendSelection=True)
    editor.command(command="deleteWordForward")
    assert editor.text(3) == "둘 셋"
    tab = editor.command(command="insertTextControl", control="tab")
    line = editor.command(command="insertTextControl", control="lineBreak")
    assert (tab["selection"]["focus"]["scalarOffset"], line["selection"]["focus"]["scalarOffset"]) == (1, 2)
    assert line["selection"]["focus"]["paragraph"] == 0
    for control in ("nonBreakingSpace", "fixedWidthSpace"):
        editor.command(command="insertTextControl", control=control)
    assert editor.text(7) == "\t\n\u00a0\u2007둘 셋"
    try:
        editor.command(command="insertTextControl", control="bell")
    except NativeCallError as error:
        assert error.code == "invalidArgument", error.response
    else:
        raise AssertionError("an unknown text control was accepted")


def overwrite(editor):
    editor.start("abcdef")
    editor.select(point(0, 1))
    result = editor.command(command="overwriteText", text="한글")
    assert result["selection"]["focus"]["scalarOffset"] == 3 and editor.text(6) == "a한글def"
    begun = editor.outcome(editor.accepted(op="beginOverwriteComposition", target=editor.target))
    for text in ("ㄱ", "가"):
        editor.outcome(editor.accepted(op="updateComposition", target=editor.target,
                                       compositionId=begun["compositionId"], text=text))
    editor.outcome(editor.accepted(op="commitComposition", target=editor.target,
                                   compositionId=begun["compositionId"]))
    assert editor.text(6) == "a한글가ef"
    # 빈 글로 끝난 조합은 덮어쓴 글자를 되돌린다.
    begun = editor.outcome(editor.accepted(op="beginOverwriteComposition", target=editor.target))
    editor.outcome(editor.accepted(op="updateComposition", target=editor.target,
                                   compositionId=begun["compositionId"], text="나"))
    editor.outcome(editor.accepted(op="cancelComposition", target=editor.target,
                                   compositionId=begun["compositionId"]))
    assert editor.text(6) == "a한글가ef"


def tab_key(editor):
    editor.start("가나다")
    editor.select(point(0, 2))
    assert editor.command(command="setHangingIndent")["documentChanged"]
    editor.new()
    editor.begin(caret(0))
    pasted = editor.paste_html(b"<table><tr><td>1</td><td>2</td></tr></table>")
    assert pasted["ok"], pasted
    editor.outcome(pasted)
    cells = [path for path in table_cells(editor)]
    editor.select(cells[0])
    steps = [editor.command(command="advanceTableCell") for _ in range(2)]
    assert [step["documentChanged"] for step in steps] == [False, True], steps
    assert steps[1]["selection"]["focus"]["cellPath"][0]["cell"] == 2, steps[1]


def table_cells(editor):
    for paragraph in range(2):
        for control in range(4):
            position = point(paragraph)
            position["cellPath"] = [{"control": control, "cell": 0, "paragraph": 0}]
            if editor.send(op="setSelection", target=editor.target,
                           selection={"anchor": position, "focus": position})["ok"]:
                yield position


def html_objects(editor):
    capabilities = editor.worker.host.call("capabilities")
    limit = capabilities["maxHtmlObjectBytes"]
    editor.start("앞")
    pasted = editor.paste_html(f'<table><tr><td>칸<img src="{PIXEL}"></td></tr></table><p>뒤</p>'.encode())
    assert pasted["ok"] and pasted["outcome"]["documentChanged"], pasted
    before = dict(editor.target)
    editor.outcome(pasted)
    stale = editor.paste_html(b"<p>x</p>", target=before)
    assert not stale["ok"] and stale["code"] == "staleRevision", stale
    undone = editor.outcome(editor.accepted(op="undo", target=editor.target))
    assert undone["documentChanged"] and editor.text(1) == "앞"
    for data in (b"\xff\xfe", b"x" * (limit + 1)):
        try:
            refused = editor.paste_html(data)
        except NativeCallError as error:
            assert error.code in ("invalidArgument", "limitExceeded", "byteCapacity"), error
        else:
            assert not refused["ok"], refused


def run(library, only=None):
    parts = {"keyboard": keyboard, "overwrite": overwrite, "tabKey": tab_key, "htmlObjects": html_objects}
    with NativeWorker(library) as worker:
        capabilities = worker.host.call("capabilities")
        for name in ("insertTextControls", "wordEditing", "overwriteTyping", "tabKeyCommands", "htmlObjectPaste"):
            assert capabilities[name] is True, name
        editor = TypingEditor(worker)
        for name, part in parts.items():
            if only in (None, name):
                part(editor)
                print(f"{name}: ok")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("library", type=Path)
    parser.add_argument("--only")
    arguments = parser.parse_args()
    run(arguments.library, arguments.only)
