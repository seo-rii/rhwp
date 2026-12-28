#!/usr/bin/env python3
"""Check printer text through the Native worker, using Poppler as a separate reader."""

import argparse
from collections import Counter
from io import BytesIO
import json
from pathlib import Path
import subprocess
import sys
from xml.etree import ElementTree
from zipfile import ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "examples"))
from native_worker import NativeWorker


PDF = Path(__file__).resolve().parents[3] / "pdf"
SOURCE = PDF / "hwpx/korean-public-institutions/gumi-public-work-notice-2026-hwpx-2020.pdf"


def characters(text):
    return Counter(c for c in text if not c.isspace())


def inventory(hwpx):
    with ZipFile(BytesIO(hwpx)) as archive:
        sections = []
        names = set(archive.namelist())
        while (path := f"Contents/section{len(sections)}.xml") in names:
            root = ElementTree.fromstring(archive.read(path))
            sections.append(characters("".join(n.text or "" for n in root.findall(".//{*}t"))))
        paints = json.loads(archive.read("META-INF/rhwp-text-paint.json"))["records"]
        strokes = {p["paint"]["width_mpt"] for p in paints
                   if p["paint"]["fill"] and p["paint"]["stroke_color"] == 0}
        return sections, strokes


def save(worker, target, fmt):
    prepared = worker.wait(worker.submit({"op": "prepareSave", "target": target, "format": fmt}), timeout=120)
    assert prepared["ok"], prepared
    try:
        return worker.copy_buffer(prepared)
    finally:
        cancelled = worker.wait(worker.submit({"op": "cancelSave", "documentId": target["documentId"],
                                                "token": prepared["token"]}))
        assert cancelled["ok"], cancelled


def open_target(worker, data, pages, layout=None):
    result = worker.wait(worker.open_bytes(data, pdf_layout=layout), timeout=120)
    assert result["ok"] and result["info"]["pageCount"] == pages, result
    return {key: result["info"][key] for key in ("documentId", "revision")}


def verify(library):
    source = SOURCE.read_bytes()
    raw = subprocess.check_output(["pdftotext", "-raw", "-enc", "UTF-8", "-", "-"], input=source)
    pages = [characters(p) for p in raw.decode("utf-8").rstrip("\f").split("\f")]
    expected = sum(pages, Counter())
    assert len(pages) == 10 and sum(expected.values()) == 5618
    for layout in ("fidelity", "editable"):
        with NativeWorker(library) as worker:
            target = open_target(worker, source, len(pages), layout)
            hwpx = save(worker, target, "hwpx")
            sections, strokes = inventory(hwpx)
            if layout == "fidelity":
                assert sections == pages, "text moved between source pages"
            # Editable mode joins consecutive pages of the same size into a section.
            assert sum(sections, Counter()) == expected, layout
            assert {281, 400} <= strokes, strokes
            for fmt, data in [("hwpx", hwpx), ("hwp", save(worker, target, "hwp"))]:
                with NativeWorker(library) as reader:
                    reopened = open_target(reader, data, len(pages))
                    after = inventory(save(reader, reopened, "hwpx"))
                    assert after == (sections, strokes), (layout, fmt)
            print(f"PASS {layout}: 10 pages, 5618 non-space characters, HWP and HWPX round trips")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--library", type=Path, required=True)
    verify(parser.parse_args().library)
