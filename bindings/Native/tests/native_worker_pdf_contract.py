#!/usr/bin/env python3
"""Exercise live Print PDF transport using a real Native FFI library."""

import argparse
from pathlib import Path
import re
import shutil
import subprocess
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "examples"))
from native_host import NativeCallError
from native_worker import NativeWorker


def run(library, native_skia, proof=None):
    with NativeWorker(library, {"maxPendingBytes": 1024 * 1024}) as worker:
        capabilities = worker.host.call("capabilities")
        assert capabilities["abiVersion"] == 1
        assert capabilities["livePdfExport"] is native_skia
        assert capabilities["documentPdfExport"] is native_skia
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


def check_document_export(worker, page_export, max_range_pages, proof):
    command = document_export(page_export)
    target = command["target"]
    for _ in range(max_range_pages):
        inserted = worker.wait(worker.submit({
            "op": "executeCommand", "target": target,
            "command": {"command": "insertLayoutBreak", "column": False},
        }))
        assert inserted["ok"], inserted
        target["revision"] = inserted["outcome"]["revision"]

    last_page_text = "Last selectable PDF page"
    replaced = worker.wait(worker.submit({"op": "replace", "target": target, "text": last_page_text}))
    assert replaced["ok"], replaced
    live = worker.wait(worker.submit({"op": "info"}))["info"]
    target["revision"] = live["revision"]
    assert live["pageCount"] > max_range_pages and live["isDirty"], live

    short = worker.wait(worker.submit(dict(command, maxOutputBytes=1)))
    assert short["code"] == "limitExceeded" and "buffer" not in short, short
    exported = worker.wait(worker.submit(command))
    assert exported["ok"] and exported["kind"] == "exportedPdf", exported
    assert exported["target"] == target and exported["fontGeneration"] == command["fontGeneration"]
    assert exported["firstPage"] == 0 and exported["pageCount"] == live["pageCount"], exported
    assert worker.wait(worker.submit({"op": "info"}))["info"] == live

    pdf = worker.copy_buffer(exported)
    assert pdf.startswith(b"%PDF-") and pdf.rstrip().endswith(b"%%EOF")
    assert live["pageCount"] in [int(count) for count in re.findall(rb"/Count\s+(\d+)\b", pdf)]
    if proof:
        # Let the acceptance host run its own text extractor against these exact bytes.
        proof.write_bytes(pdf)
    elif pdftotext := shutil.which("pdftotext"):
        extracted = subprocess.run([pdftotext, "-", "-"], input=pdf, check=True, capture_output=True)
        pages = [b"".join(page.split()) for page in extracted.stdout.split(b"\f")]
        assert b"WorkerPDF" in pages[0]
        assert last_page_text.replace(" ", "").encode() in pages[live["pageCount"] - 1]


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--library", type=Path, required=True)
    parser.add_argument("--native-skia", choices=("enabled", "disabled"), required=True)
    parser.add_argument("--document-proof", type=Path)
    args = parser.parse_args()
    run(args.library, args.native_skia == "enabled", args.document_proof)
    print("Native live PDF worker contract passed")
