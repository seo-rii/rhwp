#!/usr/bin/env python3
"""Verify native shape controls and undo with HWP and HWPX persistence."""

import argparse
from io import BytesIO
from xml.etree import ElementTree
from zipfile import ZipFile

from native_equation_contract import NativeWorker, PARAGRAPH_NS, caret
from native_host import NativeCallError


def inspect(data, expected_shape, expected_text):
    with ZipFile(BytesIO(data)) as package:
        section = ElementTree.fromstring(package.read("Contents/section0.xml"))
    paragraphs = section.findall("hp:p", PARAGRAPH_NS)
    text = ["".join(run.text or "" for run in p.findall(".//hp:t", PARAGRAPH_NS)) for p in paragraphs]
    assert text == expected_text, text
    shapes = [
        element.tag.rsplit("}", 1)[-1]
        for tag in ("rect", "ellipse", "line")
        for element in section.findall(f".//hp:{tag}", PARAGRAPH_NS)
    ]
    assert shapes == ([expected_shape] if expected_shape else []), shapes


def run(library):
    with NativeWorker(library) as worker:
        def call(**request):
            return worker.wait(worker.submit(request))

        def accepted(**request):
            result = call(**request)
            assert result["ok"], result
            return result

        def save(format="hwpx"):
            prepared = accepted(op="prepareSave", target=target, format=format)
            data = worker.copy_buffer(prepared)
            accepted(op="cancelSave", documentId=target["documentId"], token=prepared["token"])
            return data

        capabilities = worker.host.call("capabilities")
        assert capabilities["insertShape"]
        assert (capabilities["minShapeSize"], capabilities["maxShapeSize"]) == (200, 200_000)
        opened = accepted(op="new", replace=None)["info"]
        target = {"documentId": opened["documentId"], "revision": opened["revision"]}
        accepted(op="beginEdit", target=target, selection=caret(0))
        target["revision"] = accepted(op="replace", target=target, text="앞뒤")["outcome"]["revision"]
        insertion = caret(0, 1)
        accepted(op="setSelection", target=target, selection=insertion)
        for values in ({"width": 199}, {"height": 200_001}, {"shape": "unknown"}):
            invalid = {"command": "insertShape", "shape": "rectangle", "width": 7200, "height": 3600}
            invalid.update(values)
            try:
                result = call(op="executeCommand", target=target, command=invalid)
                assert not result["ok"], result
            except NativeCallError:
                # Unknown enum values are rejected by the FFI parser before queuing.
                assert values == {"shape": "unknown"}
            assert accepted(op="info")["info"]["revision"] == target["revision"]

        for kind, tag in (("rectangle", "rect"), ("ellipse", "ellipse"), ("line", "line")):
            edit = accepted(op="executeCommand", target=target,
                            command={"command": "insertShape", "shape": kind, "width": 7200, "height": 3600})
            outcome = edit["outcome"]
            assert outcome["documentChanged"] and outcome["historyChanged"] and outcome["selection"] == caret(2)
            target["revision"] = outcome["revision"]
            inspect(save(), tag, ["앞", "", "뒤"])
            reopened = worker.host.open_bytes(save("hwp"))
            try:
                prepared = worker.host.request(reopened, op="prepareSave", format="hwpx")
                inspect(worker.host.copy_buffer(prepared), tag, ["앞", "", "뒤"])
                worker.host.request(reopened, op="cancelSave", token=prepared["token"])
            finally:
                worker.host.call("close", reopened)
            undone = accepted(op="undo", target=target)["outcome"]
            target["revision"] = undone["revision"]
            assert undone["selection"] == insertion
            inspect(save(), None, ["앞뒤"])


        rectangle = accepted(op="executeCommand", target=target, command={
            "command": "insertShape", "shape": "rectangle", "width": 7200, "height": 3600,
        })["outcome"]
        target["revision"] = rectangle["revision"]
        address = {"section": 0, "paragraph": 1, "control": 0}

        def set_fill(properties):
            edited = accepted(op="executeCommand", target=target, command={
                "command": "updateShapeObject", "shape": address, "properties": properties,
            })["outcome"]
            target["revision"] = edited["revision"]

        set_fill({"fillType": "solid", "fillBgColor": 0x563412})
        set_fill({"fillType": "none"})
        for format in ("hwp", "hwpx"):
            handle = worker.host.open_bytes(save(format))
            try:
                revision = worker.host.request(handle, op="info")["revision"]
                details = worker.host.request(handle, op="shapeObject", expectedRevision=revision, address=address)
                assert details["shape"]["properties"]["fillType"] == "none", (format, details)
            finally:
                worker.host.call("close", handle)
        assert capabilities["shapeFillRemoval"]
        assert capabilities["shapeGradientFillCreation"]

        def pixels():
            info = accepted(op="info")["info"]
            proof = accepted(op="renderTiledRegion", target=target, page=0,
                             fontGeneration=info["fontGeneration"], scale=1,
                             region={"x": 0, "y": 0, "width": 512, "height": 512})
            return worker.copy_buffer(proof)

        before = pixels() if capabilities.get("renderTiledRegion") else None
        set_fill({"fillType": "gradient", "gradientAngle": 90})
        if before is not None:
            assert pixels() != before, "An authored gradient must be visible in Skia"
        for format in ("hwpx", "hwp"):
            handle = worker.host.open_bytes(save(format))
            try:
                preview = worker.host.request(handle, op="prepareSave", format="hwpx")
                with ZipFile(BytesIO(worker.host.copy_buffer(preview))) as package:
                    section = ElementTree.fromstring(package.read("Contents/section0.xml"))
                (gradient,) = [node for node in section.iter()
                               if node.tag.rsplit("}", 1)[-1] == "gradation"]
                assert gradient.get("angle") == "90", gradient.attrib
                stops = [node.get("value", "").upper() for node in gradient
                         if node.tag.rsplit("}", 1)[-1] == "color"]
                assert stops == ["#FFFFFF", "#000000"], (format, stops)
            finally:
                worker.host.call("close", handle)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--library", required=True)
    run(parser.parse_args().library)
