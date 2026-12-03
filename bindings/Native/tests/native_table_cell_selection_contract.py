#!/usr/bin/env python3
"""Verify cell selection and transactional grid edits through the Native ABIs."""

import argparse
from collections import Counter
from io import BytesIO
from pathlib import Path
from xml.dom import minidom
from xml.etree import ElementTree as ET
from zipfile import ZipFile

from native_equation_contract import NativeWorker, caret, point
from native_cell_paragraph_commands_contract import open_insertion_form, save_bytes


NESTED_FORM = (
    Path(__file__).resolve().parents[3]
    / "samples/issue5599_oracle/3191107_leave_request_form.hwpx"
)


def center(bounds):
    return {"x": bounds["x"] + bounds["width"] / 2, "y": bounds["y"] + bounds["height"] / 2}


def merged_fixture(data):
    """Install two successive merges whose spans enlarge a rectangle on different axes."""
    output = BytesIO()
    with ZipFile(BytesIO(data)) as source, ZipFile(output, "w") as result:
        for entry in source.infolist():
            contents = source.read(entry)
            if entry.filename == "Contents/section0.xml":
                section = minidom.parseString(contents)
                table, = section.getElementsByTagName("hp:tbl")
                cells = {}
                for cell in table.getElementsByTagName("hp:tc"):
                    address, = cell.getElementsByTagName("hp:cellAddr")
                    cells[int(address.getAttribute("rowAddr")), int(address.getAttribute("colAddr"))] = cell
                for first, second, span_attribute, size_attribute in (
                    ((0, 1), (0, 2), "colSpan", "width"),
                    ((1, 2), (2, 2), "rowSpan", "height"),
                ):
                    cell, removed = cells[first], cells[second]
                    span, = cell.getElementsByTagName("hp:cellSpan")
                    size, = cell.getElementsByTagName("hp:cellSz")
                    removed_size, = removed.getElementsByTagName("hp:cellSz")
                    span.setAttribute(span_attribute, "2")
                    size.setAttribute(size_attribute, str(
                        int(size.getAttribute(size_attribute)) + int(removed_size.getAttribute(size_attribute))
                    ))
                    removed.parentNode.removeChild(removed)
                contents = section.toxml(encoding="UTF-8")
            result.writestr(entry, contents)
    return output.getvalue()


def table_cells(data):
    """Compare each table independently, including paint, paragraph style and text of its own cells."""
    with ZipFile(BytesIO(data)) as archive:
        root = ET.fromstring(archive.read("Contents/section0.xml"))
    tables = []
    for table in root.findall(".//{*}tbl"):
        cells = []
        for cell in table.findall("./{*}tr/{*}tc"):
            paragraphs = []
            for paragraph in cell.findall("./{*}subList/{*}p"):
                runs = tuple((r.get("charPrIDRef"), tuple(t.text or "" for t in r.findall("{*}t")))
                             for r in paragraph.findall("{*}run"))
                paragraphs.append((paragraph.get("paraPrIDRef"), paragraph.get("styleIDRef"), runs))
            cells.append((cell.get("borderFillIDRef"), tuple(paragraphs)))
        tables.append((table.get("rowCnt"), table.get("colCnt"), tuple(cells)))
    return tables


def verify(library, nested_fixture):
    with NativeWorker(library) as worker:
        def send(**command):
            return worker.wait(worker.submit(command))

        def accepted(**command):
            result = send(**command)
            assert result["ok"], result
            return result

        def make_target(info):
            return {key: info[key] for key in ("documentId", "revision")}

        def query(**arguments):
            return send(**{
                "op": "tableCellSelection", "target": target, "page": 0,
                "fontGeneration": font_generation, **arguments,
            })

        def select(**arguments):
            reply = query(**arguments)
            assert reply["ok"] and reply["kind"] == "tableCellSelection", reply
            assert (reply["target"], reply["page"], reply["fontGeneration"]) == (target, 0, font_generation)
            return reply["selection"]

        def cell(template, index):
            return {**template, "scalarOffset": 0, "cellPath": [
                *template["cellPath"][:-1], {**template["cellPath"][-1], "cell": index, "paragraph": 0}
            ]}

        capabilities = worker.host.call("capabilities")
        assert capabilities["tableCellSelection"] is True
        assert capabilities["tableCellGridRange"] is True
        assert capabilities["tableCellSelectionSummary"] is True
        assert capabilities["tableBorderHitTest"] is True
        assert capabilities["tableGridEditing"] is True
        assert capabilities["nestedTableGridEditing"] is True
        info = accepted(op="new")["info"]
        target = make_target(info)
        font_generation = info["fontGeneration"]
        assert select(point={"x": 0, "y": 0}) is None
        accepted(op="beginEdit", target=target, selection=caret(0))
        created = accepted(op="executeCommand", target=target,
                           command={"command": "createTable", "rows": 3, "columns": 3})["outcome"]
        target["revision"] = created["revision"]
        anchor = created["selection"]["focus"]
        before = accepted(op="info")["info"]
        first = select(anchor=anchor)
        assert first["focus"] == anchor
        assert first["gridEditable"] and not first["focusMerged"]
        assert (first["rowCount"], first["columnCount"], first["selectedCellCount"]) == (3, 3, 1)
        bounds, = first["bounds"]
        assert bounds["width"] > 0 and bounds["height"] > 0
        assert select(point=center(bounds)) == first
        across = select(anchor=anchor, movement="right", extend=True)
        assert across["anchor"] == anchor and across["focus"] == cell(anchor, 1)
        assert across["selectedCellCount"] == len(across["bounds"]) == 2
        down = select(anchor=anchor, focus=across["focus"], movement="down", extend=True)
        assert down["focus"] == cell(anchor, 4) and down["selectedCellCount"] == len(down["bounds"]) == 4
        focused = select(anchor=anchor, focus=down["focus"], movement="down")
        assert focused["anchor"] == focused["focus"] == cell(anchor, 7)
        assert focused["selectedCellCount"] == len(focused["bounds"]) == 1
        dragged = select(anchor=anchor, point=center(focused["bounds"][0]))
        assert dragged["focus"] == cell(anchor, 7) and dragged["selectedCellCount"] == 6
        assert select(anchor=anchor, focus=anchor, movement="up") == first
        assert select(anchor=anchor, point={"x": 0, "y": 0}) is None
        whole = select(anchor=anchor, all=True)
        assert whole["selectedCellCount"] == len(whole["bounds"]) == 9
        assert whole["anchor"] == anchor and whole["focus"] == cell(anchor, 8)
        outer = accepted(op="tableObject", target=target, position=anchor, page=0)["table"]["bounds"]
        middle_x = outer["x"] + outer["width"] / 2
        middle_y = outer["y"] + outer["height"] / 2
        for x, y in (
            (middle_x, outer["y"] - 1),
            (middle_x, outer["y"] + outer["height"] + 1),
            (outer["x"] - 1, middle_y),
            (outer["x"] + outer["width"] + 1, middle_y),
        ):
            hit = select(point={"x": x, "y": y}, outerBorderTolerance=4)
            assert hit["focus"]["cellPath"][-1]["control"] == anchor["cellPath"][-1]["control"], hit
            assert hit["bounds"] == [outer]
        assert select(point=center(outer), outerBorderTolerance=4) is None
        assert query(point=center(outer), outerBorderTolerance=100)["code"] == "invalidArgument"
        assert query(anchor=anchor, target={**target, "revision": target["revision"] - 1})["code"] == "staleRevision"
        for invalid in (
            dict(anchor=anchor, page=1),
            dict(anchor=anchor, fontGeneration=font_generation + 1),
            dict(anchor=point(0)),
            dict(anchor=anchor, focus=point(0)),
            dict(anchor=cell(anchor, 999)),
        ):
            assert query(**invalid)["code"] == "invalidArgument", invalid
        assert accepted(op="info")["info"] == before

        save = accepted(op="prepareSave", target=target, format="hwpx")
        generated = worker.copy_buffer(save)
        accepted(op="cancelSave", documentId=target["documentId"], token=save["token"])
        merged = merged_fixture(generated)
        info = worker.wait(worker.open_bytes(merged, replace=target))["info"]
        target = make_target(info)
        font_generation = info["fontGeneration"]
        merged_range = select(anchor=anchor, focus=cell(anchor, 3))
        assert merged_range["selectedCellCount"] == len(merged_range["bounds"]) == 7
        requested_grid = {"startRow": 0, "startColumn": 0, "endRow": 1, "endColumn": 1}
        expanded_grid = {**requested_grid, "endRow": 2, "endColumn": 2}
        assert merged_range["gridRange"] == expanded_grid
        assert select(anchor=anchor, gridRange=requested_grid) == merged_range
        summary = select(anchor=anchor, gridRange=requested_grid, summaryOnly=True)
        assert summary == {**merged_range, "bounds": [], "cellIndices": []}
        assert select(anchor=anchor, gridRange=requested_grid, summaryOnly=False) == merged_range
        assert select(anchor=anchor, cells=[6, 0, 6])["cellIndices"] == [0, 6]
        appearance = accepted(op="tableCellAppearance", target=target,
                              selection={key: summary[key] for key in ("anchor", "focus")})
        assert appearance["appearance"]["selectedCellCount"] == summary["selectedCellCount"]
        before_summary = accepted(op="info")["info"]
        summary_fields = dict(anchor=anchor, gridRange=requested_grid, summaryOnly=True)
        for invalid in (
            dict(anchor=None),
            dict(gridRange=None),
            dict(focus=anchor),
            dict(point={"x": 0, "y": 0}),
            dict(movement="left"),
            dict(all=True),
            dict(extend=True),
            dict(cells=[0]),
            dict(outerBorderTolerance=1),
            dict(page=1),
            dict(fontGeneration=font_generation + 1),
            dict(gridRange={**requested_grid, "endRow": 3}),
            dict(gridRange={**requested_grid, "startColumn": 2}),
        ):
            reply = query(**(summary_fields | invalid))
            assert reply["code"] == "invalidArgument", reply
        stale = query(**summary_fields, target={**target, "revision": target["revision"] + 1})
        assert stale["code"] == "staleRevision", stale
        assert accepted(op="info")["info"] == before_summary
        assert select(anchor=cell(anchor, 1), movement="right")["focus"] == cell(anchor, 1)
        second_row = select(anchor=cell(anchor, 1), movement="down")
        assert second_row["focus"] == cell(anchor, 3)

        handle = worker.host.open_bytes(merged)
        try:
            receipt = worker.host.request(handle, op="info")
            direct = worker.host.request(
                handle, op="tableCellSelection", expectedRevision=receipt["revision"],
                fontGeneration=receipt["fontGeneration"], page=0, anchor=anchor, focus=cell(anchor, 3)
            )
            assert direct["selection"] == merged_range
            direct_summary = worker.host.request(
                handle, op="tableCellSelection", expectedRevision=receipt["revision"],
                fontGeneration=receipt["fontGeneration"], page=0, **summary_fields,
            )
            assert direct_summary["selection"] == summary
            assert worker.host.request(handle, op="info") == receipt
        finally:
            worker.host.call("close", handle)

        info = worker.wait(worker.open_bytes(generated, replace=target))["info"]
        target = make_target(info)
        font_generation = info["fontGeneration"]
        accepted(op="beginEdit", target=target, selection={"anchor": anchor, "focus": anchor})

        def grid(command, **action):
            selection = {"anchor": action.pop("anchor", anchor), "focus": action.pop("focus", anchor)}
            outcome = accepted(op="executeCommand", target=target, command={
                "command": "editTableGrid", "selection": selection, "all": action.pop("all", False),
                "action": {"kind": command, **action},
            })["outcome"]
            assert outcome["documentChanged"] and outcome["historyChanged"]
            target["revision"] = outcome["revision"]
            return outcome["selection"]["focus"]

        merged_focus = grid("merge", anchor=cell(anchor, 4))
        assert merged_focus == anchor
        assert select(anchor=anchor)["focusMerged"]
        assert select(anchor=anchor, all=True)["selectedCellCount"] == 6
        outcome = accepted(op="undo", target=target)["outcome"]
        target["revision"] = outcome["revision"]
        assert select(anchor=anchor, all=True)["selectedCellCount"] == 9
        outcome = accepted(op="redo", target=target)["outcome"]
        target["revision"] = outcome["revision"]
        assert select(anchor=anchor, all=True)["selectedCellCount"] == 6

        stale = send(op="executeCommand", target={**target, "revision": target["revision"] - 1}, command={
            "command": "editTableGrid", "selection": {"anchor": anchor, "focus": anchor},
            "action": {"kind": "unmerge"},
        })
        assert stale["code"] == "staleRevision", stale
        grid("unmerge")
        assert select(anchor=anchor, all=True)["selectedCellCount"] == 9

        focus = grid("split", focus=cell(anchor, 1), rows=1, columns=2, equalRowHeight=True, mergeFirst=False)
        split = select(anchor=focus, all=True)
        assert split["selectedCellCount"] == 11
        focus = grid("insertRowAbove", anchor=focus, focus=focus)
        assert select(anchor=focus)["rowCount"] == split["rowCount"] + 1
        focus = grid("deleteRow", anchor=anchor, focus=anchor)
        assert select(anchor=focus)["rowCount"] == split["rowCount"]
        focus = grid("insertColumnLeft", anchor=focus, focus=focus)
        assert select(anchor=focus)["columnCount"] == split["columnCount"] + 1
        focus = grid("deleteColumn", anchor=anchor, focus=anchor)
        assert select(anchor=focus)["columnCount"] == split["columnCount"]

        info = worker.wait(worker.open_bytes(nested_fixture.read_bytes(), replace=target))["info"]
        target = make_target(info)
        font_generation = info["fontGeneration"]
        labels = accepted(op="accessibility", target=target, request={})["snapshot"]["nodes"]
        first_label, second_label = (
            node["start"] for node in labels
            if node["text"] == "생년월일" and len(node["start"]["cellPath"]) == 2
        )
        nested = select(anchor=first_label)
        nested_summary = select(anchor=first_label, gridRange=nested["gridRange"], summaryOnly=True)
        assert nested_summary["selectedCellCount"] == nested["selectedCellCount"]
        assert nested_summary["anchor"]["cellPath"][:-1] == first_label["cellPath"][:-1]
        nested_center = center(nested["bounds"][0])
        assert select(point=nested_center)["focus"] == first_label
        assert select(anchor=first_label, point=nested_center) == nested
        assert query(anchor=first_label, focus=second_label)["code"] == "invalidArgument"
        second_center = center(select(anchor=second_label)["bounds"][0])
        assert select(anchor=first_label, point=second_center) is None

        assert nested["gridEditable"], nested
        accepted(op="beginEdit", target=target, selection={"anchor": first_label, "focus": first_label})
        original = nested["rowCount"], nested["columnCount"]
        original_cells = table_cells(save_bytes(worker, target))
        sibling = select(anchor=second_label)
        outer_point = {**first_label, "scalarOffset": 0, "cellPath": first_label["cellPath"][:-1]}
        outer = select(anchor=outer_point)

        def same_dimensions(position, expected):
            value = select(anchor=position)
            assert (value["rowCount"], value["columnCount"]) == expected, (value, expected)

        def untouched():
            for pos, sample in [(outer_point, outer), (second_label, sibling)]:
                same_dimensions(pos, (sample["rowCount"], sample["columnCount"]))

        def unwind():
            target["revision"] = accepted(op="undo", target=target)["outcome"]["revision"]
            same_dimensions(first_label, original)
            untouched()

        for action, expected in (("insertRowAbove", (original[0] + 1, original[1])),
                                 ("insertColumnLeft", (original[0], original[1] + 1))):
            inside = grid(action, anchor=first_label, focus=first_label)
            assert inside["cellPath"][:-1] == first_label["cellPath"][:-1]
            same_dimensions(inside, expected)
            untouched()
            result_cells = table_cells(save_bytes(worker, target))
            assert len(result_cells) == len(original_cells)
            changed = [(before, after) for before, after in zip(original_cells, result_cells) if before != after]
            assert len(changed) == 1, "another table or its containing paragraph changed"
            before, after = changed[0]
            assert not (Counter(before[2]) - Counter(after[2])), "a surviving cell lost its paint, style or text"
            for fmt in ("hwp", "hwpx"):
                data = save_bytes(worker, target, fmt)
                with NativeWorker(library) as reopened:
                    ri = reopened.wait(reopened.open_bytes(data))["info"]
                    rt = make_target(ri)
                    for pos, dims in ((inside, expected), (second_label, (sibling["rowCount"], sibling["columnCount"])),
                                      (outer_point, (outer["rowCount"], outer["columnCount"]))):
                        check = reopened.wait(reopened.submit(dict(op="tableCellSelection", target=rt, page=0,
                            fontGeneration=ri["fontGeneration"], anchor=pos)))
                        assert check["ok"], check
                        sel = check["selection"]
                        assert (sel["rowCount"], sel["columnCount"]) == dims, (fmt, sel, dims)
            unwind()

        # Reuse a real, adjacent inside-table cell returned by the editor, without assuming
        # that the surrounding form has an unmerged neighbour at a particular cell index.
        right = select(anchor=first_label, movement="right")["focus"]
        if right == first_label:
            right = select(anchor=first_label, movement="down")["focus"]
        assert right != first_label
        merged = grid("merge", anchor=first_label, focus=right)
        assert select(anchor=merged)["focusMerged"]
        untouched()
        grid("unmerge", anchor=merged, focus=merged)
        untouched()
        unwind()
        unwind()

    for level in ("ancestor", "leaf"):
        with NativeWorker(library) as guarded:
            ref, inner, _ = open_insertion_form(guarded, nested_fixture, level)
            before = guarded.wait(guarded.submit({"op": "info"}))["info"]
            query_fields = dict(op="tableCellSelection", target=ref, page=0, anchor=inner,
                                fontGeneration=before["fontGeneration"])
            cell_reply = guarded.wait(guarded.submit(query_fields))
            assert cell_reply["ok"], cell_reply
            cell_selection = cell_reply["selection"]
            summary_reply = guarded.wait(guarded.submit({
                **query_fields, "gridRange": cell_selection["gridRange"], "summaryOnly": True,
            }))
            assert summary_reply["ok"], summary_reply
            summary = summary_reply["selection"]
            assert not summary["gridEditable"], summary
            request = {"op": "executeCommand", "target": ref, "command": {"command": "editTableGrid",
                       "selection": {key: summary[key] for key in ("anchor", "focus")},
                       "all": False, "action": {"kind": "deleteRow"}}}
            rejected = guarded.wait(guarded.submit(request))
            assert not rejected["ok"] and rejected["code"] == "unsupported", rejected
            assert guarded.wait(guarded.submit({"op": "info"}))["info"] == before

    print("PASS: Native cell blocks, padding hits, grid edits, history, nested identity, and stale stamps")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--library", required=True)
    parser.add_argument("--nested-fixture", type=Path, default=NESTED_FORM)
    options = parser.parse_args()
    verify(options.library, options.nested_fixture)
