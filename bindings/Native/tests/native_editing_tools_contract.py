#!/usr/bin/env python3
"""Edit tables, objects, captions, styles, lists, memos and section settings through the native ABI."""

import argparse
from pathlib import Path

from native_equation_contract import NativeWorker, caret, point
from native_references_contract import ReferenceEditor


class ToolEditor(ReferenceEditor):
    def act(self, command, /, **action):
        return self.command(command=command, action=action)

    def refuses(self, command, code="invalidArgument", /, **action):
        revision = self.target["revision"]
        assert self.refused(command=command, action=action) == code, action
        assert self.target["revision"] == revision

    def span(self, start, end, paragraph=0):
        self.select(point(paragraph, start), point(paragraph, end))


def tables(editor):
    editor.new()
    editor.begin(caret(0))
    first = editor.command(command="createTable", rows=2, columns=3)["selection"]["focus"]

    def cell(index):
        path = [*first["cellPath"][:-1], {**first["cellPath"][-1], "cell": index}]
        return {**first, "cellPath": path}

    def tool(at, end=None, **action):
        selection = {"anchor": cell(at), "focus": cell(at if end is None else end)}
        return editor.command(command="editTableTools", selection=selection, action=action)

    for index, text in ((0, "1200"), (1, "34")):
        editor.select(cell(index))
        editor.type(text)
    preview = editor.ask(kind="formulaPreview", position=cell(2), formula="=SUM(left)", format="%g,")
    assert preview["text"] == "1,234", preview
    tool(2, kind="setFormula", formula="=SUM(left)", format="%g,")
    formula = editor.ask(kind="cellFormula", position=cell(2))["formula"]
    assert (formula["formula"], formula["text"]) == ("=SUM(left)", "1,234"), formula
    editor.select(cell(0))
    editor.type("1")
    tool(0, kind="recalculate")
    assert editor.ask(kind="cellFormula", position=cell(2))["formula"]["text"] != "1,234"
    tool(2, kind="removeFormula")
    assert editor.ask(kind="cellFormula", position=cell(2))["formula"] is None
    tool(3, 5, kind="split")


def objects(editor):
    editor.new()
    editor.begin(caret(0))
    editor.type("앞")
    editor.select(point(0, 0))
    editor.command(command="insertShape", shape="rectangle", width=7200, height=3600)
    shape = None
    for control in range(6):
        address = {"section": 0, "paragraph": 0, "control": control}
        reply = editor.send(op="documentQuery", target=editor.target, query={"kind": "objectState", "object": address})
        if reply["ok"] and reply["data"]["canOrder"]:
            shape = address
    state = editor.ask(kind="objectState", object=shape)
    assert state["canCaption"] and state["caption"] is None and state["chart"] is None, state
    layout = {"side": "bottom", "align": "center", "width": 8504, "spacing": 850}
    editor.act("arrangeObjects", kind="setCaption", object=shape, layout=layout)
    caption = editor.ask(kind="objectState", object=shape)["caption"]
    assert caption["layout"] == layout, caption
    editor.select(caption["start"])
    editor.type("설명")
    assert "설명" in editor.ask(kind="objectState", object=shape)["caption"]["text"]
    editor.act("arrangeObjects", kind="removeCaption", object=shape)
    editor.refuses("arrangeObjects", kind="ungroup", object=shape)
    editor.refuses("arrangeObjects", kind="group", objects=[shape])
    assert state["canDelete"], state
    editor.act("arrangeObjects", kind="delete", object=shape)
    editor.refuses("arrangeObjects", kind="delete", object=shape)

    # 묶은 개체도 자식의 자리와 자식 사이의 빈 자리에서 한 개체로 고른다.
    def hit(place):
        x, y = place["x"] + place["width"] / 2, place["y"] + place["height"] / 2
        return editor.accepted(op="pictureObjectAt", target=editor.target, page=0, x=x, y=y, includeShapes=True).get("shape")

    def hits():
        column = ({"x": 150, "y": y, "width": 0, "height": 0} for y in range(0, 800, 5))
        return {found["address"]["paragraph"]: found for found in map(hit, column) if found}

    editor.new()
    editor.begin(caret(0))
    editor.type("앞")
    for kind in ("rectangle", "ellipse"):
        editor.command(command="insertShape", shape=kind, width=7200, height=3600)
    parts = list(hits().values())
    assert [part["shapeType"] for part in parts] == ["rectangle", "ellipse"], parts
    editor.act("arrangeObjects", kind="group", objects=[part["address"] for part in parts])
    group, = hits().values()
    top, bottom = (part["bounds"] for part in parts)
    assert group["shapeType"] == "group" and abs(group["bounds"]["y"] - top["y"]) < 1, (group, top)
    between = {**top, "y": top["y"] + top["height"], "height": bottom["y"] - top["y"] - top["height"]}
    assert between["height"] > 1 and all(hit(place) == group for place in (top, between, bottom)), group
    state = editor.ask(kind="objectState", object=group["address"])
    assert state["canUngroup"] and not state["canEditText"], state
    editor.act("arrangeObjects", kind="ungroup", object=group["address"])
    assert all(found["shapeType"] != "group" for found in hits().values())


def styles(editor):
    editor.new()
    editor.begin(caret(0))
    editor.type("굵은 글과 보통 글")
    editor.act("editStyle", kind="create", name="내 양식", character={"bold": True}, paragraph={"alignment": "center"})
    style = editor.ask(kind="styles")["styles"][-1]
    assert style["name"] == "내 양식", style
    shape = editor.ask(kind="styleShape", id=style["id"])
    assert shape["character"]["bold"] and shape["paragraph"]["alignment"] == "center"
    editor.act("editStyle", kind="update", id=style["id"], name="새 양식")
    editor.act("editStyle", kind="delete", id=style["id"])
    editor.refuses("editStyle", "unsupported", kind="delete", id=0)

    level = {"format": "제^1조", "numberFormat": 0, "start": 1, "align": 0, "useInstWidth": True,
             "autoIndent": True, "widthAdjust": 0, "textOffset": 50}
    editor.act("editStyle", kind="defineNumbering", levels=[level] * 7)
    assert editor.ask(kind="listDefinitions")["numberings"][-1]["levels"][0]["format"] == "제^1조"
    editor.act("editStyle", kind="changeLevel", down=True)
    editor.act("editStyle", kind="restartNumbering", restart={"kind": "new", "start": 4})

    tail = {"anchor": point(0, 6), "focus": point(0, 9)}
    editor.span(6, 9)
    editor.refuses("editStyle", kind="pasteFormat", selection=tail)
    editor.span(0, 2)
    editor.command(command="formatTextShape", selection={"anchor": point(0, 0), "focus": point(0, 2)},
                   cellBlock=False, paragraph={}, character={"bold": True, "textColor": "#cc0000"})
    revision = editor.target["revision"]
    editor.accepted(op="executeCommand", target=editor.target,
                    command={"command": "editStyle", "action": {"kind": "copyFormat", "position": point(0, 1)}})
    assert editor.target["revision"] == revision
    editor.span(6, 9)
    editor.act("editStyle", kind="pasteFormat", selection=tail)


def memos(editor):
    editor.new()
    editor.begin(caret(0))
    editor.type("메모를 단 글")
    editor.refuses("editMemo", kind="insert", author="", text="고른 글이 없다")
    editor.span(0, 2)
    editor.act("editMemo", kind="insert", author="가", text="첫 줄\n둘째 줄")
    (memo,) = editor.ask(kind="memos")["memos"]
    assert (memo["author"], memo["text"], memo["anchorText"]) == ("가", "첫 줄\n둘째 줄", "메모"), memo
    editor.act("editMemo", kind="reply", id=memo["id"], author="나", text="답")
    editor.act("editMemo", kind="setText", id=memo["id"], text="고친 글")
    found = editor.ask(kind="memos")["memos"]
    assert sorted(item["text"] for item in found) == ["고친 글", "답"], found
    editor.act("editMemo", kind="remove", id=memo["id"])
    assert editor.ask(kind="memos")["memos"] == []
    shape = {**editor.ask(kind="memoShape", section=0), "width": 12000, "fillColor": "#FFEECC"}
    editor.act("editMemo", kind="setShape", shape=shape)
    assert editor.ask(kind="memoShape", section=0) == shape


def sections(editor):
    editor.new()
    editor.begin(caret(0))
    editor.act("editSection", kind="setSection", section=0, properties={"pageNum": 7, "hideHeader": True})
    saved = editor.ask(kind="sectionSettings", section=0)
    assert saved["pageNum"] == 7 and saved["hideHeader"] is True, saved
    editor.refuses("editSection", kind="setSection", properties={"pageNum": -1})
    editor.refuses("editSection", kind="setSection", properties={"nothing": 1})
    for endnote in (False, True):
        changes = {"numberFormat": "circledDigit", "suffixChar": "]", "noteSpacing": 900}
        editor.act("editSection", kind="setNoteShape", endnote=endnote, properties=changes)
        shape = editor.ask(kind="noteShape", section=0, endnote=endnote)
        assert {key: shape[key] for key in changes} == changes, shape
        editor.refuses("editSection", kind="setNoteShape", endnote=endnote, properties={"noteSpacing": "900"})


def run(library):
    with NativeWorker(library) as worker:
        capabilities = worker.host.call("capabilities")
        for name in ("tableTools", "objectArrange", "styleEditing", "memoEditing", "sectionEditing"):
            assert capabilities[name] is True, name
        editor = ToolEditor(worker)
        for part in (tables, objects, styles, memos, sections):
            part(editor)
            print(f"{part.__name__}: ok")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("library", type=Path)
    run(parser.parse_args().library)
