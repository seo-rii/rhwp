#!/usr/bin/env python3
"""Transfer an actual rich clipboard stream after the producing process exits."""
import argparse
import io
from pathlib import Path
import subprocess
import sys
import tempfile
from xml.etree import ElementTree as ET
from zipfile import ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "examples"))
from native_worker import NativeWorker
from native_picture_contract import PNG, JPEG


def position(paragraph=0, offset=0):
    return {"section": 0, "paragraph": paragraph, "scalarOffset": offset, "cellPath": []}


def span(start, end=None):
    return {"anchor": start, "focus": start if end is None else end}


def command(worker, op, **args):
    reply = worker.wait(worker.submit({"op": op, **args}))
    assert reply["ok"], reply
    return reply


class Document:
    def __init__(self, worker, content=None):
        self.worker = worker
        if content is None:
            opened = command(worker, "new", replace=None)["info"]
        else:
            response = worker.wait(worker.open_bytes(content))
            assert response["ok"], response
            opened = response["info"]
        self.target = {key: opened[key] for key in ("documentId", "revision")}
        self.call("beginEdit", selection=span(position()))

    def call(self, op, **args):
        return command(self.worker, op, target=self.target, **args)

    def edit(self, reply):
        result = reply["outcome"]
        assert result["revision"] == self.target["revision"] + 1 and result["documentChanged"]
        self.target["revision"] = result["revision"]
        return result["selection"]["focus"]

    def binary(self, op, data, **args):
        receipt = self.worker.host.host_request(op=op, worker=self.worker.worker, target=self.target,
                                                data=data, **args)
        return self.worker.wait(receipt["requestId"])

    def saved(self):
        return self.worker.copy_buffer(self.call("exportRecoverySnapshot", format="hwpx"))

    def copy(self, source):
        reply = self.call("copyFragment", source=source)
        assert reply["kind"] == "clipboardFragment" and reply["target"] == self.target
        return self.worker.copy_buffer(reply)


def inspect(raw):
    with ZipFile(io.BytesIO(raw)) as package:
        root = ET.fromstring(package.read("Contents/section0.xml"))
        paragraphs = root.findall("{*}p")
        labels = ["".join(t.text or "" for t in p.findall("{*}run/{*}t")) for p in paragraphs]
        assets = [package.read(name) for name in package.namelist() if name.lower().startswith("bindata/")]
        header = ET.fromstring(package.read("Contents/header.xml"))
        return labels, root, assets, header


def rich_content(raw):
    labels, root, assets, header = inspect(raw)
    assert root.find(".//{*}tbl") is not None and root.find(".//{*}pic") is not None
    assert any(t.text == "셀 안쪽" for t in root.iter("{*}t"))
    assert PNG in assets
    assert any(p.get("textColor", "").upper() == "#B00046" for p in header.iter("{*}charPr"))
    return labels, assets


def protected_cell_fixture(raw):
    result = io.BytesIO()
    with ZipFile(io.BytesIO(raw)) as source, ZipFile(result, "w") as output:
        for entry in source.infolist():
            contents = source.read(entry)
            if entry.filename == "Contents/section0.xml":
                root = ET.fromstring(contents)
                cell = root.find(".//{*}tc")
                assert cell is not None
                cell.set("protect", "1")
                contents = ET.tostring(root, encoding="utf-8", xml_declaration=True)
            output.writestr(entry, contents)
    return result.getvalue()


def produce(library, path):
    with NativeWorker(library) as worker:
        doc = Document(worker)
        doc.edit(doc.call("pasteText", text="비공개 처음\n선택😀\n끝🌱\n비공개 끝"))
        doc.call("setSelection", selection=span(position(1, 0), position(1, 3)))
        doc.edit(doc.call("executeCommand", command={"command": "formatCharacters", "textColor": "#b00046", "bold": True}))
        doc.call("setSelection", selection=span(position(1, 3)))
        first_cell = doc.edit(doc.call("executeCommand", command={"command": "createTable", "rows": 1, "columns": 2}))
        cell_end = doc.edit(doc.call("replace", text="셀 안쪽"))
        doc.edit(doc.binary("workerInsertPictureAt", PNG, options={"placement": {"kind": "cell", "position": cell_end}, "widthMm": 10}))
        doc.edit(doc.binary("workerInsertPictureAt", JPEG, options={"placement": {"kind": "end"}}))
        baseline = doc.saved()
        labels, _, binaries, _ = inspect(baseline)
        assert PNG in binaries and JPEG in binaries
        selection = span(position(labels.index("끝🌱"), 2), position(labels.index("선택😀"), 0))
        doc.call("setSelection", selection=selection)
        prior = command(worker, "info")["info"]
        fragment = doc.copy({"kind": "text", "selection": selection})
        copied, assets = rich_content(fragment)
        assert copied[0] == "선택😀" and copied[-1] == "끝🌱" and assets == [PNG]
        with ZipFile(io.BytesIO(fragment)) as archive:
            for name in archive.namelist():
                data = archive.read(name)
                assert "비공개".encode() not in data and JPEG not in data
        assert doc.saved() == baseline and command(worker, "info")["info"] == prior
        # Object copy works independently of the active body range.
        table, = inspect(doc.copy({"kind": "table", "position": first_cell}))[1].findall(".//{*}tbl")
        assert table.find(".//{*}pic") is not None
        captured = {"kind": "text", "selection": selection}
        stale = dict(doc.target, revision=doc.target["revision"] - 1)
        rejected = worker.wait(worker.submit({"op": "removeFragment", "target": stale, "source": captured}))
        assert rejected["code"] == "staleRevision" and doc.saved() == baseline
        with NativeWorker(library) as other:
            protected = Document(other, protected_cell_fixture(baseline))
            protected.call("setSelection", selection=span(first_cell))
            state = command(other, "info")["info"]
            protected_before = protected.saved()
            denied = protected.binary("workerPasteFragment", fragment)
            assert denied["code"] == "unsupported" and protected.saved() == protected_before, denied
            assert command(other, "info")["info"] == state
        doc.edit(doc.call("removeFragment", source=captured))
        labels, root, _, _ = inspect(doc.saved())
        assert "비공개 처음" in labels and "비공개 끝" in labels and root.find(".//{*}tbl") is None
        doc.edit(doc.call("undo"))
        assert doc.saved() == baseline
        path.write_bytes(fragment)


def consume(library, path):
    fragment = path.read_bytes()
    with NativeWorker(library) as worker:
        doc = Document(worker)
        doc.edit(doc.call("replace", text="대상🌲끝"))
        doc.call("setSelection", selection=span(position(0, 2)))
        before = doc.saved()
        state = command(worker, "info")["info"]
        bad = doc.binary("workerPasteFragment", b"invalid")
        assert not bad["ok"] and bad["code"] == "invalidArgument" and doc.saved() == before
        assert command(worker, "info")["info"] == state
        doc.edit(doc.binary("workerPasteFragment", fragment))
        after = doc.saved()
        labels, assets = rich_content(after)
        assert labels[0] == "대상선택😀" and labels[-1] == "끝🌱🌲끝" and assets == [PNG]
        doc.edit(doc.call("undo"))
        assert doc.saved() == before
        doc.edit(doc.call("redo"))
        assert doc.saved() == after
        # Repeated paste into a cell reuses the identical image and assigns fresh table identities.
        cell = doc.edit(doc.call("executeCommand", command={"command": "createTable", "rows": 1, "columns": 1}))
        doc.call("setSelection", selection=span(cell))
        doc.edit(doc.binary("workerPasteFragment", fragment))
        _, nested, assets, _ = inspect(doc.saved())
        assert nested.find(".//{*}tc//{*}tbl") is not None and assets == [PNG]
        ids = [node.get("id") for node in nested.iter("{*}tbl")]
        assert len(ids) == len(set(ids)), ids


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--library", required=True, type=Path)
    parser.add_argument("--produce", type=Path)
    parser.add_argument("--consume", type=Path)
    args = parser.parse_args()
    if args.produce:
        produce(args.library, args.produce)
    elif args.consume:
        consume(args.library, args.consume)
    else:
        with tempfile.TemporaryDirectory() as directory:
            path = str(Path(directory) / "fragment.hwpx")
            for phase in ("--produce", "--consume"):
                subprocess.run([sys.executable, "-B", __file__, "--library", str(args.library), phase, path], check=True)
        print("Cross-process mixed clipboard, resource isolation, nested paste, failure rollback and single Undo passed.")
