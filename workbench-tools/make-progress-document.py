"""Create the multipage GUI fixture with the same native editor as the packaged app."""

import argparse
from pathlib import Path
import sys

parser = argparse.ArgumentParser()
parser.add_argument("--root", type=Path, required=True)
parser.add_argument("--library", type=Path, required=True)
parser.add_argument("--output", type=Path, required=True)
args = parser.parse_args()
sys.path.insert(0, str(args.root.resolve() / "bindings/Native/examples"))
from native_worker import NativeWorker

page_count = 160
with NativeWorker(args.library.resolve()) as worker:
    def submit(op, **arguments):
        answer = worker.wait(worker.submit({"op": op, **arguments}))
        if not answer["ok"]:
            raise RuntimeError(answer)
        return answer

    info = submit("new")["info"]
    target = {key: info[key] for key in ("documentId", "revision")}
    start = {"section": 0, "paragraph": 0, "scalarOffset": 0, "cellPath": []}
    submit("beginEdit", target=target, selection={"anchor": start, "focus": start})
    for number in range(1, page_count + 1):
        if number > 1:
            outcome = submit("executeCommand", target=target,
                             command={"command": "insertLayoutBreak", "column": False})["outcome"]
            target["revision"] = outcome["revision"]
        text = f"Page {number} / {page_count}. " + "PDF export with selectable text. 한글과 숫자 1234567890. " * 9
        target["revision"] = submit("replace", target=target, text=text)["outcome"]["revision"]
    if submit("info")["info"]["pageCount"] != page_count:
        raise RuntimeError("The generated document has an unexpected page count.")
    saved = submit("prepareSave", target=target, format="hwpx")
    try:
        with args.output.open("xb") as destination:
            destination.write(worker.copy_buffer(saved))
    finally:
        submit("cancelSave", documentId=target["documentId"], token=saved["token"])
print(f"Created the {page_count}-page HWPX for normal Windows file activation and PDF export.")
