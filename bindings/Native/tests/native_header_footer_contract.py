#!/usr/bin/env python3
"""Check Native page-area editing, undo, and HWP/HWPX persistence."""

import argparse

from native_equation_contract import NativeWorker, caret


def run(library):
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

if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--library", required=True)
    args = parser.parse_args()
    run(args.library)
    print("Native header/footer and watermark editing, undo, and HWP/HWPX persistence passed")
