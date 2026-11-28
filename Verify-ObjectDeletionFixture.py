"""Verify the committed fixture and its exact click geometry after reopening HWPX."""

import argparse
from io import BytesIO
import json
import math
from pathlib import Path
import sys
from xml.etree import ElementTree
from zipfile import ZipFile

parser = argparse.ArgumentParser()
parser.add_argument("--tests", type=Path, required=True)
parser.add_argument("--library", required=True)
parser.add_argument("--fixture", type=Path, required=True)
parser.add_argument("--geometry", type=Path, required=True)
parser.add_argument("--evidence", type=Path, required=True)
args = parser.parse_args()
sys.path.insert(0, str(args.tests))
from native_picture_contract import NativeWorker, PARAGRAPH_NS

geometry = json.loads(args.geometry.read_text(encoding="utf-8"))
data = args.fixture.read_bytes()
with ZipFile(BytesIO(data)) as package:
    section = ElementTree.fromstring(package.read("Contents/section0.xml"))
    table, = section.findall(".//hp:tbl", PARAGRAPH_NS)
    assert (table.attrib["rowCnt"], table.attrib["colCnt"]) == ("1", "2")
    picture, = section.findall(".//hp:pic", PARAGRAPH_NS)
    assert picture.find("hp:sz", PARAGRAPH_NS).attrib["width"] == "7200"
    body = "".join(node.text or "" for node in section.findall("hp:p/hp:run/hp:t", PARAGRAPH_NS))
    cells = ["".join(node.text or "" for node in cell.findall(".//hp:t", PARAGRAPH_NS))
             for cell in table.findall("hp:tr/hp:tc", PARAGRAPH_NS)]
    assert body == "앞뒤" and cells == ["1", "이웃"], (body, cells)

def compare(actual, expected):
    assert actual and expected
    for field in ("x", "y", "width", "height"):
        assert math.isfinite(actual[field]) and abs(actual[field] - expected[field]) < 0.5, (actual, expected)
    assert actual["width"] > 0 and actual["height"] > 0

with NativeWorker(args.library) as worker:
    opened = worker.wait(worker.open_bytes(data))
    assert opened["ok"], opened
    target = {key: opened["info"][key] for key in ("documentId", "revision")}

    def call(op, **values):
        reply = worker.wait(worker.submit({"op": op, "target": target, **values}))
        assert reply["ok"], reply
        return reply

    snapshot = call("accessibility", request={
        "page": 0, "includeCellLayout": True,
        "maxDepth": 8, "maxNodes": 512, "maxTextBytes": 512 * 1024,
    })["snapshot"]
    cell, = [node for node in snapshot["nodes"] if node["text"] == "1" and node["start"]["cellPath"]]
    cell_bounds, = cell["pageBounds"]
    table_bounds = call("tableObject", page=0, position=cell["start"])["table"]["bounds"]
    box = geometry["picture"]
    hit = call("pictureObjectAt", page=0,
               x=box["x"] + box["width"] / 2, y=box["y"] + box["height"] / 2)["picture"]
    compare(table_bounds, geometry["table"])
    compare(cell_bounds, geometry["cell"])
    assert hit and not hit["address"].get("cellPath"), hit
    compare(hit["bounds"], box)
    center_y = cell_bounds["y"] + cell_bounds["height"] / 2
    assert table_bounds["y"] < center_y < table_bounds["y"] + table_bounds["height"]
    assert table_bounds["x"] + 1 < cell_bounds["x"] < table_bounds["x"] + table_bounds["width"]
    assert box["y"] >= table_bounds["y"] + table_bounds["height"], (box, table_bounds)

args.evidence.write_text(json.dumps({
    "status": "passed", "body": body, "cells": cells, "reopenedGeometry": {
        "table": table_bounds, "picture": hit["bounds"], "cell": cell_bounds,
    },
}, indent=2), encoding="utf-8")
