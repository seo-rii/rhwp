#!/usr/bin/env python3
"""Exercise revision-scoped semantic document history without using rendering or an edit session."""

import argparse
import re
from io import BytesIO
from xml.dom import minidom
from zipfile import ZipFile

from native_equation_contract import NativeWorker, caret, point
from native_picture_contract import PNG


def rewrite(data, transform, additions=None):
    out = BytesIO()
    with ZipFile(BytesIO(data)) as src, ZipFile(out, "w") as dst:
        for info in src.infolist():
            dst.writestr(info, transform(info.filename, src.read(info.filename)))
        for name, value in (additions or {}).items():
            dst.writestr(name, value)
    return out.getvalue()


def chart_document(data, value):
    chart = ('<?xml version="1.0"?><c:chartSpace xmlns:c="http://schemas.openxmlformats.org/'
             'drawingml/2006/chart"><c:chart><c:plotArea><c:barChart><c:ser><c:val><c:numLit>'
             '<c:pt idx="0"><c:v>' + str(value) + '</c:v></c:pt></c:numLit></c:val></c:ser>'
             '</c:barChart></c:plotArea></c:chart></c:chartSpace>').encode()

    def alter(name, content):
        if name != "Contents/section0.xml":
            return content
        doc = minidom.parseString(content)
        pic = doc.getElementsByTagName("hp:pic")[0]
        item = doc.createElementNS(pic.namespaceURI, "hp:chart")
        item.setAttribute("chartIDRef", "Chart/chart1.xml")
        item.setAttribute("id", "3456")
        for child in list(pic.childNodes):
            if getattr(child, "localName", None) in ("sz", "pos", "outMargin"):
                item.appendChild(child.cloneNode(True))
        pic.parentNode.replaceChild(item, pic)
        return doc.toxml(encoding="utf-8")

    return rewrite(data, alter, {"Chart/chart1.xml": chart})


def run(library):
    with NativeWorker(library) as worker:
        def call(op, **kw):
            return worker.wait(worker.submit({"op": op, **kw}))

        def ok(op, **kw):
            result = call(op, **kw)
            assert result["ok"], result
            return result

        def edit(op, **kw):
            outcome = ok(op, target=target, **kw)["outcome"]
            target["revision"] = outcome["revision"]
            return outcome

        def command(kind, **kw):
            return edit("executeCommand", command={"command": kind, **kw})

        def chunk(start=0):
            result = ok("documentHistory", target=target, section=0, start=start)
            assert result["target"] == target and result["kind"] == "documentHistory"
            assert result["sectionCount"] == 1 and len(result["paragraphs"]) <= 32
            return result

        def save():
            result = ok("prepareSave", target=target, format="hwpx")
            data = worker.copy_buffer(result)
            ok("cancelSave", documentId=target["documentId"], token=result["token"])
            return data

        def from_file(data):
            handle = worker.host.open_bytes(data)
            try:
                rev = worker.host.request(handle, op="info")["revision"]
                result = worker.host.request(handle, op="documentHistory", expectedRevision=rev, section=0, start=0)
                assert result["ok"] and result["kind"] == "documentHistory"
                return result["paragraphs"]
            finally:
                worker.host.call("close", handle)

        def insert_picture():
            submitted = worker.host.host_request(op="workerInsertPicture", worker=worker.worker, target=target, data=PNG)
            result = worker.wait(submitted["requestId"])
            assert result["ok"], result
            target["revision"] = result["outcome"]["revision"]

        def only(rows, kind):
            found = [control for p in rows for control in p["controls"] if control["kind"] == kind]
            assert len(found) == 1, (kind, found, rows)
            return found[0]

        assert worker.host.call("capabilities")["documentHistory"]
        info = ok("new")["info"]
        target = {k: info[k] for k in ("documentId", "revision")}
        pristine = chunk()["paragraphs"]
        assert len(pristine) == 1 and pristine[0]["paragraph"] == 0
        assert pristine[0]["text"] == "" and pristine[0]["controls"] == []
        assert chunk(1)["paragraphs"] == []
        assert call("documentHistory", target=target, section=1, start=0)["code"] == "invalidArgument"
        assert call("documentHistory", target=target, section=0, start=2)["code"] == "invalidArgument"
        ok("beginEdit", target=target, selection=caret(0))
        old = dict(target)
        edit("replace", text="A    나")
        first = chunk()["paragraphs"][0]
        assert first["text"] == "A 나" and first["textHash"] != pristine[0]["textHash"]
        assert not call("documentHistory", target=old, section=0, start=0)["ok"]
        assert all(re.fullmatch("[0-9a-f]{64}", first[key]) for key in ("textHash", "formatHash"))
        selected = {"anchor": point(0), "focus": point(0, 6)}
        edit("setSelection", selection=selected)
        edit("replace", text="A 나")
        assert chunk()["paragraphs"][0]["textHash"] == first["textHash"]
        edit("setSelection", selection={"anchor": point(0), "focus": point(0, 1)})
        command("formatCharacters", bold=True)
        styled = chunk()["paragraphs"][0]
        assert styled["textHash"] == first["textHash"] and styled["formatHash"] != first["formatHash"]
        edit("undo")
        assert chunk()["paragraphs"][0]["formatHash"] == first["formatHash"]
        edit("setSelection", selection={"anchor": point(0), "focus": point(0, 1)})
        edit("replace", text="a")
        assert chunk()["paragraphs"][0]["textHash"] != first["textHash"]
        edit("setSelection", selection=caret(0, 3))
        command("splitParagraph")
        edit("replace", text="가" * 780 + "x")
        before = chunk()["paragraphs"][1]
        edit("setSelection", selection={"anchor": point(1, 780), "focus": point(1, 781)})
        edit("replace", text="y")
        after = chunk()["paragraphs"][1]
        assert before["text"] == after["text"] == "가" * 512 and before["textHash"] != after["textHash"]

        def identity(name, data):
            if name != "Contents/section0.xml":
                return data
            doc = minidom.parseString(data)
            doc.getElementsByTagName("hp:p")[0].setAttribute("id", "2468")
            return doc.toxml(encoding="utf-8")
        assert from_file(rewrite(save(), identity))[0]["identity"] == "2468"

        command("splitParagraph")
        insert_picture()
        source = save()
        image = only(from_file(source), "image")
        # Keep dimensions and object attributes identical and change the embedded original.
        modified = rewrite(source, lambda name, data: data + b"history" if name.lower().startswith("bindata/") else data)
        assert only(from_file(modified), "image")["hash"] != image["hash"]

        chart_a = only(from_file(chart_document(source, 3)), "chart")
        chart_b = only(from_file(chart_document(source, 9)), "chart")
        assert chart_a["hash"] != chart_b["hash"]

        edit("setSelection", selection=caret(0, 1))
        command("insertShape", shape="rectangle", width=4200, height=2800)
        shape = only(chunk()["paragraphs"], "shape")
        row = next(p for p in chunk()["paragraphs"] if shape in p["controls"])
        addr = {"section": 0, "paragraph": row["paragraph"], "control": shape["slot"]}
        command("updateShapeObject", shape=addr, properties={"fillType": "solid", "fillBgColor": 0x123456})
        assert only(chunk()["paragraphs"], "shape")["hash"] != shape["hash"]

        edit("setSelection", selection=caret(0))
        command("createTable", rows=1, columns=1)
        command("createTable", rows=1, columns=1)
        old_table = only(chunk()["paragraphs"], "table")["hash"]
        edit("replace", text="안쪽 셀")
        assert only(chunk()["paragraphs"], "table")["hash"] != old_table
        with_text = only(chunk()["paragraphs"], "table")["hash"]
        insert_picture()
        assert only(chunk()["paragraphs"], "table")["hash"] != with_text

        # Verify independent chunks against a real larger document and an empty terminal page.
        last = chunk()["paragraphCount"] - 1
        edit("setSelection", selection=caret(last))
        for _ in range(35):
            command("splitParagraph")
        first_part, second_part = chunk(), chunk(32)
        count = first_part["paragraphCount"]
        assert len(first_part["paragraphs"]) == 32 and count > 32
        assert [p["paragraph"] for p in second_part["paragraphs"]] == list(range(32, count))
        assert chunk(count)["paragraphs"] == []

    print("PASS native semantic history, chunking, identity, nested cells, pictures, charts and shape properties")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--library", required=True)
    run(parser.parse_args().library)
