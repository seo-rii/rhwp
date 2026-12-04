#!/usr/bin/env python3
"""Probe word extraction, selection bounds, and ink in Native Print PDF."""

import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory
from xml.etree import ElementTree
from xml.sax.saxutils import escape

from native_worker_pdf_contract import NativeWorker, document_export


WORDS = ("Worker", "PDF")
TEXT = " ".join(WORDS)
PAGES = (TEXT, "PDF Worker")
FONT = "RhwpPdfFixture-Regular"
COORDINATES = ("xMin", "yMin", "xMax", "yMax")
MAX_BYTES = 1024 * 1024


def prepare_font(directory):
    from fontTools.fontBuilder import FontBuilder
    from fontTools.pens.ttGlyphPen import TTGlyphPen

    # The narrow r deliberately exercises the per-glyph fitting in Print replay.
    advances = {".notdef": 500, "space": 310, "W": 900, "o": 590, "r": 325,
                "k": 490, "e": 500, "P": 560, "D": 730, "F": 520}
    glyphs = {}
    for name, width in advances.items():
        pen = TTGlyphPen(None)
        if name != "space":
            pen.moveTo((40, 0))
            pen.lineTo((width - 40, 0))
            pen.lineTo((width - 40, 700))
            pen.lineTo((40, 700))
            pen.closePath()
        glyphs[name] = pen.glyph()

    builder = FontBuilder(1000, isTTF=True)
    builder.setupGlyphOrder(list(advances))
    builder.setupCharacterMap({ord(name): name for name in advances if len(name) == 1} | {32: "space"})
    builder.setupGlyf(glyphs)
    builder.setupHorizontalMetrics({name: (width, 0 if name == "space" else 40)
                                    for name, width in advances.items()})
    builder.setupHorizontalHeader(ascent=850, descent=-150)
    builder.setupNameTable({"familyName": "Rhwp Pdf Fixture", "styleName": "Regular",
                            "fullName": "Rhwp Pdf Fixture Regular", "psName": FONT})
    builder.setupOS2(sTypoAscender=850, sTypoDescender=-150, usWinAscent=850, usWinDescent=150)
    builder.setupPost()
    builder.setupMaxp()
    builder.font.recalcTimestamp = False
    builder.font["head"].created = builder.font["head"].modified = 2082844800
    fonts = directory / "fonts"
    fonts.mkdir()
    builder.save(fonts / "fixture.ttf")
    config = directory / "fonts.conf"
    config.write_text(f'<?xml version="1.0"?><fontconfig><dir>{escape(str(fonts))}</dir>'
                      f'<cachedir>{escape(str(directory / "cache"))}</cachedir></fontconfig>')
    os.environ["FONTCONFIG_FILE"] = str(config)
    os.environ.pop("FONTCONFIG_PATH", None)
    os.environ.pop("RHWP_FONT_PATH", None)


def export(library):
    with NativeWorker(library) as worker:
        def run(command):
            reply = worker.wait(worker.submit(command), timeout=45)
            assert reply["ok"], reply
            return reply

        info = run({"op": "new"})["info"]
        target = {key: info[key] for key in ("documentId", "revision")}
        position = {"section": 0, "paragraph": 0, "scalarOffset": 0, "cellPath": []}
        run({"op": "beginEdit", "target": target, "selection": {"anchor": position, "focus": position}})

        def edit(command):
            target["revision"] = run(dict(command, target=target))["outcome"]["revision"]

        edit({"op": "replace", "text": PAGES[0]})
        edit({"op": "executeCommand", "command": {"command": "insertLayoutBreak", "column": False}})
        edit({"op": "replace", "text": PAGES[1]})
        before = run({"op": "info"})["info"]
        assert before["pageCount"] == len(PAGES), before
        page_export = {"op": "exportPdf", "target": target, "fontGeneration": before["fontGeneration"],
                       "firstPage": 0, "pageCount": 1, "maxOutputBytes": MAX_BYTES}
        outputs = {}
        for name, command, count in (("range", page_export, 1),
                                     ("document", document_export(page_export), len(PAGES))):
            result = run(command)
            assert result["kind"] == "exportedPdf" and result["firstPage"] == 0, result
            assert result["pageCount"] == count and result["target"] == target, result
            outputs[name] = worker.copy_buffer(result)
        assert run({"op": "info"})["info"] == before
        return outputs


def poppler(*command, pdf):
    return subprocess.run(command, input=pdf, capture_output=True, check=True, timeout=30).stdout


def word_bounds(words, page):
    width, height = (float(page.attrib[key]) for key in ("width", "height"))
    tokens = iter(words)
    bounds = []
    for word in WORDS:
        remaining = word
        parts = []
        while remaining:
            fragment = next(tokens, None)
            assert fragment is not None and fragment.text and remaining.startswith(fragment.text), word
            remaining = remaining[len(fragment.text):]
            box = tuple(float(fragment.attrib[key]) for key in COORDINATES)
            assert all(map(math.isfinite, box)) and 0 <= box[0] < box[2] <= width, box
            assert 0 <= box[1] < box[3] <= height, box
            parts.append(box)
        bounds.append([min(part[0] for part in parts), min(part[1] for part in parts),
                       max(part[2] for part in parts), max(part[3] for part in parts)])
    assert next(tokens, None) is None, "unexpected extra selection boxes"
    assert bounds[0][2] < bounds[1][0], bounds
    return bounds


def raster_hash(pdf, dpi):
    pixels = poppler("pdftoppm", "-f", "1", "-l", "1", "-singlefile", "-r", str(dpi), "-", pdf=pdf)
    header = re.match(rb"P6\s+(\d+)\s+(\d+)\s+255\s", pixels)
    assert header, pixels[:64]
    width, height = map(int, header.groups())
    assert len(pixels) - header.end() == width * height * 3
    assert pixels.count(255, header.end()) < width * height * 3, "blank PDF raster"
    return hashlib.sha256(pixels).hexdigest()


def observe(pdf, count=None):
    assert pdf.startswith(b"%PDF-") and pdf.rstrip().endswith(b"%%EOF")
    pages = ElementTree.fromstring(poppler("pdftotext", "-bbox", "-", "-", pdf=pdf)).findall(".//{*}page")
    assert pages and (count is None or len(pages) == count), len(pages)
    first = ("-f", "1", "-l", "1")
    assert FONT.encode() in poppler("pdffonts", *first, "-", pdf=pdf), "synthetic face was not selected"
    raw = poppler("pdftotext", *first, "-raw", "-", "-", pdf=pdf).decode().strip()
    assert raw == TEXT, raw
    extracted = poppler("pdftotext", *first, "-", "-", pdf=pdf).decode().strip()
    assert "".join(extracted.split()) == "".join(WORDS), extracted
    words = pages[0].findall(".//{*}word")
    return {"pages": len(pages), "text": extracted, "raw": raw,
            "selection_words": [word.text for word in words], "word_bounds": word_bounds(words, pages[0]),
            "raster_sha256": {dpi: raster_hash(pdf, dpi) for dpi in (96, 192)}}


def compare_geometry(actual, reference):
    assert actual["raster_sha256"] == reference["raster_sha256"], "first-page pixels changed"
    for box, expected in zip(actual["word_bounds"], reference["word_bounds"], strict=True):
        # Same-page boxes can differ in their last printed decimal places after Tf/Tm changes.
        assert all(abs(a - b) <= 0.001 for a, b in zip(box, expected, strict=True)), (box, expected)


def require_joined(result):
    assert result["text"] == TEXT, ("PDF extraction split a word", result["text"])
    assert result["selection_words"] == list(WORDS), ("PDF selection split a word", result["selection_words"])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--library", type=Path, required=True, help="Native FFI library with Skia enabled")
    parser.add_argument("--require-joined", action="store_true", help="Fail if PDF copy or selection splits a word")
    parser.add_argument("--document-proof", type=Path, help="Save the two-page synthetic PDF to a new file")
    parser.add_argument("--reference-pdf", type=Path, help="Compare pixels and word bounds to an earlier proof PDF")
    args = parser.parse_args()
    for executable in ("pdftotext", "pdftoppm", "pdffonts"):
        if not shutil.which(executable):
            parser.error(f"{executable} is required for the PDF diagnostic")
    with TemporaryDirectory(prefix="rhwp-pdf-selection-") as temporary:
        prepare_font(Path(temporary))
        pdfs = export(args.library)
    ranges = observe(pdfs["range"], 1)
    document = observe(pdfs["document"], len(PAGES))
    print(json.dumps({"range": ranges, "document": document}, ensure_ascii=False, indent=2))
    compare_geometry(ranges, document)
    assert ranges["selection_words"] == document["selection_words"]
    assert ranges["text"] == document["text"]
    if args.document_proof:
        with args.document_proof.open("xb") as output:
            output.write(pdfs["document"])
    if args.reference_pdf:
        compare_geometry(document, observe(args.reference_pdf.read_bytes()))
    if args.require_joined:
        require_joined(document)


if __name__ == "__main__":
    main()
