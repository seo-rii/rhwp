#!/usr/bin/env python3
"""Exercise native cell formatting, history, mixed values and actual HWP/HWPX persistence."""

import argparse
from io import BytesIO
from xml.etree import ElementTree
from zipfile import ZipFile

from native_equation_contract import NativeWorker, caret


def cell(template, index):
    return {**template, "scalarOffset": 0, "cellPath": [
        *template["cellPath"][:-1], {**template["cellPath"][-1], "cell": index, "paragraph": 0},
    ]}


def block(anchor, focus=None):
    return {"anchor": anchor, "focus": anchor if focus is None else focus}


def run(library):
    with NativeWorker(library) as worker:
        def request(op, **kw):
            return worker.wait(worker.submit({"op": op, **kw}))

        def accepted(op, **kw):
            result = request(op, **kw)
            assert result["ok"], result
            return result

        def edit(op, **kw):
            outcome = accepted(op, target=target, **kw)["outcome"]
            target["revision"] = outcome["revision"]
            return outcome

        def command(name, **kw):
            return edit("executeCommand", command={"command": name, **kw})

        def appearance(selection, **kw):
            result = accepted("tableCellAppearance", target=target, selection=selection, **kw)
            assert result["target"] == target and result["kind"] == "tableCellAppearance"
            return result["appearance"]

        def apply(selection, properties, **kw):
            return command("formatTableCells", selection=selection, properties=properties, **kw)

        def save(file_format):
            result = accepted("prepareSave", target=target, format=file_format)
            data = worker.copy_buffer(result)
            accepted("cancelSave", documentId=target["documentId"], token=result["token"])
            return data

        def saved_appearance(data, selection):
            handle = worker.host.open_bytes(data)
            try:
                info = worker.host.request(handle, op="info")
                result = worker.host.request(handle, op="tableCellAppearance",
                                             expectedRevision=info["revision"], selection=selection)
                assert result["ok"], result
                return result["appearance"]
            finally:
                worker.host.call("close", handle)

        assert worker.host.call("capabilities")["tableCellAppearance"]
        info = accepted("new")["info"]
        target = {k: info[k] for k in ("documentId", "revision")}
        accepted("beginEdit", target=target, selection=caret(0))
        root = command("createTable", rows=2, columns=2)["selection"]["focus"]
        a, b, c, d = [cell(root, n) for n in range(4)]
        top, left, whole = block(a, b), block(a, c), block(a, d)
        initial = appearance(whole)
        assert initial["editable"] and initial["selectedCellCount"] == 4
        assert appearance(block(a), all=True) == initial

        # The same explicit physical set drives highlight, readback and each edit.
        assert worker.host.call("capabilities")["nonContiguousTableCells"]
        def select(anchor, focus, cells):
            return accepted("tableCellSelection", target=target, page=0, fontGeneration=info["fontGeneration"],
                            anchor=anchor, focus=focus, cells=cells)["selection"]

        diagonal = [3, 0, 3]
        chosen = select(b, d, diagonal)
        assert chosen["cellIndices"] == [0, 3] and chosen["selectedCellCount"] == 2
        assert chosen["anchor"] == a and chosen["focus"] == d
        assert not chosen["rectangular"] and not chosen["gridEditable"]
        first = select(a, a, [0])["bounds"]
        last = select(d, d, [3])["bounds"]
        assert len(first) == len(last) == 1 and first != last
        def rectangles(bounds):
            return sorted((r["x"], r["y"], r["width"], r["height"]) for r in bounds)
        assert rectangles(chosen["bounds"]) == rectangles(first + last)
        assert select(a, b, [0, 1])["rectangular"]
        props = {"fillColor": "#873bac", "borderLeft": {"color": "#6a15a3"}}
        apply(whole, props, cells=diagonal, borderScope="outer")
        command("formatTableCellText", selection=whole, cells=diagonal, characters={"textColor": "#abcdef"})
        command("formatTextShape", selection=whole, cells=diagonal, cellBlock=True, paragraph={"indent": -280})
        for index, point in enumerate([a, b, c, d]):
            selected = index in diagonal
            props = appearance(block(point))
            assert (props["values"]["fillColor"] == "#873bac") == selected
            assert (props["values"]["borderLeft"]["color"] == "#6a15a3") == selected
            assert (props["formatting"]["textColor"] == {"kind": "uniform", "value": "#abcdef"}) == selected
            shape = accepted("textShape", target=target, selection=block(point), cellBlock=True)
            assert (shape["values"]["paragraph"]["indent"] == -280) == selected
        assert appearance(whole, cells=diagonal)["values"]["fillColor"] == "#873bac"
        before_rejected = appearance(whole)
        for operation, code in [
            ({"command": "editTableGrid", "selection": whole, "cells": diagonal, "action": {"kind": "merge"}}, "unsupported"),
            ({"command": "formatTableCells", "selection": whole, "cells": [4], "properties": {"paddingTop": 77}}, "invalidArgument"),
            ({"command": "formatTableCells", "selection": whole, "cells": diagonal, "all": True, "properties": {"paddingTop": 77}}, "invalidArgument"),
        ]:
            result = request("executeCommand", target=target, command=operation)
            assert result["code"] == code, result
        assert appearance(whole) == before_rejected
        edit("undo")
        edit("redo")
        assert accepted("textShape", target=target, selection=whole, cellBlock=True, cells=diagonal)["values"]["paragraph"]["indent"] == -280
        for file_format in ("hwp", "hwpx"):
            data = save(file_format)
            assert saved_appearance(data, block(d))["values"]["fillColor"] == "#873bac"
            assert saved_appearance(data, block(b))["values"]["fillColor"] != "#873bac"
        for _ in range(3):
            edit("undo")
        assert appearance(whole) == initial

        # Newly created cells still own a persisted paragraph mark. A block edit
        # must style each mark before the user has typed any text.
        apply(top, {"fillColor": "#871463", "borderLeft": {"type": 3, "width": 2}},
              borderScope="outer")
        painted = appearance(top)
        color = {"kind": "uniform", "value": "#125436"}
        paint_text = {"textColor": color["value"]}
        edit_result = command("formatTableCellText", selection=top, characters=paint_text)
        assert edit_result["documentChanged"] and edit_result["historyChanged"], edit_result
        for selected in (top, block(a), block(b)):
            actual = appearance(selected)
            assert actual["values"]["fillColor"] == "#871463", actual["values"]
            assert actual["formatting"]["textColor"] == color, actual["formatting"]
        assert appearance(block(c))["formatting"]["textColor"] != color
        unchanged = command("formatTableCellText", selection=top, characters=paint_text)
        assert not unchanged["documentChanged"] and not unchanged["historyChanged"]
        for file_format in ("hwp", "hwpx"):
            data = save(file_format)
            assert saved_appearance(data, top)["formatting"]["textColor"] == color, file_format
        edit("undo")
        assert appearance(top) == painted
        edit("redo")
        for pos in (a, b):
            edit("setSelection", selection=block(pos))
            edit("replace", text="한")
            assert appearance(block(pos))["formatting"]["textColor"] == color
        # A block mixing an occupied cell and an empty cell applies to both.
        edit("undo")
        blue = {"kind": "uniform", "value": "#345678"}
        command("formatTableCellText", selection=top, characters={"textColor": blue["value"]})
        assert appearance(top)["formatting"]["textColor"] == blue
        edit("undo")
        edit("undo")
        edit("undo")
        edit("undo")
        assert appearance(whole) == initial

        changed = apply(block(a), {"borderLeft": {"type": 3, "width": 3, "color": "#123456"}})
        assert changed["documentChanged"] and changed["historyChanged"]
        apply(block(c), {"borderLeft": {"type": 7, "width": 11, "color": "#654321"}})
        mixed = appearance(left)["values"]["borderLeft"]
        assert mixed == {"type": None, "width": None, "color": None}, mixed
        apply(left, {"borderLeft": {"color": "#AB0FE2"}})
        mixed = appearance(left)["values"]["borderLeft"]
        assert mixed == {"type": None, "width": None, "color": "#ab0fe2"}, mixed
        assert appearance(block(a))["values"]["borderLeft"]["type"] == 3
        assert appearance(block(c))["values"]["borderLeft"]["width"] == 11
        apply(whole, {"borderLeft": {"color": "#0000ff"}}, borderScope="inner")
        assert appearance(block(a))["values"]["borderLeft"]["color"] == "#ab0fe2"
        assert appearance(block(b))["values"]["borderLeft"]["color"] == "#0000ff"
        assert appearance(block(a))["values"]["borderRight"]["color"] == "#0000ff"
        apply(whole, {"borderLeft": {"color": "#22cc44"}}, borderScope="outer")
        assert appearance(block(c))["values"]["borderLeft"]["color"] == "#22cc44"
        assert appearance(block(d))["values"]["borderLeft"]["color"] == "#0000ff"

        layout = {"paddingLeft": 370, "paddingRight": 740, "paddingTop": 60, "paddingBottom": 80,
                  "applyInnerMargin": True, "verticalAlign": 2, "lineWrap": 1,
                  "isHeader": True, "editableInForm": True, "fieldName": '계약 & "A"', "width": 11000,
                  "height": 2200, "fillType": "solid", "fillColor": "#123fce",
                  "patternColor": "#342a18", "patternType": 3, "diagonalLine": 1,
                  "diagonalWidth": 7, "diagonalColor": "#447711", "diagonalSlash": 2}
        before = appearance(top)
        apply(top, layout)
        after = appearance(top)
        for key, value in layout.items():
            assert after["values"][key] == value, (key, after["values"][key], value)
        assert appearance(block(c))["values"]["fillType"] == "none"
        previous_revision = target["revision"]
        unchanged = apply(top, layout)
        assert not unchanged["documentChanged"] and not unchanged["historyChanged"]
        assert previous_revision == target["revision"]
        edit("undo")
        assert appearance(top) == before
        edit("redo")
        assert appearance(top) == after

        for bad, scope in (({"fieldName": "bad\x00"}, "each"), ({"paddingLeft": 10, "bad": 1}, "each"),
                           ({"borderLeft": {"color": "#fff"}}, "each"), ({"borderRight": {"width": 16}}, "outer"),
                           ({"width": -1}, "each"), ({"patternType": 6}, "each"),
                           ({"centerLine": "CROSS", "diagonalSlash": 2}, "each"),
                           ({"centerLine": "VERTICAL"}, "asOne")):
            rejected = request("executeCommand", target=target, command={
                "command": "formatTableCells", "selection": whole, "borderScope": scope, "properties": bad})
            assert rejected["code"] == "invalidArgument", (rejected, bad)
        assert appearance(top) == after
        stale = request("tableCellAppearance", target={**target, "revision": 0}, selection=top)
        assert stale["code"] == "staleRevision", stale
        for file_format in ("hwp", "hwpx"):
            reopened = saved_appearance(save(file_format), top)
            for key, value in layout.items():
                assert reopened["values"][key] == value, (file_format, key, reopened["values"][key], value)

        apply(block(a), {"centerLine": "CROSS"})
        diagonals = appearance(block(a))["values"]
        assert diagonals["centerLine"] == "CROSS" and diagonals["diagonalSlash"] == 0
        apply(block(a), {"cellProtect": True})
        protected = request("executeCommand", target=target, command={
            "command": "formatTableCellText", "selection": top, "alignment": "right"})
        assert protected["code"] == "unsupported", protected
        apply(block(a), {"cellProtect": False})

        for pos, text in ((a, "한글 가"), (b, "나😀")):
            edit("setSelection", selection=block(pos))
            edit("replace", text=text)
        command("formatTableCellText", selection=block(a), characters={"bold": True}, alignment="center")
        mixed_text = appearance(top)["formatting"]
        assert mixed_text["bold"] == {"kind": "mixed"} and mixed_text["alignment"] is None
        command("formatTableCellText", selection=top, characters={"textColor": "#FF309B", "bold": True},
                alignment="right")
        formatted = appearance(top)["formatting"]
        assert formatted["textColor"] == {"kind": "uniform", "value": "#ff309b"}
        assert formatted["bold"] == {"kind": "uniform", "value": True}
        assert formatted["alignment"] == "right"
        unchanged = command("formatTableCellText", selection=top, characters={"bold": True}, alignment="right")
        assert not unchanged["documentChanged"]
        edit("undo")
        assert appearance(top)["formatting"] == mixed_text
        edit("redo")
        assert appearance(top)["formatting"] == formatted

        # A cellzone spans the block's outer bounds and has its own HWP/HWPX record.
        apply(whole, {"fillType": "solid", "fillColor": "#99aabc", "patternType": -1}, borderScope="asOne")
        assert appearance(whole)["values"]["fillColor"] == "#99aabc"
        zipped = save("hwpx")
        with ZipFile(BytesIO(zipped)) as archive:
            root_xml = ElementTree.fromstring(archive.read("Contents/section0.xml"))
        zones = [element for element in root_xml.iter() if element.tag.rsplit("}", 1)[-1].lower() == "cellzone"]
        assert any(z.attrib.get("endRowAddr") == "1" and z.attrib.get("endColAddr") == "1" for z in zones), zones
        for file_format in ("hwp","hwpx"):
            assert saved_appearance(save(file_format), whole)["values"]["fillColor"] == "#99aabc"

        # Format only the inside of a nested table, including a merged selection.
        edit("setSelection", selection=block(c))
        inside = command("createTable", rows=2, columns=2)["selection"]["focus"]
        assert len(inside["cellPath"]) == 2
        inside_all = block(inside, cell(inside,3))
        outside_before = appearance(block(c))["values"]
        apply(inside_all, {"fillColor": "#7f22ca", "verticalAlign": 1})
        assert appearance(inside_all)["values"]["fillColor"] == "#7f22ca"
        assert appearance(block(c))["values"] == outside_before
        assert request("tableCellAppearance", target=target, selection=block(inside, c))["code"] == "invalidArgument"
        for file_format in ("hwp","hwpx"):
            assert saved_appearance(save(file_format), inside_all)["values"]["verticalAlign"] == 1

        command("editTableGrid", selection=block(a,b), action={"kind":"merge"})
        merged = appearance(block(a))
        assert merged["selectedCellCount"] == 1
        apply(block(a), {"paddingBottom": 144})
        assert appearance(block(a))["values"]["paddingBottom"] == 144
        assert appearance(block(a), all=True)["selectedCellCount"] == 3

    print("PASS native cell appearance, mixed character formatting, undo, nested ranges, HWP/HWPX")


if __name__ == "__main__":
    options = argparse.ArgumentParser()
    options.add_argument("--library", required=True)
    run(options.parse_args().library)
