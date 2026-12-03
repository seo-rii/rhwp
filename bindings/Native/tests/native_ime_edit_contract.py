#!/usr/bin/env python3
"""Actual worker ABI: atomic UTF-16 edits reject stale/surrogate deltas."""
import argparse
import io
import zipfile
from contextlib import contextmanager
from pathlib import Path
import sys
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "examples"))
from native_worker import NativeWorker


def run(worker, command):
    result = worker.wait(worker.submit(command))
    assert result["ok"], result
    return result


def target(info):
    return {name: info[name] for name in ("documentId", "revision")}


def context(worker, current):
    return run(worker, {"op": "imeEditContext", "target": current})["context"]


@contextmanager
def presentation_snapshot(worker, info):
    stamp = {name: info[name] for name in ("documentId", "revision", "fontGeneration")}
    stamp.update(viewGeneration=1, deviceGeneration=1, deviceScale=1.0)
    worker.host.host_request(op="presentationConfigure", worker=worker.worker, stamp=stamp)
    snapshot = run(worker, {"op": "exportRenderSnapshot", "target": target(info),
        "fontGeneration": info["fontGeneration"], "page": 0, "profile": "screen"})["snapshot"]
    try:
        yield snapshot
    finally:
        worker.host.presentation_request(op="snapshotRelease", snapshot=snapshot)


def check_live_preedit(worker, current):
    def edit(op, **arguments):
        outcome = run(worker, {"op": op, "target": current, **arguments})["outcome"]
        current["revision"] = outcome["revision"]
        return outcome

    def selection(a, b):
        def at(offset):
            return {"section": 0, "paragraph": 0, "scalarOffset": offset, "cellPath": []}
        return {"anchor": at(a), "focus": at(b)}

    def saved_styles_and_body():
        prepared = run(worker, {"op": "prepareSave", "format": "hwpx", "target": current})
        data = worker.copy_buffer(prepared)
        run(worker, {"op": "cancelSave", "documentId": current["documentId"],
                     "token": prepared["token"]})
        with zipfile.ZipFile(io.BytesIO(data)) as archive:
            return archive.read("Contents/header.xml"), archive.read("Contents/section0.xml")

    caret = selection(2, 2)  # after the non-BMP character in 가😀나
    edit("setSelection", selection=caret)
    original = saved_styles_and_body()
    # A single direct insertion is the reference for the committed character and its style.
    edit("executeCommand", command={"command": "formatCharacters", "textColor": "#9a2255", "bold": True})
    edit("replace", text="한")
    reference = saved_styles_and_body()
    assert edit("undo")["selection"] == caret
    assert saved_styles_and_body() == original
    edit("executeCommand", command={"command": "formatCharacters", "textColor": "#9a2255", "bold": True})

    composition = edit("beginComposition")["compositionId"]
    for text in ("ㅎ", "하"):
        updated = edit("updateComposition", compositionId=composition, text=text)
        assert updated["documentChanged"] and not updated["historyChanged"]
        assert updated["selection"] == selection(3, 3)
    expected = context(worker, current)
    assert expected["preedit"] == {"start": 3, "end": 4}
    # A selection-only update inside the live syllable must keep the revision.
    state = edit("applyImeEdit", expected=expected, edit={"kind": "continue",
                 "replacement": {"range": expected["preedit"], "text": "하"},
                 "selection": {"anchor": 4, "focus": 3}})
    assert not state["documentChanged"] and state["selection"] == selection(3, 2)
    expected = context(worker, current)
    state = edit("applyImeEdit", expected=expected, edit={"kind": "continue",
                 "replacement": {"range": expected["preedit"], "text": "한"},
                 "selection": {"anchor": 4, "focus": 4}})
    assert state["documentChanged"] and not state["historyChanged"]
    assert state["selection"] == selection(3, 3)
    assert edit("commitComposition", compositionId=composition)["historyChanged"]
    assert context(worker, current)["context"]["text"] == "가😀한나"
    assert saved_styles_and_body() == reference
    assert edit("undo")["selection"] == caret
    assert saved_styles_and_body() == original
    assert edit("redo")["selection"] == selection(3, 3)
    assert saved_styles_and_body() == reference

    # A reversed selection spans original mixed formatting and a surrogate pair.
    selected = selection(3, 1)
    edit("setSelection", selection=selected)
    composition = edit("beginComposition")["compositionId"]
    for text in ("ㅎ", "하", "😀한"):
        edit("updateComposition", compositionId=composition, text=text)
    assert not edit("cancelComposition", compositionId=composition)["documentChanged"]
    assert context(worker, current)["selection"] == selected
    assert saved_styles_and_body() == reference

    composition = edit("beginComposition")["compositionId"]
    assert not edit("cancelComposition", compositionId=composition)["documentChanged"]
    assert saved_styles_and_body() == reference


def check_structured_input(library, cell):
    with NativeWorker(library) as worker:
        current = target(run(worker, {"op": "new", "replace": None})["info"])

        def call(op, **fields):
            response = run(worker, {"op": op, "target": current, **fields})
            if "outcome" in response:
                current["revision"] = response["outcome"]["revision"]
            return response

        def edit(text, start=0, end=0, **fields):
            return call("applyImeEdit", expected=context(worker, current), edit={
                "kind": "commit", "replacement": {"range": {"start": start, "end": end},
                                                  "text": text}, **fields})["outcome"]

        point = {"section": 0, "paragraph": 0, "cellPath": [], "scalarOffset": 0}
        call("beginEdit", selection={"anchor": point, "focus": point})
        if cell:
            call("executeCommand", command={"command": "createTable", "rows": 1, "columns": 1})
        call("replace", text="가😀나")
        original = context(worker, current)
        before = current["revision"]
        # Replace a supplementary character, leave the suffix intact, and start
        # a fresh composition on the last line in the same platform delta.
        value = edit("한\r\n탭\t끝\u2028\n", 1, 3, preedit={
            "replacement": {"range": {"start": 9, "end": 9}, "text": "ㅎ"},
            "selection": {"anchor": 10, "focus": 10}})
        assert value["revision"] == before + 1, value
        composing = context(worker, current)
        assert composing["context"]["text"] == "ㅎ나" and composing["context"]["cursorScalar"] == 1, composing
        call("cancelComposition", compositionId=composing["compositionId"])
        assert context(worker, current)["context"]["text"] == "나"
        call("undo")
        assert context(worker, current)["context"]["text"] == original["context"]["text"]
        assert context(worker, current)["selection"] == original["selection"]
        call("redo")
        caret = context(worker, current)["selection"]["focus"]
        assert (caret["cellPath"][-1]["paragraph"] if cell else caret["paragraph"]) == 3

        def check_paragraphs(reader, stamp):
            editing = run(reader, {"op": "info"})["info"]["editing"]
            for i, text in enumerate(["가한", "탭\t끝", "", "나"]):
                position = {**caret, "scalarOffset": 0}
                if cell:
                    position["cellPath"] = [{**caret["cellPath"][0], "paragraph": i}]
                else:
                    position["paragraph"] = i
                run(reader, {"op": "setSelection" if editing else "beginEdit", "target": stamp,
                             "selection": {"anchor": position, "focus": position}})
                editing = True
                assert context(reader, stamp)["context"]["text"] == text

        check_paragraphs(worker, current)
        for file_format in ("hwp", "hwpx"):
            save = call("prepareSave", format=file_format)
            data = worker.copy_buffer(save)
            run(worker, {"op": "acknowledgeSave", "documentId": current["documentId"], "token": save["token"]})
            with NativeWorker(library) as reopened:
                opened = reopened.wait(reopened.open_bytes(data))
                check_paragraphs(reopened, target(opened["info"]))

        old = context(worker, current)
        for text, offset in [("한\r\n", 2), ("앞\x00뒤", 3)]:
            result = worker.wait(worker.submit({"op": "applyImeEdit", "target": current,
                "expected": old, "edit": {"kind": "commit", "replacement": {
                    "range": {"start": 0, "end": 0}, "text": text},
                    "selection": {"anchor": offset, "focus": offset}}}))
            assert not result["ok"] and context(worker, current) == old, result
        print("atomic structural IME, tab, active preview, undo, redo and HWP/HWPX round trip passed", "cell" if cell else "body")


def main(library):
    with NativeWorker(library) as worker:
        info = run(worker, {"op": "new", "replace": None})["info"]
        point = {"section": 0, "paragraph": 0, "scalarOffset": 0, "cellPath": []}
        current = target(info)
        run(worker, {"op": "beginEdit", "target": current,
                     "selection": {"anchor": point, "focus": point}})
        outcome = run(worker, {"op": "replace", "target": current, "text": "가😀나"})["outcome"]
        current["revision"] = outcome["revision"]
        expected = context(worker, current)
        original = run(worker, {"op": "info"})["info"]
        with presentation_snapshot(worker, original) as snapshot:
            def snapshot_info():
                return worker.host.presentation_request(op="snapshotInfo", snapshot=snapshot)["info"]

            assert snapshot_info()["current"] is True
            invalid = worker.wait(worker.submit({"op": "applyImeEdit", "target": current, "expected": expected,
                "edit": {"kind": "commit", "replacement": {"range": {"start": 2, "end": 3}, "text": "X"}}}))
            assert not invalid["ok"], invalid
            assert run(worker, {"op": "info"})["info"] == original
            assert context(worker, current) == expected
            assert snapshot_info()["current"] is True
            outcome = run(worker, {"op": "applyImeEdit", "target": current, "expected": expected,
                "edit": {"kind": "commit", "replacement": {"range": {"start": 1, "end": 3}, "text": "한"},
                         "selection": {"anchor": 2, "focus": 2}}})["outcome"]
            assert snapshot_info()["current"] is False
        current["revision"] = outcome["revision"]
        assert context(worker, current)["context"]["text"] == "가한나"
        stale = worker.wait(worker.submit({"op": "applyImeEdit", "target": current, "expected": expected,
            "edit": {"kind": "commit", "replacement": {"range": {"start": 0, "end": 1}, "text": "X"}}}))
        assert not stale["ok"], stale
        assert context(worker, current)["context"]["text"] == "가한나"
        outcome = run(worker, {"op": "undo", "target": current})["outcome"]
        current["revision"] = outcome["revision"]
        assert context(worker, current)["context"]["text"] == "가😀나"
        check_live_preedit(worker, current)
        print("atomic IME ABI: UTF-16 context, live syllables, saved styles, undo/redo, cancel and presentation passed")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--library", required=True)
    library = parser.parse_args().library
    main(library)
    check_structured_input(library, False)
    check_structured_input(library, True)
