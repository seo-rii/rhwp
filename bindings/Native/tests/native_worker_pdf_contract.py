#!/usr/bin/env python3
"""Exercise live Print PDF transport using a real Native FFI library."""

import argparse
import io
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time
import zipfile
from xml.etree import ElementTree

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
        assert capabilities["taggedPdf"] is native_skia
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
        assert b"/StructTreeRoot" not in data
        try:
            worker.copy_buffer(exported)
        except NativeCallError:
            pass
        else:
            raise AssertionError("PDF buffer could be consumed twice")

    check_inline_svg(library)


def check_inline_svg(library):
    # Equal red and blue rectangles on the sixth page, placed as a 72 x 36 pt inline picture.
    fixture = Path(__file__).with_name("fixtures") / "inline-svg-page-6.hwpx"
    with NativeWorker(library) as worker:
        opened = worker.wait(worker.open_bytes(fixture.read_bytes()))
        assert opened["ok"], opened
        info = opened["info"]
        assert info["pageCount"] == 6, info
        command = {"op": "exportDocumentPdf", "target": {key: info[key] for key in ("documentId", "revision")},
                   "fontGeneration": info["fontGeneration"], "maxOutputBytes": 2 * 1024 * 1024}
        result, counts = wait_with_page_counts(worker, command, 6)
        assert result["ok"] and result["pageCount"] == counts[-1] == 6, result
        pdf = worker.copy_buffer(result)

    # Malformed embedded vectors must fail the request without a partial PDF buffer.
    damaged = io.BytesIO()
    with zipfile.ZipFile(fixture) as original, zipfile.ZipFile(damaged, "w") as rewritten:
        for item in original.infolist():
            data = b'<svg xmlns="http://www.w3.org/2000/svg"><path' if item.filename == "BinData/image1.svg" else original.read(item)
            rewritten.writestr(item, data)
    with NativeWorker(library) as worker:
        info = worker.wait(worker.open_bytes(damaged.getvalue()))["info"]
        command.update(target={key: info[key] for key in ("documentId", "revision")}, fontGeneration=info["fontGeneration"])
        failed, _ = wait_with_page_counts(worker, command, 6)
        assert failed.get("code") == "documentError" and "buffer" not in failed, failed

    if pdfimages := shutil.which("pdfimages"):
        output = subprocess.run([pdfimages, "-f", "6", "-l", "6", "-list", "-"], input=pdf, check=True, capture_output=True)
        listed = [line.split() for line in output.stdout.splitlines() if line.split()[:1] == [b"6"]]
        assert any(row[2:5] == [b"image", b"144", b"72"] for row in listed), listed

    pdftotext = shutil.which("pdftotext")
    if not pdftotext:
        return
    xhtml = subprocess.run([pdftotext, "-bbox", "-", "-"], input=pdf, check=True, capture_output=True).stdout
    pages = ElementTree.fromstring(xhtml).findall(".//{*}page")
    assert len(pages) == 6
    for index, page in enumerate(pages, start=1):
        assert f"Page{index:02}" in {word.text for word in page.findall(".//{*}word")}
    words = {word.text: word.attrib for word in pages[-1].findall(".//{*}word")}
    before, after = words["BeforeInline"], words["AfterInline"]
    left, right = float(before["xMax"]), float(after["xMin"])
    assert abs(float(before["yMin"]) - float(after["yMin"])) < 0.1 and abs(right - left - 72) < 4

    if pdftoppm := shutil.which("pdftoppm"):
        # Sample the printed pixels between the words using an independent PDF renderer.
        pixels = subprocess.run([pdftoppm, "-f", "6", "-l", "6", "-singlefile", "-r", "72", "-"],
                                input=pdf, check=True, capture_output=True).stdout
        header = re.match(rb"P6\s+(\d+)\s+(\d+)\s+255\s", pixels)
        assert header, pixels[:64]
        width, height = map(int, header.groups())
        y = round((float(before["yMin"]) + float(before["yMax"])) / 2)
        for fraction, rgb in ((0.25, (200, 30, 60)), (0.75, (0, 110, 205))):
            x = round(left + (right - left) * fraction)
            assert 0 <= x < width and 0 <= y < height
            offset = header.end() + 3 * (y * width + x)
            actual = pixels[offset:offset + 3]
            assert all(abs(channel - expected) <= 5 for channel, expected in zip(actual, rgb, strict=True)), (x, y, actual, rgb)


def document_export(page_export):
    return {
        "op": "exportDocumentPdf",
        "target": page_export["target"].copy(),
        "fontGeneration": page_export["fontGeneration"],
        "maxOutputBytes": page_export["maxOutputBytes"],
    }


def wait_with_page_counts(worker, command, total, *, cancel_midway=False, timeout=45):
    request = worker.submit(command)
    counts = []
    cancelled = False
    deadline = time.monotonic() + timeout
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



def check_large_jpeg_report(library, report, proof=None):
    # Four scanned attachments in this report exceed the normal 32-Mpixel surface budget.
    # Comparing the original byte streams checks the full resolution, including JPEG color data.
    content = report.read_bytes()
    with zipfile.ZipFile(io.BytesIO(content)) as package:
        scans = [package.read(f"BinData/image{i}.jpg") for i in (15, 17, 20, 21)]

    def export(data, expected_pages):
        with NativeWorker(library) as worker:
            opened = worker.wait(worker.open_bytes(data), timeout=150)
            assert opened["ok"], opened
            info = opened["info"]
            assert info["pageCount"] == expected_pages, info["pageCount"]
            command = {"op": "exportDocumentPdf", "target": {k: info[k] for k in ("documentId", "revision")},
                       "fontGeneration": info["fontGeneration"],
                       "maxOutputBytes": worker.host.call("capabilities")["maxDocumentPdfBytes"]}
            result, counts = wait_with_page_counts(worker, command, expected_pages, timeout=720)
            if not result["ok"]:
                assert "buffer" not in result
                return result, None
            assert counts and result["pageCount"] == counts[-1] == expected_pages, (result, counts)
            return result, worker.copy_buffer(result)

    # A short six-page document isolates the large JPEG from the rest of the report.
    inline = Path(__file__).with_name("fixtures") / "inline-svg-page-6.hwpx"
    def picture(jpeg):
        dest = io.BytesIO()
        with zipfile.ZipFile(inline) as source, zipfile.ZipFile(dest, "w") as rewritten:
            for entry in source.infolist():
                data = source.read(entry)
                if entry.filename == "BinData/image1.svg":
                    entry.filename, data = "BinData/image1.jpg", jpeg
                elif entry.filename == "Contents/content.hpf":
                    data = data.replace(b"image1.svg", b"image1.jpg").replace(b"image/svg+xml", b"image/jpeg")
                rewritten.writestr(entry, data)
        return dest.getvalue()

    result, fragment = export(picture(scans[0]), 6)
    assert result["ok"] and scans[0] in fragment, result
    damaged, _ = export(picture(scans[0][:len(scans[0])//2]), 6)
    assert not damaged["ok"] and damaged["code"] == "documentError", damaged

    result, pdf = export(content, 140)
    assert result["ok"], result
    assert pdf.startswith(b"%PDF-") and pdf.rstrip().endswith(b"%%EOF")
    assert all(jpeg in pdf for jpeg in scans), "A full-resolution attachment was lost or recompressed."
    if pdfinfo := shutil.which("pdfinfo"):
        meta = subprocess.run([pdfinfo, "-"], input=pdf, check=True, capture_output=True).stdout
        assert re.search(rb"(?m)^Pages:\s+140\s*$", meta), meta[:1200]
    if proof:
        proof.write_bytes(pdf)
    print(f"Exported 140 pages, all four original 4961 x 7015 JPEGs, {len(pdf)} bytes; truncated image rejected.")


def run_tagged(library):
    with NativeWorker(library, {"maxPendingBytes": 1024 * 1024}) as worker:
        info = worker.wait(worker.submit({"op": "new"}))["info"]
        target = {"documentId": info["documentId"], "revision": info["revision"]}
        position = {"section": 0, "paragraph": 0, "scalarOffset": 0, "cellPath": []}
        selection = {"anchor": position, "focus": position}
        worker.wait(worker.submit({"op": "beginEdit", "target": target, "selection": selection}))
        worker.wait(worker.submit({"op": "replace", "target": target, "text": "Tagged"}))
        live = worker.wait(worker.submit({"op": "info"}))["info"]
        exported = worker.wait(worker.submit({
            "op": "exportPdf",
            "target": {"documentId": live["documentId"], "revision": live["revision"]},
            "fontGeneration": live["fontGeneration"],
            "firstPage": 0,
            "pageCount": 1,
            "maxOutputBytes": 1024 * 1024,
            "tagged": True,
        }))
        data = worker.copy_buffer(exported)
        assert b"/StructTreeRoot" in data and b"/StructElem" in data


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--library", type=Path, required=True)
    parser.add_argument("--native-skia", choices=("enabled", "disabled"), required=True)
    parser.add_argument("--document-proof", type=Path)
    parser.add_argument("--large-jpeg-report", type=Path,
                        help="Run the large scanned-image regression with 1790387_prep_final_report.hwpx.")
    args = parser.parse_args()
    if args.large_jpeg_report:
        assert args.native_skia == "enabled"
        check_large_jpeg_report(args.library, args.large_jpeg_report, args.document_proof)
    else:
        run(args.library, args.native_skia == "enabled", args.document_proof)
        if args.native_skia == "enabled":
            run_tagged(args.library)
    print("Native live PDF worker contract passed")
