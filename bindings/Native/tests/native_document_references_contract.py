#!/usr/bin/env python3
"""Check that reference commands respect the selected cell's protection."""
import argparse
from io import BytesIO
from pathlib import Path
import sys
from xml.etree import ElementTree as ET
from zipfile import ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "examples"))
from native_worker import NativeWorker


def protected_table(contents):
    output = BytesIO()
    with ZipFile(BytesIO(contents)) as source, ZipFile(output, "w") as destination:
        for entry in source.infolist():
            data = source.read(entry)
            if entry.filename == "Contents/section0.xml":
                section = ET.fromstring(data)
                cell, = section.findall(".//{*}tc")
                cell.set("protect", "1")
                data = ET.tostring(section, encoding="utf-8", xml_declaration=True)
            destination.writestr(entry, data)
    return output.getvalue()


def stamp(info):
    return {key: info[key] for key in ("documentId", "revision")}


def run(library):
    with NativeWorker(library) as worker:
        assert worker.host.call("capabilities")["insertDocumentReferences"]

        def send(op, **fields):
            return worker.wait(worker.submit({"op": op, **fields}))

        def accepted(op, **fields):
            result = send(op, **fields)
            assert result["ok"], result
            return result

        target = stamp(accepted("new")["info"])
        start = accepted("pageSetup", target=target, page=0)["pageSetup"]["startPosition"]
        caret = {"anchor": start, "focus": start}
        accepted("beginEdit", target=target, selection=caret)
        table = accepted("executeCommand", target=target, command={
            "command": "createTable", "rows": 1, "columns": 1,
        })["outcome"]
        target["revision"] = table["revision"]
        cell = table["selection"]["focus"]
        assert cell["cellPath"]
        inserted = accepted("replace", target=target, text="보호글자")
        target["revision"] = inserted["outcome"]["revision"]
        saved = accepted("prepareSave", target=target, format="hwpx")
        editable = worker.copy_buffer(saved)
        accepted("cancelSave", documentId=target["documentId"], token=saved["token"])

        command = {
            "command": "documentObjectAction",
            "selection": {"anchor": cell, "focus": {**cell, "scalarOffset": 2}},
            "action": {"kind": "hyperlink", "url": "https://example.org/"},
        }
        for contents, protected in ((protected_table(editable), True), (editable, False)):
            opened = worker.wait(worker.open_bytes(contents, replace=target))
            assert opened["ok"], opened
            target = stamp(opened["info"])
            accepted("beginEdit", target=target, selection=caret)
            before = accepted("info")["info"]
            result = send("executeCommand", target=target, command=command)
            if protected:
                assert not result["ok"] and result["code"] == "unsupported", result
                after = accepted("info")["info"]
                assert after == before, (before, after)
            else:
                assert result["ok"] and result["outcome"]["documentChanged"], result


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--library", required=True)
    run(parser.parse_args().library)
    print("Native document reference protection contract passed")
