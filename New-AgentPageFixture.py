"""Create an HWPX with an explicitly empty editable table cell for the Windows MCP worker proof."""

import argparse
from pathlib import Path
import sys

parser = argparse.ArgumentParser()
parser.add_argument("--tests", required=True)
parser.add_argument("--library", required=True)
parser.add_argument("--output", type=Path, required=True)
args = parser.parse_args()
sys.path.insert(0, args.tests)
from native_equation_contract import NativeWorker, caret

with NativeWorker(args.library) as worker:
    def call(op, **args):
        reply = worker.wait(worker.submit({"op": op, **args}))
        if not reply["ok"]:
            raise RuntimeError(reply)
        return reply

    info = call("new", replace=None)["info"]
    target = {key: info[key] for key in ("documentId", "revision")}
    call("beginEdit", target=target, selection=caret(0))
    table = call("executeCommand", target=target, command={"command": "createTable", "rows": 1, "columns": 2})
    target["revision"] = table["outcome"]["revision"]
    written = call("replace", target=target, text="MCP Windows 인수")
    target["revision"] = written["outcome"]["revision"]
    result = call("prepareSave", target=target, format="hwpx")
    args.output.write_bytes(worker.copy_buffer(result))
    call("cancelSave", documentId=target["documentId"], token=result["token"])
