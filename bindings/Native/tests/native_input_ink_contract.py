#!/usr/bin/env python3
"""Measure native edit-to-visible-tile work on the public 140-page HWPX report."""

import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import re
from statistics import median
import subprocess
import sys
import tempfile
import time

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "examples"))
from native_worker import NativeWorker


def timed(operation):
    started = time.perf_counter_ns()
    result = operation()
    return result, (time.perf_counter_ns() - started) / 1_000_000


def wait(worker, request):
    deadline = time.monotonic() + 100
    while time.monotonic() < deadline:
        result = worker.host.host_request(op="workerPoll", worker=worker.worker, waitMs=10)["completion"]
        if result is not None:
            assert result["ok"] and result["requestId"] == request, result
            return result
    raise TimeoutError(f"Native worker request {request}")


def run(worker, document, rounds):
    info, open_ms = timed(lambda: wait(worker, worker.open_bytes(document))["info"])
    assert info["pageCount"] > 100, "Use samples/issue2006/1790387_prep_final_report.hwpx"
    target = {key: info[key] for key in ("documentId", "revision")}
    generation = info["fontGeneration"]
    point = {"section": 0, "paragraph": 5, "scalarOffset": 1, "cellPath": []}
    selection = {"anchor": point, "focus": point}
    samples = []

    def call(op, **arguments):
        return wait(worker, worker.submit({"op": op, "target": target, **arguments}))

    def edit(op, **arguments):
        outcome = call(op, **arguments)["outcome"]
        target["revision"] = outcome["revision"]
        return outcome

    def paragraph():
        return call("imeEditContext")["context"]["context"]["text"]

    call("beginEdit", selection=selection)
    original = paragraph()
    assert original.startswith("HIV ")
    cursor = call("caretRect", position=point)["caret"]
    page = cursor["page"]
    assert page + 1 < info["pageCount"]
    page_size = call("pageSize", page=page)["size"]

    def tile(page_number, x, y):
        size = page_size if page_number == page else call("pageSize", page=page_number)["size"]
        left = math.floor(x / 512) * 512
        top = math.floor(y / 512) * 512
        width = min(512, math.floor(size["width"]) - left)
        height = min(512, math.floor(size["height"]) - top)
        region = {"x": left + .25, "y": top + .25, "width": width - .5, "height": height - .5}
        frame = call("renderTiledRegion", fontGeneration=generation, page=page_number, region=region, scale=1)
        assert (frame["width"], frame["height"]) == (width, height)
        return hashlib.sha256(worker.copy_buffer(frame)).hexdigest()

    def ink():
        return tile(page, cursor["x"], cursor["y"])

    def adjacent_ink():
        return tile(page + 1, 160, 180)

    def key(name, op, **arguments):
        outcome, edit_ms = timed(lambda: edit(op, **arguments))
        # These are the same post-edit queries and first Skia caret tile requested by WinUI.
        _, metrics_ms = timed(lambda: (wait(worker, worker.submit({"op": "info"})), call("pageSize", page=page)))
        pixels, raster_ms = timed(ink)
        offset = outcome["selection"]["focus"]["scalarOffset"]
        samples.append({"key": name, "editMs": edit_ms, "metricsMs": metrics_ms, "tileMs": raster_ms,
                        "editToTileMs": edit_ms + metrics_ms + raster_ms, "caret": offset, "frame": pixels})
        return offset, pixels

    initial = ink()
    adjacent = adjacent_ink()
    for _ in range(rounds):
        frames = [initial]
        for length in range(1, 4):
            offset, pixels = key("insert", "replace", text="W")
            assert offset == 1 + length and pixels != frames[-1]
            frames.append(pixels)
        assert paragraph() == original[:1] + "WWW" + original[1:]
        for remaining in (2, 1, 0):
            offset, pixels = key("backspace", "executeCommand", command={"command": "deleteBackward"})
            assert offset == 1 + remaining and pixels == frames[remaining]
        assert paragraph() == original and adjacent_ink() == adjacent

        composition = edit("beginComposition")["compositionId"]
        pixels = initial
        for syllable in ("ㅎ", "하", "한"):
            previous = pixels
            offset, pixels = key(syllable, "updateComposition", compositionId=composition, text=syllable)
            assert offset == 2 and pixels != previous
            assert paragraph() == original[:1] + syllable + original[1:]
        assert edit("commitComposition", compositionId=composition)["historyChanged"]
        assert edit("undo")["selection"] == selection
        assert paragraph() == original and ink() == initial and adjacent_ink() == adjacent
        edit("redo")
        assert paragraph() == original[:1] + "한" + original[1:] and ink() == pixels
        edit("undo")

        composition = edit("beginComposition")["compositionId"]
        unchanged = edit("cancelComposition", compositionId=composition)
        assert not unchanged["documentChanged"] and unchanged["selection"] == selection
        composition = edit("beginComposition")["compositionId"]
        key("cancel-preview", "updateComposition", compositionId=composition, text="ㅎ")
        assert edit("cancelComposition", compositionId=composition)["selection"] == selection
        assert paragraph() == original and ink() == initial and adjacent_ink() == adjacent

    # The table of contents in the same HWPX contains a real tab field. An IME
    # selection-only delta must retain that existing tab and the document revision.
    toc = {**point, "paragraph": 31, "scalarOffset": 0}
    edit("setSelection", selection={"anchor": toc, "focus": toc})
    toc_text = paragraph()
    tab = toc_text.index("\t")
    tab_selection = {"anchor": {**toc, "scalarOffset": tab}, "focus": {**toc, "scalarOffset": tab + 1}}
    edit("setSelection", selection=tab_selection)
    composition = edit("beginComposition")["compositionId"]
    expected = call("imeEditContext")["context"]
    start = expected["preedit"]["start"]
    unchanged = edit("applyImeEdit", expected=expected, edit={
        "kind": "continue", "replacement": {"range": {"start": start, "end": start}, "text": ""},
        "selection": {"anchor": start, "focus": start},
    })
    assert not unchanged["documentChanged"] and unchanged["selection"]["focus"] == tab_selection["anchor"]
    assert edit("cancelComposition", compositionId=composition)["selection"] == tab_selection
    assert paragraph() == toc_text

    # Change the leading run's font size, then exercise short edits until the
    # tail crosses a line. Undo/redo reconstructs layout from the source model.
    prefix = {"anchor": {**point, "scalarOffset": 0}, "focus": {**point, "scalarOffset": 3}}
    edit("setSelection", selection=prefix)
    assert edit("executeCommand", command={
        "command": "formatCharacters", "fontSize": 3600, "italic": True,
    })["documentChanged"]
    end = {**point, "scalarOffset": len(original)}
    edit("setSelection", selection={"anchor": end, "focus": end})

    def layout_checkpoint(length):
        offsets = sorted({0, 3, length // 2, length})
        carets = [call("caretRect", position={**point, "scalarOffset": offset})["caret"] for offset in offsets]
        tail = carets[-1]
        pages = wait(worker, worker.submit({"op": "info"}))["info"]["pageCount"]
        return {"carets": carets, "tailTile": tile(tail["page"], tail["x"], tail["y"]),
                "nextPageTile": adjacent_ink(), "lastPageTile": tile(pages - 1, 160, 180), "pages": pages}

    original_tail = call("caretRect", position=end)["caret"]
    text = original
    for _ in range(7):
        before = layout_checkpoint(len(text))
        edit("replace", text="가나다라WXYZ")
        text += "가나다라WXYZ"
        after = layout_checkpoint(len(text))
        tail = after["carets"][-1]
        if (tail["page"], tail["y"]) != (original_tail["page"], original_tail["y"]):
            break
    else:
        raise AssertionError("Expected short, mixed-script edits to wrap to a new line")
    assert paragraph() == text
    edit("undo")
    assert paragraph() == text[:-8] and layout_checkpoint(len(text) - 8) == before
    edit("redo")
    assert paragraph() == text and layout_checkpoint(len(text)) == after

    summary = {}
    for key_name in dict.fromkeys(row["key"] for row in samples):
        rows = [row for row in samples if row["key"] == key_name]
        values = sorted(row["editToTileMs"] for row in rows)
        summary[key_name] = {"n": len(values), "firstMs": rows[0]["editToTileMs"],
                             "p50Ms": median(values), "p95Ms": values[math.ceil(.95 * len(values)) - 1]}
    return {"fixtureSha256": hashlib.sha256(document).hexdigest(), "pageCount": info["pageCount"],
            "openMs": open_ms, "summary": summary, "samples": samples, "wrappedLayout": after}


def compare_reflow(args):
    """Replay the same native input in separate processes with/without tail reuse."""
    records = {}
    with tempfile.TemporaryDirectory(prefix="rhwp-native-reflow-") as temporary:
        for mode in ("full", "converged"):
            output = Path(temporary) / (mode + ".json")
            environment = dict(os.environ, RHWP_REFLOW_CONVERGENCE="0" if mode == "full" else "1",
                               RHWP_2424_PROFILE="1")
            completed = subprocess.run(
                [sys.executable, "-B", str(Path(__file__).resolve()), "--library", args.library,
                 "--fixture", str(args.fixture), "--rounds", str(args.rounds), "--output", str(output)],
                env=environment, capture_output=True, text=True, check=False,
            )
            if completed.returncode:
                raise AssertionError(f"{mode} input replay failed ({completed.returncode}):\n{completed.stderr[-12000:]}")
            traces = [dict(zip(("section", "visited", "reusedPages", "sourceParagraph"), map(int, row)))
                      for row in re.findall(r"RHWP_REFLOW sec=(\d+) visited=(\d+) reused_pages=(\d+) source_para=(\d+)",
                                            completed.stderr)]
            assert traces, f"{mode}: the source loop did not report its actual work"
            records[mode] = {"result": json.loads(output.read_text(encoding="utf-8")), "traces": traces,
                             "diagnostics": [line for line in completed.stderr.splitlines()
                                             if line.startswith("RHWP_REFLOW")]}
    # Preserve the original replays even if a strict display/work assertion below
    # fails. A failed comparison must not erase the evidence needed to diagnose it.
    if args.output:
        args.output.write_text(json.dumps({"passed": False, **records}, indent=2, ensure_ascii=False) + "\n",
                               encoding="utf-8")
    def display(result):
        return {"fixture": result["fixtureSha256"], "pages": result["pageCount"],
                "samples": [{key: sample[key] for key in ("key", "caret", "frame")}
                            for sample in result["samples"]], "wrappedLayout": result["wrappedLayout"]}
    assert display(records["full"]["result"]) == display(records["converged"]["result"]), \
        "Convergence changed a caret, page count, initial/adjacent/last tile, or wrapped layout"
    full = records["full"]["traces"]
    converged = records["converged"]["traces"]
    assert not any(row["reusedPages"] for row in full), "The full reference unexpectedly reused a tail"
    assert any(row["reusedPages"] > 0 for row in converged), "The input contract did not exercise tail reuse"
    full_work = sum(row["visited"] for row in full)
    converged_work = sum(row["visited"] for row in converged)
    assert converged_work < full_work, "Convergence did not reduce actual visited source paragraphs"
    return {"passed": True, "displayIdentical": True, "fullVisited": full_work, "convergedVisited": converged_work,
            "reusedPages": sum(row["reusedPages"] for row in converged), **records}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--library", required=True)
    parser.add_argument("--fixture", type=Path, default=Path(__file__).resolve().parents[3] /
                        "samples/issue2006/1790387_prep_final_report.hwpx")
    parser.add_argument("--rounds", type=int, default=3)
    parser.add_argument("--compare-reflow", action="store_true",
                        help="Replay full/converged source loops and require identical display with less work.")
    parser.add_argument("--output", type=Path, help="Write all samples and pixel digests as JSON.")
    args = parser.parse_args()
    if args.rounds < 1:
        parser.error("--rounds must be positive")
    if args.compare_reflow:
        result = compare_reflow(args)
    else:
        with NativeWorker(args.library) as owner:
            result = run(owner, args.fixture.read_bytes(), args.rounds)
    if args.output:
        args.output.write_text(json.dumps(result, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    summary = {key: result[key] for key in ("displayIdentical", "fullVisited", "convergedVisited", "reusedPages")} \
        if args.compare_reflow else result["summary"]
    print(json.dumps(summary, indent=2, ensure_ascii=False))
