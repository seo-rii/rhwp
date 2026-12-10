#!/usr/bin/env python3
"""Check Native page-area editing, undo, and HWP/HWPX persistence."""

import argparse
import re
from io import BytesIO
from pathlib import Path
from xml.etree import ElementTree as ET
from zipfile import ZipFile

from native_equation_contract import NativeWorker, caret


def check_word_stories(data):
    w = "{http://schemas.openxmlformats.org/wordprocessingml/2006/main}"
    relationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
    r = "{" + relationship + "}"
    with ZipFile(BytesIO(data)) as archive:
        doc = ET.fromstring(archive.read("word/document.xml"))
        sect = doc.find(f"{w}body/{w}sectPr")
        rels = {n.get("Id"): n for n in ET.fromstring(archive.read("word/_rels/document.xml.rels"))}
        types = {n.get("PartName"): n.get("ContentType") for n in ET.fromstring(archive.read("[Content_Types].xml"))}
        for kind, root, text in (("header", "hdr", "머리말 😀"), ("footer", "ftr", "꼬리말")):
            refs = sect.findall(w + kind + "Reference")
            assert len(refs) == 1 and refs[0].get(w + "type") == "default", refs
            rel = rels[refs[0].get(r + "id")]
            assert rel.get("Type") == relationship + "/" + kind
            name = "word/" + rel.get("Target")
            assert types["/" + name].endswith(f"wordprocessingml.{kind}+xml")
            part = ET.fromstring(archive.read(name))
            assert part.tag == w + root and "".join(part.itertext()) == text
            assert text not in "".join(doc.itertext())


def with_section_change(source, change):
    result = BytesIO()
    with ZipFile(BytesIO(source)) as original, ZipFile(result, "w") as modified:
        for entry in original.infolist():
            data = original.read(entry)
            if entry.filename == "Contents/section0.xml":
                updated = change(data)
                assert updated != data
                data = updated
            modified.writestr(entry, data)
    return result.getvalue()


def run(library, proof=None):
    with NativeWorker(library) as worker:
        assert worker.host.call("capabilities")["headerFooterEdit"]

        def accepted(**request):
            result = worker.wait(worker.submit(request))
            assert result["ok"], result
            return result

        info = accepted(op="new", replace=None)["info"]
        target = {key: info[key] for key in ("documentId", "revision")}
        accepted(op="beginEdit", target=target, selection=caret(0))

        def read(is_header):
            return accepted(op="headerFooter", target=target, page=0, isHeader=is_header)["headerFooter"]

        def set_text(is_header, text):
            original = read(is_header)
            reply = accepted(
                op="executeCommand", target=target,
                command={"command": "setHeaderFooterText", "section": original["section"],
                         "isHeader": is_header, "applyTo": original["applyTo"],
                         "paragraphs": [{"paragraph": 0, "text": text}]},
            )
            target["revision"] = reply["outcome"]["revision"]
            return reply["outcome"]

        def texts(is_header):
            return [entry["text"] for entry in read(is_header)["paragraphs"]]

        assert set_text(True, "머리말 😀")["historyChanged"]
        assert set_text(False, "꼬리말")["historyChanged"]
        assert texts(True) == ["머리말 😀"]
        assert texts(False) == ["꼬리말"]
        assert set_text(True, "바꾼 머리말 😀")["historyChanged"]
        assert texts(True) == ["바꾼 머리말 😀"]
        assert not set_text(True, "바꾼 머리말 😀")["historyChanged"]
        target["revision"] = accepted(op="undo", target=target)["outcome"]["revision"]
        assert texts(True) == ["머리말 😀"]
        assert texts(False) == ["꼬리말"]
        for file_format in ("hwp", "hwpx"):
            prepared = accepted(op="prepareSave", target=target, format=file_format)
            source = worker.copy_buffer(prepared)
            accepted(op="acknowledgeSave", documentId=target["documentId"], token=prepared["token"])
            opened = worker.wait(worker.open_bytes(source, replace=target))["info"]
            target = {key: opened[key] for key in ("documentId", "revision")}
            assert texts(True) == ["머리말 😀"]
            assert texts(False) == ["꼬리말"]
            before_export = accepted(op="info")["info"]
            data = worker.copy_buffer(accepted(op="exportDocumentMarkup", target=target,
                                               format="docx", maxOutputBytes=1024 * 1024))
            check_word_stories(data)
            assert accepted(op="info")["info"] == before_export
            if proof:
                proof.mkdir(parents=True, exist_ok=True)
                (proof / f"stories-from-{file_format}.docx").write_bytes(data)

        for is_header in (True, False):
            bounds = read(is_header)["bounds"]
            assert bounds["y"] >= 0 and bounds["width"] > 0 and bounds["height"] >= 0, bounds
        assert read(True)["bounds"]["y"] < read(False)["bounds"]["y"]

        def watermark():
            return accepted(op="watermark", target=target, page=0)["watermark"]

        def set_watermark(text):
            result = accepted(op="executeCommand", target=target,
                command={"command": "setWatermark", "section": watermark()["section"], "text": text})
            target["revision"] = result["outcome"]["revision"]
            return result["outcome"]["historyChanged"]

        assert worker.host.call("capabilities")["watermarkEdit"]
        existing = watermark()
        assert not existing["text"] and existing["startPosition"] and existing["bounds"]["width"] > 0
        accepted(op="beginEdit", target=target,
                 selection={"anchor": existing["startPosition"], "focus": existing["startPosition"]})
        label = "검토용 Draft"
        assert set_watermark(label)
        assert not set_watermark(label)
        assert watermark()["text"] == label
        stale = worker.wait(worker.submit({"op": "watermark", "page": 0,
                    "target": {**target, "revision": target["revision"] - 1}}))
        assert not stale["ok"], stale
        target["revision"] = accepted(op="undo", target=target)["outcome"]["revision"]
        assert not watermark()["text"]
        target["revision"] = accepted(op="redo", target=target)["outcome"]["revision"]
        assert watermark()["text"] == label
        for file_format in ("hwp", "hwp", "hwpx", "hwpx"):
            prepared = accepted(op="prepareSave", target=target, format=file_format)
            marked = worker.copy_buffer(prepared)
            accepted(op="acknowledgeSave", documentId=target["documentId"], token=prepared["token"])
            opened = worker.wait(worker.open_bytes(marked, replace=target))["info"]
            target = {key: opened[key] for key in ("documentId", "revision")}
            assert watermark()["text"] == label, file_format
        start = watermark()["startPosition"]
        accepted(op="beginEdit", target=target, selection={"anchor": start, "focus": start})
        assert set_watermark("")
        assert not watermark()["text"]
        assert texts(True) == ["머리말 😀"] and texts(False) == ["꼬리말"]

        footer_text = "<hp:t>꼬리말</hp:t>".encode()
        page_field = (b'<hp:ctrl><hp:autoNum num="1" numType="PAGE"><hp:autoNumFormat type="DIGIT" '
                      b'userChar="" prefixChar="" suffixChar="" supscript="0"/></hp:autoNum></hp:ctrl>')
        numbered = with_section_change(source, lambda xml: xml.replace(footer_text, footer_text + page_field, 1))
        opened = worker.wait(worker.open_bytes(numbered, replace=target))["info"]
        target = {key: opened[key] for key in ("documentId", "revision")}
        data = worker.copy_buffer(accepted(op="exportDocumentMarkup", target=target,
                                           format="docx", maxOutputBytes=1024 * 1024))
        with ZipFile(BytesIO(data)) as z:
            w = "{http://schemas.openxmlformats.org/wordprocessingml/2006/main}"
            fields = ET.fromstring(z.read("word/footer1.xml")).findall(".//" + w + "fldSimple")
            assert [field.get(w + "instr") for field in fields] == ["PAGE"]
        if proof:
            (proof / "stories-with-page-field.docx").write_bytes(data)

        # A parity-specific definition cannot be emitted as the section default.
        odd = with_section_change(source, lambda xml: re.sub(
            rb'(<hp:header\b[^>]*applyPageType=")BOTH"', rb'\1ODD"', xml, count=1))
        opened = worker.wait(worker.open_bytes(odd, replace=target))["info"]
        target = {key: opened[key] for key in ("documentId", "revision")}
        rejected = worker.wait(worker.submit({"op": "exportDocumentMarkup", "target": target,
                                               "format": "docx", "maxOutputBytes": 1024 * 1024}))
        assert not rejected["ok"] and "buffer" not in rejected, rejected
        assert accepted(op="info")["info"] == opened


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--library", required=True)
    parser.add_argument("--proof", type=Path)
    args = parser.parse_args()
    run(args.library, args.proof)
    print("Native header/footer and watermark editing, undo, and HWP/HWPX persistence passed")
