#!/usr/bin/env python3
"""Run every entry of apps/Shared/editing-actions.json through the native ABI.

`Form` is the reference for the evaluators in the GTK, AppKit and Flutter apps;
apps/Shared/editing-actions.cases.json holds the cases they all share.
"""

import argparse
import copy
import json
import math
import re
from pathlib import Path

from native_equation_contract import NativeWorker, caret, point
from native_editing_tools_contract import ToolEditor

ROOT = Path(__file__).resolve().parents[3]
SHARED = ROOT / "apps/Shared"
SAMPLES = ROOT / "samples"
MISSING = object()
UNITS = {"mm": 7200 / 25.4}


def walk(value, path):
    """Follow a dotted path; a number indexes a list and an empty path is the value itself."""
    for part in path.split(".") if path else ():
        if isinstance(value, list) and part.isdigit() and int(part) < len(value):
            value = value[int(part)]
        elif isinstance(value, dict) and part in value:
            value = value[part]
        else:
            return MISSING
    return value


def store(root, path, value):
    """Write a dotted path, creating lists for numbers. `*` writes all seven language slots."""
    head, _, rest = path.partition(".")
    for part in map(str, range(7)) if head == "*" else (head,):
        if isinstance(root, list):
            index = int(part)
            root.extend([None] * (index + 1 - len(root)))
        else:
            index = part
            root.setdefault(index, None)
        if not rest:
            root[index] = copy.deepcopy(value)
            continue
        if root[index] is None:
            root[index] = [] if rest[0].isdigit() or rest[0] == "*" else {}
        store(root[index], rest, value)


def evaluate(template, scope):
    """Fill `$path` strings. `$path?` drops the key when the value is missing or empty."""
    if isinstance(template, str) and template.startswith("$"):
        value = walk(scope, template[1:].rstrip("?"))
        if template.endswith("?"):
            return MISSING if value in (MISSING, None, "", {}) else value
        if value is MISSING or (template.startswith("$changes") and not value and value is not False and value != 0):
            raise LookupError(template)
        return value
    if isinstance(template, dict):
        filled = {key: evaluate(item, scope) for key, item in template.items()}
        return {key: item for key, item in filled.items() if item is not MISSING}
    if isinstance(template, list):
        return [evaluate(item, scope) for item in template]
    return template


def show(field, value, choices, scope):
    """The text an input starts with. Mixed and missing values start empty."""
    kind = field["type"]
    if kind == "choice":
        listed = field["choices"] if isinstance(field["choices"], list) else choices[field["choices"]]
        items = [evaluate(item, scope) for item, _ in listed]
        return next((str(at) for at, item in enumerate(items) if item == value and type(item) is type(value)), "")
    if value is None:
        return ""
    if kind == "check":
        return "true" if value else "false"
    if kind == "number":
        scaled = value / UNITS.get(field.get("unit"), field.get("unit") or 1)
        return f"{scaled:.2f}".rstrip("0").rstrip(".") or "0"
    if kind == "chart":
        rows = [["", *(item["name"] or "" for item in value["series"])]]
        count = max((len(item["values"]) for item in value["series"]), default=0)
        labels = value.get("labels") or []
        for row in range(count):
            rows.append([labels[row] if row < len(labels) else str(row + 1),
                         *(item["values"][row] if row < len(item["values"]) else "" for item in value["series"])])
        return "\n".join("\t".join(row) for row in rows)
    return value


def parse(field, text, choices, scope, original):
    kind = field["type"]
    if kind == "choice":
        listed = field["choices"] if isinstance(field["choices"], list) else choices[field["choices"]]
        return evaluate(listed[int(text)][0], scope)
    if kind == "check":
        return text == "true"
    if kind == "number":
        number = float(text) if re.fullmatch(r"-?[0-9]+(\.[0-9]+)?", text) else math.nan
        if not field.get("min", number) <= number <= field.get("max", number):
            raise ValueError(field["label"])
        return int(number * UNITS.get(field.get("unit"), field.get("unit") or 1) + (0.5 if number >= 0 else -0.5))
    if kind == "color":
        if not re.fullmatch("#[0-9A-Fa-f]{6}", text):
            raise ValueError(field["label"])
        return text
    if kind == "chart":
        rows = [line.split("\t") for line in text.rstrip("\n").split("\n")]
        width = len(rows[0])
        if width < 2 or len(rows) < 2 or any(len(row) != width for row in rows):
            raise ValueError(field["label"])
        data = {"series": [{"name": rows[0][at] if at > len(original["series"]) or original["series"][at - 1]["name"] is not None
                            else None, "values": [row[at] for row in rows[1:]]} for at in range(1, width)]}
        if original.get("labels"):
            data["labels"] = [row[0] for row in rows[1:]]
        return data
    return text


class Form:
    """One dialog: `texts` starts as shown to the user and is what the user may change."""

    def __init__(self, action, choices, scope):
        self.choices, self.scope = choices, scope
        # An extra field steers the command and is not part of the edited object.
        self.extra = action.get("extra", [])
        base = walk(scope, action["at"]) if "at" in action else action.get("base", {})
        self.base = {} if base in (MISSING, None) else base
        self.fields = [*(field for field in action.get("fields", [])
                         if not field.get("optional") or walk(self.base, field["key"]) is not MISSING), *self.extra]
        self.initial = {}
        for field in self.fields:
            at = field.get("at", field["key"])
            value = walk(scope, at[1:]) if at.startswith("$") else walk(self.base, at)
            if value in (MISSING, None) and "value" in field:
                value = evaluate(field["value"], scope)
            self.initial[field["key"]] = None if value is MISSING else value
        self.shown = {field["key"]: show(field, self.initial[field["key"]], choices, scope) for field in self.fields}
        self.texts = dict(self.shown)

    def result(self):
        values, changes, merged = {}, {}, copy.deepcopy(self.base)
        for field in self.fields:
            key, text = field["key"], self.texts[field["key"]]
            changed = text != self.shown[key]
            if changed and (text or field["type"] in ("text", "lines")):
                value = parse(field, text, self.choices, self.scope, self.initial[key])
            elif text or (field["type"] in ("text", "lines") and self.initial[key] is not None) or not changed:
                value = self.initial[key]
                if value is None:
                    if field["type"] in ("text", "lines"):
                        store(values, key, "")
                    continue
            else:
                continue
            store(values, key, value)
            if field in self.extra:
                continue
            store(merged, key, value)
            if changed:
                store(changes, key, value)
                for name, extra in field.get("with", {}).items():
                    store(changes, name, extra)
        return {**self.scope, "values": values, "changes": changes, "merged": merged}


class Runner:
    def __init__(self, editor, catalog):
        self.editor, self.catalog, self.ran = editor, catalog, set()
        self.block = None  # the apps keep a block of cells apart from the text selection

    def scope(self):
        selection = self.editor.accepted(op="info")["info"]["selection"]
        caret = self.editor.send(op="caretRect", target=self.editor.target, position=selection["focus"])
        return {"page": 0, "section": selection["focus"]["section"], "selection": selection,
                "position": selection["focus"], "cells": self.block or selection, "cellBlock": self.block is not None,
                **({"caretPage": caret["caret"]["page"]} if caret["ok"] else {})}  # a new header may not show yet

    def ask(self, template, scope):
        return self.editor.accepted(target=self.editor.target, **evaluate(template, scope))

    def open(self, name, row=None, **scope):
        """Open an entry the way the apps do and return its form."""
        action = self.catalog["actions"][name]
        scope = {**self.scope(), **scope}
        if "object" in scope:
            scope["state"] = self.editor.ask(kind="objectState", object=scope["object"])
        if "when" in action:
            state = walk(scope, action["when"])
            assert state is not MISSING and state is not None and state is not False, name  # 0 is the first chart
        if "pick" in action:
            rows = walk(self.ask(action["pick"]["read"], scope), action["pick"]["rows"])
            scope["row"] = next(item for item in rows if row is None or row(item))
        if "read" in action:
            scope["read"] = self.ask(action["read"], scope)
            if "missing" in action:
                assert walk(scope, action["at"]) not in (MISSING, None), name
        if "repeat" in action:
            scope["rows"] = walk(scope["read"], action["repeat"]["rows"])
        return Form(action, self.catalog["choices"], scope)

    def __call__(self, name, button=None, /, row=None, filled=None, objects=None, object=None, hit=None, **texts):
        action = self.catalog["actions"][name]
        extra = {key: value for key, value in (("objects", objects), ("object", object), ("hit", hit)) if value is not None}
        form = self.open(name, row, **extra)
        for key, text in texts.items():
            key = key.replace("__", ".")
            assert key in form.texts, (name, key)
            form.texts[key] = text
        scope = form.result()
        if filled is not None:
            scope["filled"] = filled(scope["rows"])
        sends = {item["label"]: item["send"] for item in action["buttons"]} if "buttons" in action else {None: action["send"]}
        request = evaluate(sends[button], scope)
        if "command" in request:
            self.editor.command(**request)
        else:
            self.editor.accepted(target=self.editor.target, **request)
        self.ran.add((name, button))
        return scope


def shared_cases():
    """The apps' evaluators run the same file, so a difference shows up as one failing case."""
    cases = json.loads((SHARED / "editing-actions.cases.json").read_text(encoding="utf-8"))
    for case in cases["evaluate"]:
        try:
            result = {"result": evaluate(case["template"], case["scope"])}
        except LookupError:
            result = {"missing": True}
        assert result == {key: case[key] for key in ("result", "missing") if key in case}, case
    for case in cases["forms"]:
        form = Form(case["action"], cases["choices"], case["scope"])
        assert form.shown == case["shown"], (form.shown, case["shown"])
        form.texts.update(case["input"])
        try:
            result = form.result()
        except ValueError as error:
            assert str(error) == case["invalid"], case
            continue
        assert "invalid" not in case, case
        for key in ("values", "changes", "merged"):
            assert result[key] == case[key], (key, result[key], case[key])


def text(run, editor):
    editor.new()
    editor.begin(caret(0))
    editor.type("굵은 글과 보통 글")
    editor.span(0, 2)
    run("characterShape", character__bold="0", **{"character__fontSlotNames__*": "함초롬돋움", "character__fontSize": "14.5",
                                                 "character__metricSlots__*__ratio": "90"})
    form = run.open("characterShape")
    assert form.shown["character.fontSize"] == "14.5" and form.shown["character.metricSlots.*.ratio"] == "90", form.shown
    assert form.shown["character.fontSlotNames.*"] == "함초롬돋움" and form.shown["character.bold"] == "0"
    run("paragraphShape", paragraph__alignment="2", paragraph__marginLeft="12.5", paragraph__lineSpacing="180")
    form = run.open("paragraphShape")
    assert (form.shown["paragraph.alignment"], form.shown["paragraph.marginLeft"]) == ("2", "12.5"), form.shown
    editor.accepted(op="executeCommand", target=editor.target,
                    command=evaluate(run.catalog["actions"]["copyFormat"]["send"], run.scope()))
    run.ran.add(("copyFormat", None))
    editor.span(6, 9)
    run("pasteFormat")
    assert run.open("characterShape").shown["character.fontSize"] == "14.5"
    editor.select(point(0, 3))
    run("hangingIndent")
    for name in ("lineBreak", "noBreakSpace", "fixedSpace"):
        run(name)


def styles(run, editor):
    editor.new()
    editor.begin(caret(0))
    editor.type("스타일을 쓸 글")
    run("newStyle", name="내 양식", character__bold="0", paragraph__alignment="2")
    mine = lambda name: lambda item: item["name"] == name
    run("applyStyle", row=mine("내 양식"))
    assert run.open("characterShape").shown["character.bold"] == "0"
    run("editStyle", "고치기", row=mine("내 양식"), name="새 양식", paragraph__marginLeft="10")
    assert run.open("editStyle", mine("새 양식")).shown["paragraph.marginLeft"] == "10"
    run("editStyle", "지우기", row=mine("새 양식"))
    run("numbering", **{"0__format": "제^1조", "0__numberFormat": "2", "target": "0"})
    level = editor.ask(kind="listDefinitions")["numberings"][-1]["levels"]
    assert (level[0]["format"], level[0]["numberFormat"], level[1]["format"]) == ("제^1조", 2, "^2."), level
    run("levelDown")
    run("levelUp")
    run("restartNumbering", "이 번호부터 시작", start="4")
    run("restartNumbering", "앞 번호에 이어서")
    refused = evaluate(run.catalog["actions"]["restartNumbering"]["buttons"][2]["send"], run.scope())
    assert refused["action"]["restart"] == {"kind": "previous"}
    run.ran.add(("restartNumbering", "이전 번호 목록에 이어서"))
    run("bullet", char="2")
    assert editor.ask(kind="listDefinitions")["bullets"][-1]["char"] == "\uf06e"
    run("noList")


def references(run, editor):
    editor.new()
    editor.begin(caret(0))
    editor.type("앞 ")
    run("link", url="https://example.com/a", text="누리집")
    editor.select(point(0, 3))
    run("editLink", "고치기", url="https://example.com/b")
    assert run.open("editLink").shown == {"url": "https://example.com/b", "text": "누리집"}
    run("editLink", "링크 지우기")
    run("bookmark", name="자리")
    editor.command(command="splitParagraph")
    run("bookmarkLink", text="자리로")
    run("bookmarks", "이동")
    run("bookmarks", "이름 바꾸기", name="새 자리")
    run("bookmarks", "지우기")
    editor.new()
    editor.begin(caret(0))
    run("field", name="이름", guide="이름 입력")
    editor.select(point(0, 0))
    run("editField", "고치기", name="성명")
    assert run.open("editField").shown["name"] == "성명"
    run("fillFields", filled=lambda rows: [{"fieldId": rows[0]["fieldId"], "value": "홍길동"}])
    editor.select(point(0, 1))
    run("editField", "누름틀 지우기")
    assert editor.ask(kind="fields")["fields"] == []


def notes(run, editor):
    editor.new()
    editor.begin(caret(0))
    editor.type("메모를 단 글")
    editor.span(0, 2)
    run("memo", author="가", text="첫 줄\n둘째 줄")
    run("memos", "메모한 글로 이동")
    run("memos", "메모 글 바꾸기", text="고친 글")
    run("memos", "댓글 달기", row=lambda item: item["parent"] is None, reply="답", author="나")
    assert sorted(item["text"] for item in editor.ask(kind="memos")["memos"]) == ["고친 글", "답"]
    run("memos", "지우기", row=lambda item: item["parent"] is None)
    run("memoShape", width="50", fillColor="#FFEECC")
    assert run.open("memoShape").shown["width"] == "50"
    editor.select(point(0, 0))
    run("footnote")
    run("leaveStory")
    editor.select(point(0, 3))
    run("endnote")
    run("leaveStory")
    run("footnoteShape", numberFormat="1", suffixChar="]", noteSpacing="3")
    run("endnoteShape", numberFormat="2")
    assert run.open("footnoteShape").shown["noteSpacing"] == "3"
    assert editor.ask(kind="noteShape", section=0, endnote=True)["numberFormat"] == "upperRoman"
    editor.select(point(0, 0))
    run("openNote")
    run("leaveStory")


def pages(run, editor):
    editor.new()
    editor.begin(caret(0))
    editor.type("본문")
    run("pageSetup", marginLeft="20", landscape="1")
    assert run.open("pageSetup").shown["marginLeft"] == "20"
    run("pageBorder", borderTop__type="1", borderTop__width="5", borderTop__color="#FF0000", fillType="1", fillColor="#FFFFEE")
    assert run.open("pageBorder").shown["borderTop.color"].lower() == "#ff0000"
    run("columns", count="2", gap="10")
    assert run.open("columns").shown["count"] == "2"
    run("columns", count="1")
    run("section", pageNum="7", hideHeader="true", section="0")
    assert run.open("section").shown["pageNum"] == "7"
    run("pageHide", footer="true")
    assert run.open("pageHide").shown["footer"] == "true"
    run("header")
    run("headerField", field="1")
    run("leaveStory")
    run("footer")
    run("leaveStory")
    run("headerFor", "편집", isHeader="0", applyTo="2")
    run("leaveStory")
    run("headerFor", "지우기", isHeader="0", applyTo="2")
    run("watermark", text="시안")
    assert run.open("watermark").shown["text"] == "시안"
    run("columnBreak")
    run("pageBreak")


def tables(run, editor):
    editor.new()
    editor.begin(caret(0))
    run("table", rows="4", columns="3")
    first = run.scope()["position"]

    def cell(index, end=None):
        def place(at):
            return {**first, "cellPath": [*first["cellPath"][:-1], {**first["cellPath"][-1], "cell": at}]}
        editor.select(place(index))
        run.block = None if end is None else {"anchor": place(index), "focus": place(end)}

    run("tableSize", tableWidth="120")
    assert run.open("tableSize").shown["tableWidth"] == "120"

    for index, value in ((0, "1200"), (1, "34")):
        cell(index)
        editor.type(value)
    cell(2)
    run("formula", "넣기", format="1")
    assert run.open("formula").shown == {"formula": "=SUM(left)", "format": "1"}
    run("recalculate")
    run("formula", "계산식 지우기")
    cell(0)
    run("thousands")
    run("addDecimal")
    run("removeDecimal")
    cell(0, 5)
    run("blockFormula", all="0")
    run("cellShape", borderTop__type="8", fillType="1", fillColor="#FFFF00", verticalAlign="0")
    assert run.open("cellShape").shown["fillColor"].upper() == "#FFFF00"
    run("characterShape", character__bold="0")
    cell(0)
    for name in ("equalWidths", "equalHeights", "copyTransposed", "transpose"):
        run(name)
    cell(0)
    run("pasteTransposed")
    cell(6)
    run("splitTable")
    cell(0)
    run("joinTable")
    for name in ("rowAbove", "rowBelow", "columnLeft", "columnRight", "deleteRow", "deleteColumn"):
        cell(0)
        run(name)
    cell(0, 1)
    run("mergeCells")
    cell(0)
    run("unmergeCells")
    cell(0)
    run("splitCells", rows="2")
    cell(0)
    run("tableShape", pageBreak="1", repeatHeader="true", placement__textWrap="1", outerLeft="2")
    assert run.open("tableShape").shown["outerLeft"] == "2"
    run("deleteTable")


def objects(run, editor):
    editor.new()
    editor.begin(caret(0))
    run("equation", script="x over 2")
    run("shape", width="20", height="10")
    run("shape", shape="1", width="20", height="10")

    def drawings():
        found = []
        for paragraph in range(4):
            for control in range(4):
                address = {"section": 0, "paragraph": paragraph, "control": control}
                reply = editor.send(op="documentQuery", target=editor.target,
                                    query={"kind": "objectState", "object": address})
                if reply["ok"] and reply["data"]["canGroup"]:
                    found.append(address)
        assert len(found) == 2, found
        return found

    found = drawings()
    for name in ("front", "backward", "forward", "back"):
        run(name, object=found[0])
    run("caption", "넣거나 고치기", object=found[0], side="1", spacing="2")
    assert run.open("caption", object=found[0]).shown["side"] == "1"
    run("caption", "캡션 지우기", object=found[0])
    scope = run.scope()
    group = evaluate(run.catalog["actions"]["group"]["send"], {**scope, "objects": found})
    grouped = editor.accepted(op="executeCommand", target=editor.target, command=group)
    editor.target["revision"] = editor.accepted(op="info")["info"]["revision"]
    run.ran.add(("group", None))
    group = {"object": grouped["movedPicture"], "hit": {"shapeType": "group"}}
    run("shapeShape", **group, width="30")
    form = run.open("shapeShape", **group)
    assert form.shown["width"] == "30" and "lineType" not in form.shown, form.shown
    run("ungroup", object=group["object"])
    found = drawings()
    shape = {"object": found[0], "hit": {"shapeType": "rectangle"}}
    run("shapeShape", **shape, width="30", lineType="2", textWrap="0")
    assert run.open("shapeShape", **shape).shown["width"] == "30"
    run("shapeText", **shape)
    editor.type("도형 글")
    run("deleteObject", object=found[1])


def pictures(run, editor, document):
    editor.open(document)
    editor.begin(caret(0))
    hit = editor.accepted(op="pictureObjectAt", target=editor.target, page=0, x=180, y=160)["picture"]
    picture = {"object": hit["address"], "hit": hit}
    run("pictureShape", **picture, width="40", transform__rotationAngle="90", placement__treatAsChar="false")
    hit = editor.accepted(op="pictureObjectAt", target=editor.target, page=0, x=180, y=160)["picture"]
    assert hit["properties"]["transform"]["rotationAngle"] == 90 and not hit["properties"]["placement"]["treatAsChar"], hit


def chart(run, editor, document):
    editor.open(document)
    for paragraph in range(200):
        for control in range(4):
            address = {"section": 0, "paragraph": paragraph, "control": control}
            reply = editor.send(op="documentQuery", target=editor.target, query={"kind": "objectState", "object": address})
            if reply["ok"] and reply["data"]["chart"] is not None:
                editor.begin(caret(0))
                table = run.open("chart", object=address).shown["data"].split("\n")
                row = table[1].split("\t")
                table[1] = "\t".join([*row[:-1], "77"])
                run("chart", object=address, data="\n".join(table))
                assert run.open("chart", object=address).shown["data"] == "\n".join(table)
                return
    raise AssertionError("the document has no chart")


def run(library):
    catalog = json.loads((SHARED / "editing-actions.json").read_text(encoding="utf-8"))
    listed = [name for menu in catalog["menus"] for name in menu["actions"] if name]
    assert sorted(listed) == sorted(catalog["actions"])
    shared_cases()
    with NativeWorker(library) as worker:
        capabilities = worker.host.call("capabilities")
        for name, action in catalog["actions"].items():
            assert capabilities.get(action["capability"]) is True, (name, action["capability"])
        editor = ToolEditor(worker)
        runner = Runner(editor, catalog)
        for part in (text, styles, references, notes, pages, tables, objects):
            part(runner, editor)
            print(f"{part.__name__}: ok")
        chart(runner, editor, (SAMPLES / "chart/세로막대형/묶은세로막대형.hwpx").read_bytes())
        pictures(runner, editor, (SAMPLES / "issue8271/tac_picture_topandbottom_textbox.hwpx").read_bytes())
        print("chart, pictures: ok")
        wanted = {(name, button) for name, action in catalog["actions"].items()
                  for button in ([item["label"] for item in action["buttons"]] if "buttons" in action else [None])}
        assert wanted == runner.ran, wanted ^ runner.ran
        print(f"{len(catalog['actions'])} entries: ok")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("library", type=Path)
    run(parser.parse_args().library)
