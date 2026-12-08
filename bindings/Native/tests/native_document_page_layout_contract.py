#!/usr/bin/env python3
"""Verify all-section paper, border and column edits against a real two-section HWPX."""
import argparse
from pathlib import Path

from native_equation_contract import NativeWorker


def run(library):
    fixture = Path(__file__).resolve().parents[3] / "tests/fixtures/page_number_position/hancom-page-number-sections.hwpx"
    with NativeWorker(library) as worker:
        assert worker.host.call("capabilities")["documentPageLayout"]
        info = worker.wait(worker.open_bytes(fixture.read_bytes()))["info"]
        target = {key: info[key] for key in ("documentId", "revision")}

        def call(op, **args):
            command = {"op": op, **args}
            if op not in ("info", "cancelSave"):
                command["target"] = target
            return worker.wait(worker.submit(command))

        def ok(op, **args):
            result = call(op, **args)
            assert result["ok"], result
            return result

        def edit(op, **args):
            outcome = ok(op, **args)["outcome"]
            target["revision"] = outcome["revision"]
            return outcome

        def layout(change):
            return edit("executeCommand", command={"command": "setDocumentPageLayout", "change": change})

        def setups():
            return [ok("pageSetup", section=section)["pageSetup"] for section in (0, 1)]

        def borders():
            pages = {}
            count = ok("info")["info"]["pageCount"]
            for index in range(count):
                current = ok("pageBorderFill", page=index)["borderFill"]
                pages.setdefault(current["section"], current["properties"])
            return [pages[section] for section in (0, 1)]

        first, second = setups()
        caret = first["startPosition"]
        ok("beginEdit", selection={"anchor": caret, "focus": caret})
        # Use two different source widths, margins and fills. Each section needs its own base.
        for index, section in enumerate((first, second)):
            settings = dict(section["settings"], width=64000 - 20000 * index, landscape=False,
                            marginLeft=2300 + 900 * index, marginRight=2400)
            edit("executeCommand", command={"command": "setPageSetup", "section": index, "settings": settings})
            edit("executeCommand", command={"command": "setPageBorderFill", "section": index,
                     "properties": {"fillType": "solid", "fillColor": ["#aceace", "#cdefab"][index], "spacingLeft": 100 + index}})
        old_paper = [s["settings"] for s in setups()]
        old_borders = borders()
        def sparse_paper(**values):
            return {"kind": "paper", "settings": values, "minimumBody": 1000}
        failed = call("executeCommand", command={"command": "setDocumentPageLayout", "change": sparse_paper(marginLeft=42000)})
        assert failed.get("code") == "invalidArgument", failed
        assert [s["settings"] for s in setups()] == old_paper and ok("info")["info"]["revision"] == target["revision"]
        paper = sparse_paper(marginTop=3200)
        assert layout(paper)["historyChanged"] and not layout(paper)["documentChanged"]
        assert [s["settings"] for s in setups()] == [dict(s, marginTop=3200) for s in old_paper]
        edit("undo")
        assert [s["settings"] for s in setups()] == old_paper

        previous_columns = [s["columns"] for s in setups()]
        columns = {"kind": "columns", "columns": {"count": 2, "kind": 0, "sameWidth": True, "gap": 1200}}
        assert layout(columns)["historyChanged"] and not layout(columns)["documentChanged"]
        assert [s["columns"] for s in setups()] == [columns["columns"]] * 2
        edit("undo")
        assert [s["columns"] for s in setups()] == previous_columns

        edges = {"type": 2, "width": 6, "color": "#123456"}
        border = {"kind": "borderFill", "properties": {key: edges for key in ("borderLeft", "borderRight", "borderTop", "borderBottom")}}
        assert layout(border)["historyChanged"] and not layout(border)["documentChanged"]
        changed = borders()
        for index, props in enumerate(changed):
            assert all(props[k] == edges for k in border["properties"])
            assert props["fillColor"] == old_borders[index]["fillColor"] and props["spacingLeft"] == 100 + index
        edit("undo")
        assert borders() == old_borders
        edit("redo")
        for fmt in ("hwp", "hwpx"):
            saved = ok("prepareSave", format=fmt)
            blob = worker.copy_buffer(saved)
            ok("cancelSave", documentId=target["documentId"], token=saved["token"])
            with NativeWorker(library) as other:
                info2 = other.wait(other.open_bytes(blob))["info"]
                address = {k: info2[k] for k in target}
                seen = {}
                for page in range(info2["pageCount"]):
                    data = other.wait(other.submit({"op": "pageBorderFill", "page": page, "target": address}))["borderFill"]
                    seen.setdefault(data["section"], data["properties"])
                assert all(seen[i]["borderLeft"] == edges and seen[i]["fillColor"] == old_borders[i]["fillColor"] for i in (0, 1)), fmt
    print("PASS two-section atomic paper, border and column edits, independent settings, no-op, rollback, undo/redo and HWP/HWPX")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--library", required=True)
    run(parser.parse_args().library)
