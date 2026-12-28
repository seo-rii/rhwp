#!/usr/bin/env python3
"""Exercise nested cell movement, selection and paragraph commands on the C ABI."""

import argparse
from copy import deepcopy
from io import BytesIO
from pathlib import Path
import sys
from xml.etree import ElementTree as ET
from zipfile import ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "examples"))
from native_host import NativeCallError
from native_worker import NativeWorker


def call(worker, command):
    result = worker.wait(worker.submit(command))
    assert result["ok"], result
    return result


def contents(worker, target):
    snapshot = call(worker, {"op": "accessibility", "target": target,
                             "request": {"maxNodes": 128}})["snapshot"]
    assert not snapshot["truncated"], snapshot["limitations"]
    assert all(node["textComplete"] for node in snapshot["nodes"])
    return [(node["role"], node["start"], node["end"], node["text"])
            for node in snapshot["nodes"]]


def check_split_round_trips(library, worker, target, selection, expected):
    for file_format, signature in (("hwp", bytes.fromhex("d0cf11e0a1b11ae1")),
                                   ("hwpx", b"PK")):
        def save(host, current):
            prepared = call(host, {"op": "prepareSave", "target": current, "format": file_format})
            data = host.copy_buffer(prepared)
            assert data.startswith(signature) and prepared["report"]["count"] == 0, prepared
            saved = call(host, {"op": "acknowledgeSave", "documentId": current["documentId"],
                                "token": prepared["token"]})
            assert not saved["isDirty"], saved
            return data

        data = save(worker, target)
        with NativeWorker(library) as verifier:
            for pass_number in range(2):
                reopened = verifier.wait(verifier.open_bytes(data))
                assert reopened["ok"] and not reopened["info"]["isDirty"], reopened
                current = {key: reopened["info"][key] for key in target}
                assert contents(verifier, current) == expected
                if pass_number == 0:
                    call(verifier, {"op": "beginEdit", "target": current, "selection": selection})
                    data = save(verifier, current)
                    call(verifier, {"op": "closeDocument", "target": current})


def run(library):
    form = (Path(__file__).resolve().parents[3]
            / "samples/issue5599_oracle/3191107_leave_request_form.hwpx")
    with NativeWorker(library) as worker:
        opened = worker.wait(worker.open_bytes(form.read_bytes()))
        assert opened["ok"], opened
        info = opened["info"]
        target = {"documentId": info["documentId"], "revision": info["revision"]}

        def accepted(op, **payload):
            result = call(worker, {"op": op, "target": target, **payload})
            if result.get("outcome") is not None:
                target["revision"] = result["outcome"]["revision"]
            return result

        def point(paragraph, offset=0):
            return {"section": 0, "paragraph": 1, "scalarOffset": offset, "cellPath": [
                {"control": 0, "cell": 1, "paragraph": 1},
                {"control": 0, "cell": 5, "paragraph": paragraph},
            ]}

        def caret(paragraph, offset=0):
            return {"anchor": point(paragraph, offset), "focus": point(paragraph, offset)}

        original = contents(worker, target)
        accepted("beginEdit", selection=caret(0))
        accepted("replace", text="가😀나다")
        selection = {"anchor": point(0, 3), "focus": point(0, 1)}
        accepted("setSelection", selection=selection)
        revision = target["revision"]
        split = accepted("executeCommand", command={"command": "splitParagraph"})["outcome"]
        assert split["selection"] == caret(1) and split["revision"] == revision + 1, split
        assert accepted("imeContext")["context"]["text"] == "다"
        split_index, = (i for i, (_, start, _, _) in enumerate(original) if start == point(0))
        expected = original[:split_index] + [
            ("tableCellParagraph", point(0), point(0, 1), "가"),
            ("tableCellParagraph", point(1), point(1, 1), "다"),
        ] + original[split_index + 1:]
        # Compare the entire structural snapshot, including the untouched birth-date
        # cell in the next inner table, to its original paragraph addresses and text.
        assert contents(worker, target) == expected
        check_split_round_trips(library, worker, target, split["selection"], expected)

        undone = accepted("undo")["outcome"]
        assert undone["selection"] == selection, undone
        assert accepted("imeContext")["context"]["text"] == "가😀나다"
        accepted("redo")
        revision = target["revision"]
        joined = accepted("executeCommand", command={"command": "joinPreviousParagraph"})["outcome"]
        assert joined["selection"] == caret(0, 1) and joined["revision"] == revision + 1, joined
        assert accepted("imeContext")["context"]["text"] == "가다"
        capabilities = worker.host.call("capabilities")
        assert capabilities["tableCellParagraphCommands"] and capabilities["tableCellTextNavigation"]

        def command(name, **options):
            return accepted("executeCommand", command={"command": name, **options})

        accepted("replace", text="👩‍💻")
        revision = target["revision"]
        assert command("moveLeft")["outcome"]["selection"] == caret(0, 1)
        expected_emoji = {"anchor": point(0, 1), "focus": point(0, 4)}
        assert command("moveRight", extendSelection=True)["outcome"]["selection"] == expected_emoji
        assert accepted("imeContext")["context"]["selectedText"] == "👩‍💻"
        assert target["revision"] == revision

        removed = command("deleteForward")["outcome"]
        assert removed["selection"] == caret(0, 1) and removed["revision"] == revision + 1, removed
        assert accepted("imeContext")["context"]["text"] == "가다"
        assert accepted("undo")["outcome"]["selection"] == expected_emoji
        assert accepted("imeContext")["context"]["text"] == "가👩‍💻다"

        assert command("end")["outcome"]["selection"] == caret(0, 5)
        assert not command("deleteForward")["outcome"]["documentChanged"]
        assert command("home")["outcome"]["selection"] == caret(0)
        assert command("selectAll")["outcome"]["selection"] == {
            "anchor": point(0), "focus": point(0, 5),
        }
        vertical = command("moveDown", extendSelection=True, preferredX=None)
        assert vertical["outcome"]["selection"]["focus"]["cellPath"] == point(0)["cellPath"]
        assert vertical["preferredX"] >= 0 and not vertical["outcome"]["documentChanged"]

        assert capabilities["tableCellParagraphSelection"]
        accepted("setSelection", selection=caret(0, 4))
        command("splitParagraph")
        original_split = contents(worker, target)
        revision = target["revision"]
        boundary = command("moveLeft", extendSelection=True)["outcome"]
        assert boundary["selection"] == {"anchor": point(1), "focus": point(0, 4)}
        assert command("moveRight")["outcome"]["selection"] == caret(1)
        assert command("moveLeft")["outcome"]["selection"] == caret(0, 4)
        assert command("moveRight", extendSelection=True)["outcome"]["selection"] == {
            "anchor": point(0, 4), "focus": point(1),
        }
        accepted("setSelection", selection=caret(0, 1))
        extended = command("moveDown", extendSelection=True)["outcome"]["selection"]
        assert extended["anchor"] == point(0, 1)
        assert extended["focus"]["cellPath"] == point(1)["cellPath"], extended
        assert target["revision"] == revision

        reverse = {"anchor": point(1, 1), "focus": point(0, 1)}
        accepted("setSelection", selection=reverse)
        rectangles = accepted("selectionRects", selection=reverse)["rects"]
        assert len(rectangles) == 2 and all(rect["bounds"]["width"] > 0 for rect in rectangles)
        snapshot = accepted("accessibility", request={
            "geometry": True,
            "range": {"section": 0, "startParagraph": 1, "endParagraph": 2},
        })["snapshot"]
        assert snapshot["selection"] == reverse
        assert snapshot["selectionGeometry"]["rectangles"] == rectangles
        assert accepted("copySelection")["payload"] == {"plainText": "👩‍💻\n다", "html": None}
        surrounding = accepted("imeContext")["context"]
        assert surrounding["anchorScalar"] is None and surrounding["selectedText"] == "👩‍💻\n다"

        assert capabilities["multiParagraphCharacterFormatting"]
        def bold_in_range():
            return accepted("selectionFormatting", selection=reverse,
                            fontGeneration=info["fontGeneration"])["formatting"]["bold"]

        previous_bold = bold_in_range()
        bold = previous_bold != {"kind": "uniform", "value": True}
        formatted = command("formatCharacters", bold=bold)["outcome"]
        assert formatted["revision"] == revision + 1 and formatted["selection"] == reverse, formatted
        assert bold_in_range() == {"kind": "uniform", "value": bold}
        assert accepted("undo")["outcome"]["selection"] == reverse
        assert bold_in_range() == previous_bold
        revision = target["revision"]

        neighbor = point(0)
        neighbor["cellPath"][-1]["cell"] = 4
        rejected = [
            {"op": "setSelection", "selection": {"anchor": point(0), "focus": neighbor}},
            {"op": "beginComposition"},
            {"op": "imeEditContext"},
            {"op": "executeCommand", "command": {"command": "setParagraphAlignment", "alignment": "left"}},
        ]
        for operation in rejected:
            result = worker.wait(worker.submit({"target": target, **operation}))
            assert not result["ok"] and result["code"] == "unsupported", (operation, result)
        current = call(worker, {"op": "info"})["info"]
        assert current["revision"] == revision and current["selection"] == reverse
        assert contents(worker, target) == original_split

        # 고른 글 위의 Enter는 그 글을 지우고 문단을 나눈다.
        split = command("splitParagraph")["outcome"]
        assert split["revision"] == revision + 1, split
        assert contents(worker, target) == original_split[:split_index] + [
            ("tableCellParagraph", point(0), point(0, 1), "가"),
            ("tableCellParagraph", point(1), point(1), ""),
        ] + original_split[split_index + 2:]
        assert accepted("undo")["outcome"]["selection"] == reverse
        assert contents(worker, target) == original_split
        revision = target["revision"]

        cut = accepted("cutSelection")
        assert cut["payload"]["plainText"] == "👩‍💻\n다"
        assert cut["outcome"]["revision"] == revision + 1
        assert cut["outcome"]["selection"] == caret(0, 1)
        assert accepted("imeContext")["context"]["text"] == "가"
        assert accepted("undo")["outcome"]["selection"] == reverse
        assert contents(worker, target) == original_split
        assert accepted("redo")["outcome"]["selection"] == caret(0, 1)
        assert accepted("undo")["outcome"]["selection"] == reverse
        replaced = accepted("replace", text="😀")["outcome"]
        assert replaced["selection"] == caret(0, 2)
        expected = original_split[:split_index] + [
            ("tableCellParagraph", point(0), point(0, 2), "가😀"),
        ] + original_split[split_index + 2:]
        assert contents(worker, target) == expected
        check_split_round_trips(library, worker, target, replaced["selection"], expected)
        print("PASS: nested cell selection, Unicode clipboard, edit guards, undo/redo and round trips")


def insertion_form(form, protect=None):
    # The original form has one named style and fourteen real paragraph shapes.
    # Add names referring to its existing shapes so inherited, named and ambiguous
    # cases are distinguishable without rebuilding its four nested tables.
    def parse(data):
        for _, (prefix, uri) in ET.iterparse(BytesIO(data), events=("start-ns",)):
            ET.register_namespace(prefix, uri)
        return ET.fromstring(data)

    out = BytesIO()
    with ZipFile(form) as src, ZipFile(out, "w") as dst:
        for entry in src.infolist():
            data = src.read(entry)
            if entry.filename == "Contents/header.xml":
                header = parse(data)
                styles = header.find(".//{*}styles")
                for index, name, english in ((1, "셀 문단 계약", "Cell Contract"),
                                             (2, "동명 가", "Twin"), (3, "동명 나", "Twin")):
                    style = deepcopy(styles[0])
                    style.attrib.update(id=str(index), name=name, engName=english,
                                        paraPrIDRef="2", charPrIDRef="3")
                    styles.append(style)
                styles.set("itemCnt", str(len(styles)))
                data = ET.tostring(header, encoding="utf-8", xml_declaration=True)
            elif entry.filename == "Contents/section0.xml" and protect:
                section = parse(data)
                tables = section.findall(".//{*}tbl")
                table, index = (0, 1) if protect == "ancestor" else (2, 4)
                tables[table].findall("./{*}tr/{*}tc")[index].set("protect", "1")
                data = ET.tostring(section, encoding="utf-8", xml_declaration=True)
            dst.writestr(entry, data)
    return out.getvalue()


def saved_paragraph_model(data):
    """Track owner, order, style/shape, run text and embedded control ownership."""
    with ZipFile(BytesIO(data)) as package:
        section = ET.fromstring(package.read("Contents/section0.xml"))

    return section_paragraph_model(section)


def section_paragraph_model(section):
    def paragraphs(owner):
        return [(p.get("styleIDRef"), p.get("paraPrIDRef"),
                 tuple((run.get("charPrIDRef"), "".join(t.text or "" for t in run.findall("{*}t")),
                        tuple(e.tag.rsplit("}", 1)[-1] for e in run if not e.tag.endswith("}t")))
                       for run in p.findall("{*}run")))
                for p in owner.findall("{*}p")]

    model = {("body",): paragraphs(section)}
    for i, table in enumerate(section.findall(".//{*}tbl")):
        for j, cell in enumerate(table.findall("./{*}tr/{*}tc")):
            model[i, j] = paragraphs(cell.find("{*}subList"))
    return model


def assert_model(actual, expected):
    assert actual.keys() == expected.keys(), (actual.keys(), expected.keys())
    for owner in expected:
        assert actual[owner] == expected[owner], (owner, actual[owner], expected[owner])


def save_bytes(worker, target, file_format="hwpx"):
    prepared = call(worker, dict(op="prepareSave", target=target, format=file_format))
    data = worker.copy_buffer(prepared)
    assert prepared["report"]["count"] == 0, prepared
    call(worker, dict(op="cancelSave", documentId=target["documentId"], token=prepared["token"]))
    return data


def open_insertion_form(worker, form, protect=None):
    opened = worker.wait(worker.open_bytes(insertion_form(form, protect)))
    assert opened["ok"], opened
    target = {k: opened["info"][k] for k in ("documentId", "revision")}
    nodes = contents(worker, target)
    # This existing nonempty nested cell has another, differently formatted paragraph after it.
    anchor, = (dict(start, scalarOffset=1) for _, start, _, text in nodes if text == "근로시간단축")
    free_text = "육아기근로시간단축신청서" if protect == "ancestor" else "성명"
    other, = (end for _, _, end, text in nodes if text.replace(" ", "") == free_text)
    sel = {"anchor": other, "focus": other}
    call(worker, dict(op="beginEdit", target=target, selection=sel))
    return target, anchor, sel


def rejected(worker, target, expected_code, command):
    try:
        failure = worker.wait(worker.submit(dict(op="executeCommand", target=target, command=command)))
    except NativeCallError as e:
        failure = e.response
    assert not failure["ok"] and failure["code"] == expected_code, (command, failure)

def advanced(worker, target, op, **kwargs):
    outcome = call(worker, dict(op=op, target=target, **kwargs))["outcome"]
    assert outcome["documentChanged"] and outcome["historyChanged"], outcome
    assert outcome["revision"] == target["revision"] + 1, outcome
    target["revision"] = outcome["revision"]
    return outcome["selection"]


def insert_cell_paragraphs(library):
    form = Path(__file__).resolve().parents[3] / "samples/issue5599_oracle/3191107_leave_request_form.hwpx"

    with NativeWorker(library) as worker:
        caps = worker.host.call("capabilities")
        assert caps.get("insertCellParagraphs") and caps.get("nestedCellParagraphStyles")
        target, at, original_selection = open_insertion_form(worker, form)
        before = saved_paragraph_model(save_bytes(worker, target))
        old_info = call(worker, {"op": "info"})["info"]
        originals = contents(worker, target)
        key = (2, 4)
        assert len(at["cellPath"]) == 2 and len(before[key]) == 2
        assert [s for _, s, _ in before[key][0][2]] == ["근로시간단축"]
        lines = ["새 단계🌱", "", "끝🚲"]
        cmd = dict(command="insertCellParagraphs", anchor=at, paragraphs=lines)
        invalid = [dict(anchor=dict(at, scalarOffset=500)), dict(anchor=dict(at, cellPath=[])),
                   dict(anchor=dict(at, cellPath=[*at["cellPath"][:-1], dict(at["cellPath"][-1], paragraph=299)])),
                   dict(style="없는 스타일"), dict(style="tWiN"), dict(paragraphs=[]), dict(paragraphs=["A\nB"]),
                   dict(paragraphs=[""] * 129), dict(paragraphs=["x" * (128 * 1024 + 1)])]
        for patch in invalid:
            rejected(worker, target, "invalidArgument", {**cmd, **patch})
        assert call(worker, {"op": "info"})["info"] == old_info
        assert_model(saved_paragraph_model(save_bytes(worker, target)), before)

        def expected_after(style, para_shape, char_shape):
            model = deepcopy(before)
            model[key][1:1] = [(style, para_shape, ((char_shape, text, ()),)) for text in lines]
            return model

        last = deepcopy(at)
        last["cellPath"][-1]["paragraph"] += len(lines)
        last["scalarOffset"] = len(lines[-1])
        end_selection = {"anchor": last, "focus": last}
        old_style, old_para_shape, old_runs = before[key][0]
        inherited = expected_after(old_style, old_para_shape, old_runs[-1][0])
        named = expected_after("1", "2", "3")
        for request, expected in ((cmd, inherited), ({**cmd, "style": "cELL cOntract"}, named)):
            assert advanced(worker, target, "executeCommand", command=request) == end_selection
            assert_model(saved_paragraph_model(save_bytes(worker, target)), expected)
            assert advanced(worker, target, "undo") == original_selection
            assert_model(saved_paragraph_model(save_bytes(worker, target)), before)
            assert contents(worker, target) == originals
            assert advanced(worker, target, "redo") == end_selection
            assert_model(saved_paragraph_model(save_bytes(worker, target)), expected)
            if request is cmd:
                advanced(worker, target, "undo")
        nodes = contents(worker, target)
        for file_format in ("hwp", "hwpx"):
            stored = save_bytes(worker, target, file_format)
            with NativeWorker(library) as reopened:
                info = reopened.wait(reopened.open_bytes(stored))["info"]
                current = {k: info[k] for k in target}
                assert contents(reopened, current) == nodes
                restored = saved_paragraph_model(save_bytes(reopened, current))
                assert restored[key] == expected[key], file_format
                for owner in ((0, 1), (2, 3), (2, 5)):
                    assert restored[owner] == expected[owner], (file_format, owner)

        def current_style():
            query = dict(op="paragraphStyles", target=target, selection=end_selection)
            return call(worker, query)["currentStyleId"]

        assert current_style() == 1
        restyle = dict(command="applyParagraphStyle", styleId=0)
        assert advanced(worker, target, "executeCommand", command=restyle) == end_selection
        assert current_style() == 0
        changed = deepcopy(expected)
        changed[key][3] = ("0", "0", (("0", lines[-1], ()),))
        assert_model(saved_paragraph_model(save_bytes(worker, target)), changed)
        no_op = call(worker, dict(op="executeCommand", target=target, command=restyle))["outcome"]
        assert not no_op["documentChanged"] and not no_op["historyChanged"]
        assert no_op["revision"] == target["revision"]
        assert advanced(worker, target, "undo") == end_selection and current_style() == 1
        assert_model(saved_paragraph_model(save_bytes(worker, target)), expected)
        assert advanced(worker, target, "undo") == original_selection

        # The outer anchor contains the complete inner table. Inserting an empty
        # sibling must leave that control and every cell in its original host.
        outer = dict(at, cellPath=at["cellPath"][:-1], scalarOffset=0)
        outer_index = outer["cellPath"][-1]["paragraph"]
        assert any("tbl" in obj for _, _, obj in before[0, 1][outer_index][2])
        selected = advanced(worker, target, "executeCommand", command={**cmd, "anchor": outer, "paragraphs": [""]})
        assert selected["focus"]["scalarOffset"] == 0
        assert selected["focus"]["cellPath"][-1]["paragraph"] == outer_index + 1
        after = saved_paragraph_model(save_bytes(worker, target))
        new = after[0, 1].pop(outer_index + 1)
        assert not any(text or controls for _, text, controls in new[2]), new
        assert_model(after, before)
        assert advanced(worker, target, "undo") == original_selection

    for protected in ("leaf", "ancestor"):
        with NativeWorker(library) as worker:
            target, at, _ = open_insertion_form(worker, form, protected)
            old = call(worker, {"op": "info"})["info"]
            model = saved_paragraph_model(save_bytes(worker, target))
            write = dict(command="insertCellParagraphs", anchor=at, paragraphs=["보호"])
            rejected(worker, target, "unsupported", write)
            assert call(worker, {"op": "info"})["info"] == old
            selected = dict(anchor=at, focus=at)
            call(worker, dict(op="setSelection", target=target, selection=selected))
            query = worker.wait(worker.submit(dict(op="paragraphStyles", target=target, selection=selected)))
            assert not query["ok"] and query["code"] == "unsupported", query
            rejected(worker, target, "unsupported", dict(command="applyParagraphStyle", styleId=1))
            assert call(worker, {"op": "info"})["info"]["revision"] == old["revision"]
            assert_model(saved_paragraph_model(save_bytes(worker, target)), model)
    print("PASS: named/inherited nested cell paragraph insertion, exact styles, guards, one undo/redo, HWP/HWPX")


def insert_populated_cell_tables(library):
    form = Path(__file__).resolve().parents[3] / "samples/issue5599_oracle/3191107_leave_request_form.hwpx"

    def verify_insertion(data, anchor, expected_cells, expected_model):
        with ZipFile(BytesIO(data)) as package:
            root = ET.fromstring(package.read("Contents/section0.xml"))
        paragraph = root.findall("{*}p")[anchor["paragraph"]]
        for entry in anchor["cellPath"]:
            # In this fixture and in every table we create, the directly owned table is control 0.
            assert entry["control"] == 0
            table, = paragraph.findall("./{*}run/{*}tbl")
            cell = table.findall("./{*}tr/{*}tc")[entry["cell"]]
            owner = cell.find("{*}subList")
            paragraph = owner.findall("{*}p")[entry["paragraph"]]
        added = owner.findall("{*}p")[anchor["cellPath"][-1]["paragraph"] + 1]
        table, = added.findall("./{*}run/{*}tbl")
        assert (table.get("rowCnt"), table.get("colCnt")) == ("2", "2")
        values = ["".join(n.text or "" for n in cell.iterfind("./{*}subList/{*}p/{*}run/{*}t"))
                  for cell in table.findall("./{*}tr/{*}tc")]
        assert values == expected_cells, values
        # Removing the single new paragraph from the XML must give back the entire original
        # paragraph/control/style model, including the empty anchor and all other table cells.
        owner.remove(added)
        assert_model(section_paragraph_model(root), expected_model)

    def serialized_model(library, worker, target, file_format):
        data = save_bytes(worker, target, file_format)
        with NativeWorker(library) as reader:
            info = reader.wait(reader.open_bytes(data))["info"]
            return saved_paragraph_model(save_bytes(reader, {k: info[k] for k in target}))

    def first_cell(anchor):
        position = deepcopy(anchor)
        position["scalarOffset"] = 0
        position["cellPath"][-1]["paragraph"] += 1
        position["cellPath"].append(dict(control=0, cell=0, paragraph=0))
        return position

    values = ["확인🌱", "", "이웃", "마지막"]
    deeper = ["", "빈 셀 아래", "깊은 칸🦊", "끝"]
    with NativeWorker(library) as worker:
        assert worker.host.call("capabilities").get("insertTableAtCell")
        target, at, original_selection = open_insertion_form(worker, form)
        before = saved_paragraph_model(save_bytes(worker, target))
        before_info = call(worker, {"op": "info"})["info"]
        request = dict(command="createPopulatedTable", placement="afterCell", anchor=at, columns=2, cells=values)
        for bad in (dict(placement="after"), dict(anchor=None), dict(anchor=dict(at, cellPath=[])),
                    dict(anchor=dict(at, scalarOffset=800)), dict(columns=3), dict(cells=values[:-1] + ["bad\nline"])):
            rejected(worker, target, "invalidArgument", {**request, **bad})
        rejected(worker, dict(target, revision=target["revision"] + 1), "staleRevision", request)
        assert call(worker, {"op": "info"})["info"] == before_info
        assert_model(saved_paragraph_model(save_bytes(worker, target)), before)

        first = first_cell(at)
        selection = {"anchor": first, "focus": first}
        assert advanced(worker, target, "executeCommand", command=request) == selection
        verify_insertion(save_bytes(worker, target), at, values, before)
        middle = saved_paragraph_model(save_bytes(worker, target))
        empty = deepcopy(first)
        empty["cellPath"][-1]["cell"] = 1  # An empty, non-first cell in the newly created table.
        assert any(start == empty and not text for _, start, _, text in contents(worker, target))
        normalized = {fmt: serialized_model(library, worker, target, fmt) for fmt in ("hwp", "hwpx")}
        inner_request = {**request, "anchor": empty, "cells": deeper}
        deepest = first_cell(empty)
        deep_selection = {"anchor": deepest, "focus": deepest}
        assert advanced(worker, target, "executeCommand", command=inner_request) == deep_selection
        verify_insertion(save_bytes(worker, target), empty, deeper, middle)
        nodes = contents(worker, target)
        for fmt, expected in normalized.items():
            data = save_bytes(worker, target, fmt)
            with NativeWorker(library) as reader:
                info = reader.wait(reader.open_bytes(data))["info"]
                current = {k: info[k] for k in target}
                assert contents(reader, current) == nodes, fmt
                verify_insertion(save_bytes(reader, current), empty, deeper, expected)

        assert advanced(worker, target, "undo") == selection
        assert_model(saved_paragraph_model(save_bytes(worker, target)), middle)
        assert advanced(worker, target, "redo") == deep_selection
        verify_insertion(save_bytes(worker, target), empty, deeper, middle)
        assert advanced(worker, target, "undo") == selection
        assert advanced(worker, target, "undo") == original_selection
        assert_model(saved_paragraph_model(save_bytes(worker, target)), before)

    for protected in ("leaf", "ancestor"):
        with NativeWorker(library) as worker:
            target, anchor, _ = open_insertion_form(worker, form, protected)
            before = saved_paragraph_model(save_bytes(worker, target))
            info = call(worker, {"op": "info"})["info"]
            rejected(worker, target, "unsupported", {**request, "anchor": anchor})
            assert call(worker, {"op": "info"})["info"] == info
            assert_model(saved_paragraph_model(save_bytes(worker, target)), before)
    print("PASS: populated tables after nested and empty cell paragraphs, guards, single undo, HWP/HWPX")


def inspect_paragraph_styles(library):
    form = Path(__file__).resolve().parents[3] / "samples/issue5599_oracle/3191107_leave_request_form.hwpx"
    with NativeWorker(library) as writer:
        assert writer.host.call("capabilities").get("agentParagraphStyles")
        target, at, elsewhere = open_insertion_form(writer, form)
        edit = call(writer, dict(op="executeCommand", target=target, command=dict(
            command="insertCellParagraphs", anchor=at, paragraphs=["주소로 읽는 서식"], style="셀 문단 계약")))["outcome"]
        target["revision"] = edit["revision"]
        styled = edit["selection"]["focus"]
        stored = save_bytes(writer, target)

    with NativeWorker(library) as reader:
        opened = reader.wait(reader.open_bytes(stored))["info"]
        target = {k: opened[k] for k in ("documentId", "revision")}

        def inspect(position):
            query = dict(kind="paragraphStyles", position=position)
            reply = call(reader, dict(op="agentInspect", target=target, query=query))
            assert reply["kind"] == "agentInspection" and reply["target"] == target
            return reply["data"]

        for editing in (False, True):
            if editing:
                call(reader, dict(op="beginEdit", target=target, selection=elsewhere))
            state = call(reader, {"op": "info"})["info"]
            assert state["editing"] == editing
            here = inspect(styled)
            other = inspect(elsewhere["focus"])
            assert here["currentStyleId"] == 1 and other["currentStyleId"] == 0
            assert here["styles"] == other["styles"] and {"id": 1, "name": "셀 문단 계약"} in here["styles"]
            failures = [(target["revision"] + 1, styled, "staleRevision"),
                        (target["revision"], dict(styled, scalarOffset=900), "invalidArgument")]
            for revision, position, code in failures:
                request = dict(op="agentInspect", target=dict(target, revision=revision),
                               query=dict(kind="paragraphStyles", position=position))
                failed = reader.wait(reader.submit(request))
                assert not failed["ok"] and failed["code"] == code, failed
            assert call(reader, {"op": "info"})["info"] == state
    print("PASS: read-only addressed style catalogs with and without a live selection")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--library", required=True)
    library = parser.parse_args().library
    run(library)
    insert_cell_paragraphs(library)
    insert_populated_cell_tables(library)
    inspect_paragraph_styles(library)
