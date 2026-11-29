#!/usr/bin/env python3
"""Exercise live Print PDF transport using a real Native FFI library."""

import argparse
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "examples"))
from native_host import NativeCallError
from native_worker import NativeWorker


def run(library, native_skia, proof=None):
    with NativeWorker(library, {"maxPendingBytes": 1024 * 1024}) as worker:
        capabilities = worker.host.call("capabilities")
        assert capabilities["abiVersion"] == 1
        assert capabilities["livePdfExport"] is native_skia
        assert capabilities["documentPdfExport"] is native_skia
        assert capabilities["documentPdfProgress"] is native_skia
        assert worker.host.host_request(op="workerPoll", worker=worker.worker) == {"ok": True, "completion": None}
        info = worker.wait(worker.submit({"op": "new"}))["info"]
        target = {"documentId": info["documentId"], "revision": info["revision"]}
        command = {
            "op": "exportPdf",
            "target": target,
            "fontGeneration": info["fontGeneration"],
            "firstPage": 0,
            "pageCount": 1,
            "maxOutputBytes": 1024 * 1024,
        }
        assert capabilities["maxLivePdfPages"] >= 1
        assert capabilities["maxLivePdfBytes"] >= command["maxOutputBytes"]
        assert capabilities["maxDocumentPdfBytes"] > capabilities["maxLivePdfBytes"]
        invalid = dict(command, pageCount=capabilities["maxLivePdfPages"] + 1)
        try:
            worker.submit(invalid)
        except NativeCallError as error:
            assert error.code == "invalidArgument"
        else:
            raise AssertionError("out-of-contract page count was accepted")

        if not native_skia:
            for disabled_command in (command, document_export(command)):
                disabled = worker.wait(worker.submit(disabled_command))
                assert disabled["code"] == "featureDisabled" and "buffer" not in disabled
            return

        position = {"section": 0, "paragraph": 0, "scalarOffset": 0, "cellPath": []}
        selection = {"anchor": position, "focus": position}
        worker.wait(worker.submit({"op": "beginEdit", "target": target, "selection": selection}))
        replaced = worker.wait(worker.submit(
            {"op": "replace", "target": target, "text": "Worker PDF"}
        ))
        assert replaced["ok"], replaced
        live = worker.wait(worker.submit({"op": "info"}))["info"]
        assert live["isDirty"] and live["canUndo"]

        stale = worker.wait(worker.submit(command))
        assert stale["code"] == "staleRevision" and "buffer" not in stale
        command["target"] = {"documentId": live["documentId"], "revision": live["revision"]}
        stale_font = worker.wait(worker.submit(
            dict(command, fontGeneration=live["fontGeneration"] + 1)
        ))
        assert stale_font["code"] == "invalidArgument" and "buffer" not in stale_font
        short = worker.wait(worker.submit(dict(command, maxOutputBytes=1)))
        assert short["code"] == "limitExceeded" and "buffer" not in short

        request = worker.submit(command)
        try:
            worker.submit(command)
        except NativeCallError as error:
            assert error.code == "byteCapacity"
        else:
            raise AssertionError("an unread PDF completion did not retain its reservation")

        exported = worker.wait(request)
        assert exported["kind"] == "exportedPdf"
        assert exported["target"] == command["target"]
        assert exported["fontGeneration"] == command["fontGeneration"]
        assert exported["firstPage"] == 0 and exported["pageCount"] == 1
        assert worker.wait(worker.submit({"op": "info"}))["info"] == live

        check_document_export(worker, command, capabilities["maxLivePdfPages"], proof)

        # Once received, the bytes use the host's retained-buffer contract.
        worker.wait_closed()
        data = worker.copy_buffer(exported)
        assert data.startswith(b"%PDF-") and data.rstrip().endswith(b"%%EOF")
        try:
            worker.copy_buffer(exported)
        except NativeCallError:
            pass
        else:
            raise AssertionError("PDF buffer could be consumed twice")


def document_export(page_export):
    return {
        "op": "exportDocumentPdf",
        "target": page_export["target"].copy(),
        "fontGeneration": page_export["fontGeneration"],
        "maxOutputBytes": page_export["maxOutputBytes"],
    }


def wait_with_page_counts(worker, command, total, *, cancel_midway=False):
    request = worker.submit(command)
    counts = []
    cancelled = False
    deadline = time.monotonic() + 45
    while time.monotonic() < deadline:
        response = worker.host.host_request(op="workerPoll", worker=worker.worker,
                                            progressRequestId=request, waitMs=0 if cancel_midway else 1)
        progress = response["progress"]
        if progress is not None:
            assert progress["requestId"] == request and progress["totalPages"] == total, progress
            done = progress["completedPages"]
            assert 0 <= done <= total and (not counts or done >= counts[-1]), (counts, progress)
            if not counts or counts[-1] != done:
                counts.append(done)
            if cancel_midway and not cancelled and 0 < done < total:
                cancelled = worker.cancel(request) == "cancelled"
        if (completion := response["completion"]) is not None:
            assert completion["requestId"] == request, completion
            if cancelled or not completion["ok"]:
                assert progress is None and "buffer" not in completion, response
            elif completion["kind"] == "exportedPdf":
                assert counts and counts[-1] == total, (counts, response)
            # A drained request, including one that returned an error, has no progress to reuse.
            drained = worker.host.host_request(op="workerPoll", worker=worker.worker, progressRequestId=request)
            assert drained["completion"] is None and drained["progress"] is None, drained
            return completion, counts
    raise AssertionError(f"PDF request {request} did not finish; observed counts {counts}")


def check_document_export(worker, page_export, max_range_pages, proof):
    command = document_export(page_export)
    target = command["target"]
    markers = ["WorkerPDF"]
    for index in range(max_range_pages):
        inserted = worker.wait(worker.submit({
            "op": "executeCommand", "target": target,
            "command": {"command": "insertLayoutBreak", "column": False},
        }))
        assert inserted["ok"], inserted
        target["revision"] = inserted["outcome"]["revision"]
        marker = f"Sheet{index + 2:03d}"
        markers.append(marker)
        typed = worker.wait(worker.submit({"op": "replace", "target": target, "text": marker + " "}))
        assert typed["ok"], typed
        target["revision"] = typed["outcome"]["revision"]

    last_page_text = "Last selectable PDF page"
    replaced = worker.wait(worker.submit({"op": "replace", "target": target, "text": last_page_text}))
    assert replaced["ok"], replaced
    live = worker.wait(worker.submit({"op": "info"}))["info"]
    target["revision"] = live["revision"]
    assert live["pageCount"] > max_range_pages and live["isDirty"], live

    total = live["pageCount"]
    short, _ = wait_with_page_counts(worker, dict(command, maxOutputBytes=1), total)
    assert short["code"] == "limitExceeded" and "buffer" not in short, short
    cancelled, observed = wait_with_page_counts(worker, command, total, cancel_midway=True)
    assert cancelled["kind"] == "cancelled" and "buffer" not in cancelled, (observed, cancelled)
    # Old consumers may omit the optional progress request and still receive one complete PDF.
    legacy = worker.copy_buffer(worker.wait(worker.submit(command)))
    exported, counts = wait_with_page_counts(worker, command, total)
    assert exported["ok"] and exported["kind"] == "exportedPdf", exported
    assert exported["target"] == target and exported["fontGeneration"] == command["fontGeneration"]
    assert exported["firstPage"] == 0 and exported["pageCount"] == live["pageCount"], exported
    assert worker.wait(worker.submit({"op": "info"}))["info"] == live

    pdf = worker.copy_buffer(exported)
    assert pdf.startswith(b"%PDF-") and pdf.rstrip().endswith(b"%%EOF")
    assert live["pageCount"] in [int(count) for count in re.findall(rb"/Count\s+(\d+)\b", pdf)]
    assert legacy.startswith(b"%PDF-") and legacy.rstrip().endswith(b"%%EOF")
    assert re.findall(rb"/MediaBox\s*\[[^]]+\]", pdf) == re.findall(rb"/MediaBox\s*\[[^]]+\]", legacy)
    if proof:
        # Let the acceptance host run its own text extractor against these exact bytes.
        proof.write_bytes(pdf)
    if pdftotext := shutil.which("pdftotext"):
        extracted = subprocess.run([pdftotext, "-", "-"], input=pdf, check=True, capture_output=True)
        old = subprocess.run([pdftotext, "-", "-"], input=legacy, check=True, capture_output=True)
        assert old.stdout == extracted.stdout
        pages = [b"".join(page.split()) for page in extracted.stdout.split(b"\f")]
        assert len(markers) == total and all(marker.encode() in pages[i] for i, marker in enumerate(markers))
        assert last_page_text.replace(" ", "").encode() in pages[live["pageCount"] - 1]
    print(f"Verified {total} PDF pages; progress {counts}; cancelled at {observed[-1]}/{total}.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--library", type=Path, required=True)
    parser.add_argument("--native-skia", choices=("enabled", "disabled"), required=True)
    parser.add_argument("--document-proof", type=Path)
    args = parser.parse_args()
    run(args.library, args.native_skia == "enabled", args.document_proof)
    print("Native live PDF worker contract passed")
