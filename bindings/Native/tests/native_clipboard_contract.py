#!/usr/bin/env python3
"""Actual-library clipboard ABI contracts; no OS clipboard or visual assertions."""

import argparse
import io
import zipfile
import xml.etree.ElementTree as ET
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "examples"))
from native_host import NativeCallError, NativeHost
from native_worker import NativeWorker


def position(paragraph=0, offset=0):
    return {"section": 0, "paragraph": paragraph, "scalarOffset": offset, "cellPath": []}


def selection(start=(0, 0), end=(0, 0)):
    return {"anchor": position(*start), "focus": position(*end)}


def rejected(code, operation):
    try:
        operation()
    except NativeCallError as error:
        assert error.code == code, error.response
    else:
        raise AssertionError(f"expected {code}")


def exercise(call, info):
    outcome = call("pasteText", 0, text="가😀나\r\n다")["outcome"]
    revision = outcome["revision"]
    assert outcome["documentChanged"] and outcome["historyChanged"], outcome
    assert outcome["selection"] == selection((1, 1), (1, 1)), outcome
    # Reversed selection crosses a paragraph and counts the emoji as one scalar.
    call("setSelection", revision, selection=selection((1, 1), (0, 1)))
    copied = call("copySelection", revision)
    assert copied["kind"] == "clipboard" and copied["outcome"] is None, copied
    assert copied["payload"]["plainText"] == "😀나\n다", copied
    assert isinstance(copied["payload"]["html"], str), copied
    assert info()["revision"] == revision, "copy changed the document revision"
    cut = call("cutSelection", revision)
    assert cut["kind"] == "clipboard" and cut["payload"] == copied["payload"], cut
    assert cut["outcome"]["documentChanged"] and cut["outcome"]["historyChanged"], cut
    revision = cut["outcome"]["revision"]
    revision = call("undo", revision)["outcome"]["revision"]
    assert call("copySelection", revision)["payload"] == copied["payload"]

    outcome = call("pasteHtml", revision, html="<p><b>새😀</b></p>")["outcome"]
    revision = outcome["revision"]
    call("setSelection", revision, selection=selection((0, 1), (0, 3)))
    formatted = call("copySelection", revision)["payload"]
    assert formatted["plainText"] == "새😀", formatted
    assert "font-weight:bold" in formatted["html"], formatted
    for operation, fields in [("pasteText", {"text": ""}), ("pasteHtml", {"html": "<p></p>"})]:
        empty = call(operation, revision, **fields)["outcome"]
        assert empty["revision"] == revision and not empty["documentChanged"], empty
        assert not empty["historyChanged"], empty
    rejected("staleRevision", lambda: call("cutSelection", revision - 1))
    rejected("unsupported", lambda: call("pasteText", revision, text="bad\0text"))
    rejected("unsupported", lambda: call("pasteHtml", revision, html=(
        "<p>first</p><table><tr><td>cell</td></tr></table><p>last</p>"
    )))
    assert info()["revision"] == revision, "rejected paste/cut changed the revision"
    assert call("copySelection", revision)["payload"] == formatted

    composition = call("beginComposition", revision)["outcome"]
    for operation, fields in [
        ("copySelection", {}), ("cutSelection", {}),
        ("pasteText", {"text": "x"}), ("pasteHtml", {"html": "<p>x</p>"}),
    ]:
        rejected("invalidArgument", lambda op=operation, data=fields: call(op, revision, **data))
    cancelled = call("cancelComposition", revision,
                     compositionId=composition["compositionId"])["outcome"]
    assert call("copySelection", cancelled["revision"])["payload"] == formatted


def explicit_range(call, info):
    revision = info()["revision"]
    # The active selection is intentionally outside the addressed range.
    original = selection((0, 3), (0, 1))
    call("setSelection", revision, selection=selection((0, 3), (0, 3)))
    revision = call("pasteText", revision, text="\nB")["outcome"]["revision"]
    call("setSelection", revision, selection=original)
    assert call("copySelection", revision)["payload"]["plainText"] == "새😀"
    target = selection((1, 0), (1, 1))
    outcome = call("pasteTextRange", revision, selection=target, text="가🌱\r\n둘\n")["outcome"]
    changed = outcome["revision"]
    assert outcome["documentChanged"] and outcome["historyChanged"] and changed > revision, outcome
    assert outcome["selection"] == selection((3, 0), (3, 0)), outcome
    call("setSelection", changed, selection=selection((1, 0), (3, 0)))
    assert call("copySelection", changed)["payload"]["plainText"] == "가🌱\n둘\n"
    restored = call("undo", changed)["outcome"]
    assert restored["selection"] == original, restored
    assert call("copySelection", restored["revision"])["payload"]["plainText"] == "새😀"
    redone = call("redo", restored["revision"])["outcome"]
    latest = redone["revision"]
    call("setSelection", latest, selection=selection((1, 0), (3, 0)))
    assert call("copySelection", latest)["payload"]["plainText"] == "가🌱\n둘\n"
    rejected("staleRevision", lambda: call("pasteTextRange", revision, selection=target, text="x\ny"))
    rejected("invalidArgument", lambda: call("pasteTextRange", latest, selection=selection((999, 1), (999, 1)), text="x\ny"))
    assert info()["revision"] == latest and call("copySelection", latest)["payload"]["plainText"] == "가🌱\n둘\n"
    remove = {"command": "deleteBodyParagraph", "selection": selection((2, 0), (2, 1))}
    active = selection((0, 3), (0, 1))
    call("setSelection", latest, selection=active)
    removed = call("executeCommand", latest, command=remove)["outcome"]
    assert removed["documentChanged"] and removed["historyChanged"]
    call("setSelection", removed["revision"], selection=selection((1, 0), (2, 0)))
    assert call("copySelection", removed["revision"])["payload"]["plainText"] == "가🌱\n"
    restored = call("undo", removed["revision"])["outcome"]
    assert restored["selection"] == active and call("copySelection", restored["revision"])["payload"]["plainText"] == "새😀"


def sync_contract(library):
    host = NativeHost(library)
    handle = host.open_bytes()
    try:
        host.request(handle, op="beginEdit", expectedRevision=0, selection=selection())

        def call(op, revision, **fields):
            return host.request(handle, op=op, expectedRevision=revision, **fields)

        exercise(call, lambda: host.request(handle, op="info"))
        explicit_range(call, lambda: host.request(handle, op="info"))
        for op in ("copySelection", "cutSelection", "pasteText", "pasteHtml"):
            fields = {"text": "x"} if op == "pasteText" else {"html": "<p>x</p>"} if op == "pasteHtml" else {}
            rejected("invalidArgument", lambda op=op, fields=fields: host.request(handle, op=op, **fields))
            rejected("invalidArgument", lambda op=op, fields=fields: host.request(
                handle, op=op, expectedRevision=0, unexpected=True, **fields))
    finally:
        host.call("close", handle)


def completed(worker, command):
    result = worker.wait(worker.submit(command))
    if not result["ok"]:
        raise NativeCallError(result)
    return result


def worker_contract(library):
    # Two credits but only one clipboard's byte reservation: receiving a copy
    # completion, rather than execution alone, must release that reservation.
    with NativeWorker(library, {"maxOutstanding": 2, "maxPendingBytes": 1024 * 1024}) as worker:
        initial = completed(worker, {"op": "new", "replace": None})["info"]
        document = initial["documentId"]

        def call(op, revision, **fields):
            return completed(worker, {"op": op, "target": {
                "documentId": document, "revision": revision,
            }, **fields})

        def info():
            return completed(worker, {"op": "info"})["info"]

        call("beginEdit", 0, selection=selection())
        exercise(call, info)
        revision = info()["revision"]
        target = {"documentId": document, "revision": revision}
        request = worker.submit({"op": "copySelection", "target": target})
        rejected("byteCapacity", lambda: worker.submit({"op": "cutSelection", "target": target}))
        copied = worker.wait(request)
        assert copied["ok"] and copied["kind"] == "clipboard", copied
        assert copied["payload"]["plainText"] == "새😀", copied
        explicit_range(call, info)
        revision = info()["revision"]
        call("setSelection", revision, selection=selection((0, 1), (0, 3)))
        cut = call("cutSelection", revision)
        assert cut["payload"] == copied["payload"] and cut["outcome"]["documentChanged"], cut
        for op in ("copySelection", "cutSelection", "pasteText", "pasteHtml"):
            fields = {"text": "x"} if op == "pasteText" else {"html": "<p>x</p>"} if op == "pasteHtml" else {}
            rejected("invalidArgument", lambda op=op, fields=fields: worker.submit({"op": op, **fields}))
            rejected("invalidArgument", lambda op=op, fields=fields: worker.submit({
                "op": op, "target": target, "unexpected": True, **fields,
            }))
    assert worker.is_finished()


def prepended_section_contract(library):
    with NativeWorker(library) as worker:
        opened = completed(worker, {"op": "new", "replace": None})["info"]
        target = {k: opened[k] for k in ("documentId", "revision")}
        completed(worker, {"op": "beginEdit", "target": target, "selection": selection()})
        for placement, lines in (("end", ["A", "B"]), ("start", ["서문", "둘째"])):
            changed = completed(worker, {"op": "executeCommand", "target": target, "command": {
                "command": "insertBodyParagraphs", "position": placement, "anchor": position(), "paragraphs": lines}})
            target["revision"] = changed["outcome"]["revision"]
        assert completed(worker, {"op": "info"})["info"]["pageCount"] == 1
        for fmt in ("hwpx", "hwp"):
            saved = completed(worker, {"op": "prepareSave", "target": target, "format": fmt})
            content = worker.copy_buffer(saved)
            completed(worker, {"op": "cancelSave", "documentId": target["documentId"], "token": saved["token"]})
            if fmt == "hwpx":
                with zipfile.ZipFile(io.BytesIO(content)) as archive:
                    root = ET.fromstring(archive.read("Contents/section0.xml"))
                    paras = [p for p in root if p.tag.rsplit("}", 1)[-1] == "p"]
                    for name in ("secPr", "colPr"):
                        assert [sum(e.tag.rsplit("}", 1)[-1] == name for e in p.iter()) for p in paras] == [1, 0, 0, 0]
            with NativeWorker(library) as reader:
                reloaded = reader.wait(reader.open_bytes(content))["info"]
                assert reloaded["pageCount"] == 1, (fmt, reloaded)
                current = {k: reloaded[k] for k in ("documentId", "revision")}
                snapshot = completed(reader, {"op": "accessibility", "target": current, "request": {"maxNodes": 16}})["snapshot"]
                assert [p["text"] for p in snapshot["nodes"]] == ["서문", "둘째", "A", "B"], (fmt, snapshot)

def nested_cell_contract(library, verify_save=False):
    fixture = (Path(__file__).resolve().parents[3]
               / "samples/issue5599_oracle/3191107_leave_request_form.hwpx")
    with NativeWorker(library) as worker:
        opened = worker.wait(worker.open_bytes(fixture.read_bytes()))
        assert opened["ok"], opened
        target = {key: opened["info"][key] for key in ("documentId", "revision")}

        def call(op, **fields):
            return completed(worker, {"op": op, "target": target, **fields})

        def edit(op, **fields):
            outcome = call(op, **fields)["outcome"]
            target["revision"] = outcome["revision"]
            return outcome

        def nodes(host, current):
            result = completed(host, {
                "op": "accessibility", "target": current, "request": {"maxNodes": 128},
            })["snapshot"]
            assert not result["truncated"] and all(node["textComplete"] for node in result["nodes"])
            # Accessibility node keys encode revision. Compare addresses and
            # content to verify undo and reopened documents across revisions.
            return [{field: value for field, value in node.items() if field != "key"}
                    for node in result["nodes"]]

        original = nodes(worker, target)
        name_label, = (i for i, node in enumerate(original)
                       if node["text"].replace(" ", "") == "성명")
        cell = original[name_label + 1]
        start = cell["start"]
        assert cell["role"] == "tableCellParagraph" and len(start["cellPath"]) == 2
        assert not cell["text"].strip(), cell
        call("beginEdit", selection={"anchor": start, "focus": cell["end"]})
        # The last body paragraph in this form owns a table. Appending must add a real
        # body paragraph after that control; writing into the last empty cell is a different edit.
        body_nodes = [n for n in original if not n["start"]["cellPath"]]
        assert body_nodes and any(n["start"]["cellPath"] for n in original)
        first = min((n["start"] for n in body_nodes), key=lambda p: (p["section"], p["paragraph"], p["scalarOffset"]))
        last = max((n["end"] for n in body_nodes), key=lambda p: (p["section"], p["paragraph"], p["scalarOffset"]))
        old_cells = [n["text"] for n in original if n["start"]["cellPath"]]
        for placement, at in (("end", last), ("start", first)):
            command = {"command": "insertBodyParagraphs", "position": placement, "anchor": at, "paragraphs": ["새 본문🌱", "끝 문단"]}
            before = target["revision"]
            rejected("invalidArgument", lambda: call("executeCommand", command={**command, "style": "missing-no-such-style"}))
            assert target["revision"] == before and nodes(worker, target) == original
            inserted = edit("executeCommand", command=command)
            assert inserted["documentChanged"] and not inserted["selection"]["focus"]["cellPath"], inserted
            with_body = nodes(worker, target)
            assert [n["text"] for n in with_body if n["start"]["cellPath"]] == old_cells
            texts = [n["text"] for n in with_body if not n["start"]["cellPath"]]
            assert (texts[-2:] if placement == "end" else texts[:2]) == ["새 본문🌱", "끝 문단"], texts
            undone = edit("undo")
            assert undone["selection"] == {"anchor": start, "focus": cell["end"]} and nodes(worker, target) == original
        pasted = edit("pasteText", text="가😀")
        end = pasted["selection"]["focus"]
        assert end == {**start, "scalarOffset": 2}, pasted
        selected = {"anchor": end, "focus": start}
        edit("setSelection", selection=selected)
        copied = call("copySelection")
        assert copied["payload"] == {"plainText": "가😀", "html": None}, copied
        assert copied["outcome"] is None

        before = nodes(worker, target)
        revision = target["revision"]
        rejected("unsupported", lambda: call("pasteHtml", html="<p>한글</p>"))
        assert nodes(worker, target) == before
        info = completed(worker, {"op": "info"})["info"]
        assert info["revision"] == revision and info["selection"] == selected
        focus = edit("pasteText", text="한\r\n글")["selection"]["focus"]
        assert focus["cellPath"][:-1] == start["cellPath"][:-1], focus
        assert focus["cellPath"][-1]["paragraph"] == start["cellPath"][-1]["paragraph"] + 1, focus
        split = nodes(worker, target)
        assert [node["text"] for node in split[name_label + 1:name_label + 3]] == ["한", "글"], split
        assert edit("undo")["selection"] == selected and nodes(worker, target) == before

        # Explicit MCP writing can add paragraphs inside the verified nested leaf.
        incoming = {"anchor": end, "focus": end}
        outcome = edit("pasteTextRange", selection=incoming, text="甲\n🌱둘\n셋")
        leaf = outcome["selection"]["focus"]
        assert leaf["cellPath"][:-1] == start["cellPath"][:-1]
        assert leaf["cellPath"][-1]["paragraph"] == start["cellPath"][-1]["paragraph"] + 2
        assert leaf["scalarOffset"] == 1, leaf
        selected_content = {"anchor": start, "focus": leaf}
        edit("setSelection", selection=selected_content)
        assert call("copySelection")["payload"]["plainText"] == "가😀甲\n🌱둘\n셋"
        restored = edit("undo")
        assert restored["selection"] == selected and nodes(worker, target) == before, restored

        cut = call("cutSelection")
        assert cut["payload"] == copied["payload"], cut
        target["revision"] = cut["outcome"]["revision"]
        assert nodes(worker, target)[name_label + 1]["text"] == ""
        undone = edit("undo")
        assert undone["selection"] == selected and nodes(worker, target) == before, undone
        assert worker.host.call("capabilities").get("tableCellTextClipboard") is True

        if verify_save:
            def contents(host, current):
                return [(node["role"], node["start"], node["end"], node["text"])
                        for node in nodes(host, current)]

            expected = [(node["role"], node["start"], node["end"], node["text"])
                        for node in original]
            expected[name_label + 1] = ("tableCellParagraph", start, end, "가😀")
            assert contents(worker, target) == expected

            for file_format, signature, policy in (
                ("hwp", bytes.fromhex("d0cf11e0a1b11ae1"), "storedCore"),
                ("hwpx", b"PK", "hwpxSourceSettings"),
            ):
                def save(host, current):
                    prepared = completed(host, {
                        "op": "prepareSave", "target": current, "format": file_format,
                    })
                    data = host.copy_buffer(prepared)
                    assert data.startswith(signature) and prepared["report"]["count"] == 0, prepared
                    assert prepared["caretPolicy"] == policy and prepared["caretSaved"] is False
                    saved = completed(host, {
                        "op": "acknowledgeSave", "documentId": current["documentId"],
                        "token": prepared["token"],
                    })
                    assert saved["isDirty"] is False, saved
                    assert completed(host, {"op": "info"})["info"]["selection"] == selected
                    return data

                data = save(worker, target)
                with NativeWorker(library) as verifier:
                    for cycle in range(2):
                        reopened = verifier.wait(verifier.open_bytes(data))
                        assert reopened["ok"] and reopened["info"]["pageCount"] == 1, reopened
                        current = {key: reopened["info"][key] for key in target}
                        # Compare every body and nested-cell path and its text. A
                        # persisted edit must preserve adjoining and child cells.
                        assert contents(verifier, current) == expected, (file_format, cycle)
                        if cycle == 0:
                            completed(verifier, {
                                "op": "beginEdit", "target": current, "selection": selected,
                            })
                            data = save(verifier, current)
                            completed(verifier, {"op": "closeDocument", "target": current})


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("library", type=Path)
    parser.add_argument("--verify-save", action="store_true",
                        help="check two HWP and HWPX save and reopen cycles after nested cell paste")
    args = parser.parse_args()
    sync_contract(args.library)
    worker_contract(args.library)
    prepended_section_contract(args.library)
    nested_cell_contract(args.library, verify_save=args.verify_save)
    print('{"ok":true,"contract":"native-clipboard","sync":true,"worker":true,"byteReservation":true,"nestedCellText":true}')
