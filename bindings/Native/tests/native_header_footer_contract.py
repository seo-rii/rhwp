#!/usr/bin/env python3
"""Check Native header and footer editing, undo, and HWP/HWPX persistence."""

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
            data = worker.copy_buffer(prepared)
            accepted(op="acknowledgeSave", documentId=target["documentId"], token=prepared["token"])
            opened = worker.wait(worker.open_bytes(data, replace=target))["info"]
            target = {key: opened[key] for key in ("documentId", "revision")}
            assert texts(True) == ["머리말 😀"]
            assert texts(False) == ["꼬리말"]


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--library", required=True)
    run(parser.parse_args().library)
    print("Native header/footer editing, undo, and HWP/HWPX persistence passed")
