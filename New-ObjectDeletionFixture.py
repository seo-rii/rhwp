"""Build a one-page table/picture fixture and export exact logical hit positions."""

import argparse
import json
from pathlib import Path
import sys

parser = argparse.ArgumentParser()
parser.add_argument("--tests", type=Path, required=True)
parser.add_argument("--library", required=True)
parser.add_argument("--output", type=Path, required=True)
parser.add_argument("--geometry", type=Path, required=True)
args = parser.parse_args()
sys.path.insert(0, str(args.tests))
from native_picture_contract import NativeWorker, PNG, caret

with NativeWorker(args.library) as worker:
    def call(op, **arguments):
        request = {"op": op, **arguments}
        if op not in {"new", "cancelSave"}:
            request.setdefault("target", target)
        result = worker.wait(worker.submit(request))
        assert result["ok"], result
        return result

    def adopt(result):
        target["revision"] = result["outcome"]["revision"]
        return result["outcome"]["selection"]

    def choose(position):
        call("setSelection", selection={"anchor": position, "focus": position})

    def nodes():
        return call("accessibility", request={
            "page": 0, "includeCellLayout": True,
            "maxDepth": 8, "maxNodes": 512, "maxTextBytes": 512 * 1024,
        })["snapshot"]["nodes"]

    opened = call("new", replace=None)["info"]
    target = {key: opened[key] for key in ("documentId", "revision")}
    call("beginEdit", selection=caret(0))
    adopt(call("replace", text="앞뒤"))
    choose(caret(0, 1)["focus"])
    first = adopt(call("executeCommand", command={
        "command": "createTable", "rows": 1, "columns": 2,
    }))["focus"]
    adopt(call("replace", text="1"))
    second = {**first, "cellPath": [{**first["cellPath"][0], "cell": 1}]}
    choose(second)
    adopt(call("replace", text="이웃"))
    (tail,) = [node for node in nodes() if node["text"] == "뒤" and not node["start"]["cellPath"]]
    choose({**tail["start"], "scalarOffset": 1})
    queued = worker.host.host_request(
        op="workerInsertPicture", worker=worker.worker, target=target, data=PNG,
    )
    inserted = worker.wait(queued["requestId"])
    assert inserted["ok"], inserted
    after_picture = adopt(inserted)["focus"]
    picture_address = {"section": 0, "paragraph": after_picture["paragraph"] - 1, "control": 0}
    adopt(call("executeCommand", command={
        "command": "resizePictureObject", "picture": picture_address, "width": 7200, "height": 3600,
    }))
    picture = call("pictureObject", page=0, address=picture_address)["picture"]
    table = call("tableObject", page=0, position=first)["table"]
    (cell,) = [node for node in nodes() if node["text"] == "1" and node["start"]["cellPath"]]
    (cell_bounds,) = cell["pageBounds"]
    assert picture and table["bounds"] and cell_bounds
    prepared = call("prepareSave", format="hwpx")
    args.output.write_bytes(worker.copy_buffer(prepared))
    call("cancelSave", documentId=target["documentId"], token=prepared["token"])
    args.geometry.write_text(
        json.dumps({"table": table["bounds"], "picture": picture["bounds"], "cell": cell_bounds}),
        encoding="utf-8",
    )
