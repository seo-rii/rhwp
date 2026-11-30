#!/usr/bin/env python3
"""Exercise a cell-owned PDF rule through nested Native grid commands and both file formats.

The fixture uses the four authentic PNG crops of the 0.15 mm #336699 center
rule from pdf/issue7998/structure-borders/native-pen-blue.pdf. Its other rules
were separated into independent PDF strokes and the center vertical was drawn
as two collinear segments of one path. The imported four cell-owned crops,
resource and ownership records were retained inside an ordinary containing
table with a sibling. The other drawing controls were omitted from this fixture.
"""

import argparse
from io import BytesIO
from pathlib import Path
from xml.dom import minidom
from xml.etree import ElementTree as ET
from zipfile import ZipFile

from native_cell_paragraph_commands_contract import NativeWorker, call, contents

FIXTURE = Path(__file__).with_name("fixtures") / "nested-cell-retained-rule.hwpx"
METADATA = "META-INF/rhwp-cell-border-paint.bin"


def save(worker, target, fmt):
    prepared = call(worker, {"op": "prepareSave", "target": target, "format": fmt})
    result = worker.copy_buffer(prepared)
    call(worker, {"op": "cancelSave", "documentId": target["documentId"], "token": prepared["token"]})
    return result


def open_target(worker, data):
    result = worker.wait(worker.open_bytes(data))
    assert result["ok"], result
    return {k: result["info"][k] for k in ("documentId", "revision")}


def snapshot(data):
    with ZipFile(BytesIO(data)) as package:
        names = package.namelist()
        return {
            key: package.read(key)
            for key in names
            if key in (METADATA, "Contents/section0.xml", "Contents/header.xml") or key.startswith("BinData/")
        }


def cells(data):
    parts = snapshot(data)
    section = ET.fromstring(parts["Contents/section0.xml"])
    header = ET.fromstring(parts["Contents/header.xml"])
    outer, inner = section.findall(".//{*}tbl")
    fills = {entry.get("id"): entry for entry in header.findall(".//{*}borderFill")}
    rows = {}
    for c in inner.findall("./{*}tr/{*}tc"):
        address = c.find("{*}cellAddr")
        pos = int(address.get("rowAddr")), int(address.get("colAddr"))
        borders = fills[c.get("borderFillIDRef")]
        rows[pos] = [
            None if b.get("type") == "NONE" else (b.get("type"), b.get("color"), b.get("width"))
            for b in (borders.find("{*}" + side + "Border") for side in ("left", "right", "top", "bottom"))
        ]
    return outer, inner, rows


def landmarks(worker, target):
    return {text: start for _, start, _, text in contents(worker, target) if text}


def edit(worker, target, a, b, kind, **args):
    return worker.wait(
        worker.submit(
            {
                "op": "executeCommand",
                "target": target,
                "command": {
                    "command": "editTableGrid",
                    "selection": {"anchor": a, "focus": b},
                    "all": False,
                    "action": dict(kind=kind, **args),
                },
            }
        )
    )


def paint_sample(library, data, label="cell A"):
    """Measure on an unoccupied scanline across the selected cell's right edge."""
    with NativeWorker(library) as w:
        if not w.host.call("capabilities")["renderTiledRegion"]:
            return None
        t = open_target(w, data)
        pos = landmarks(w, t)[label]
        sel = call(
            w, {"op": "tableCellSelection", "target": t, "page": 0, "fontGeneration": 0, "anchor": pos}
        )["selection"]
        (box,) = sel["bounds"]
        x, y = box["x"] + box["width"], box["y"] + box["height"] / 2
        scale = 8
        tile = call(
            w,
            {
                "op": "renderTiledRegion",
                "target": t,
                "page": 0,
                "fontGeneration": 0,
                "scale": scale,
                "region": {"x": x - 3, "y": y - 1, "width": 6, "height": 2},
            },
        )
        pixels = w.copy_buffer(tile)
        stride = tile["stride"]
        row = pixels[(tile["height"] // 2) * stride :][: tile["width"] * 4]
        colors = [tuple(row[i : i + 4]) for i in range(0, len(row), 4)]
        assert (51, 102, 153, 255) in colors, colors
        weights = [(255 - r) / (255 - 51) for r, _, _, _ in colors]
        width = sum(weights) / scale
        center = (tile["originX"] + sum((i + 0.5) * v for i, v in enumerate(weights)) / sum(weights)) / scale
        assert abs(center - x) < 0.15, (center, x)
        assert abs(width - 0.15 * 96 / 25.4) < 0.13, width
        return width, center


def negative_fixture(data, variant):
    out = BytesIO()
    with ZipFile(BytesIO(data)) as src, ZipFile(out, "w") as dst:
        header = minidom.parseString(src.read("Contents/header.xml"))
        section = minidom.parseString(src.read("Contents/section0.xml"))
        outer, inner = section.getElementsByTagName("hp:tbl")
        target = inner.getElementsByTagName("hp:tc")[0]
        if variant == "incomplete":
            picture = target.getElementsByTagName("hp:pic")[0]
            picture.parentNode.removeChild(picture)
        elif variant == "scaled":
            outer.getElementsByTagName("hp:cellSz")[4].setAttribute("width", "16000")
        elif variant == "mixed-perimeter":
            (fills,) = header.getElementsByTagName("hh:borderFills")
            copied = next(
                f
                for f in fills.getElementsByTagName("hh:borderFill")
                if f.getAttribute("id") == target.getAttribute("borderFillIDRef")
            ).cloneNode(True)
            key = str(len(fills.getElementsByTagName("hh:borderFill")) + 1)
            copied.setAttribute("id", key)
            edge = copied.getElementsByTagName("hh:topBorder")[0]
            edge.setAttribute("type", "SOLID")
            edge.setAttribute("color", "#FF0000")
            fills.appendChild(copied)
            fills.setAttribute("itemCnt", key)
            target.setAttribute("borderFillIDRef", key)
        else:
            raise AssertionError(variant)
        for entry in src.infolist():
            doc = {"Contents/header.xml": header, "Contents/section0.xml": section}.get(entry.filename)
            dst.writestr(entry, doc.toxml(encoding="utf-8") if doc else src.read(entry))
    return out.getvalue()


def verify(library, renderer=None):
    source = FIXTURE.read_bytes()
    renderer = renderer or library
    original_ink = paint_sample(renderer, source)
    with NativeWorker(library) as w:
        t = open_target(w, source)
        seeds = [source, save(w, t, "hwp")]
    blue = ("SOLID", "#336699", "0.15 mm")
    for seed in seeds:
        for kind, focus, shape, options in (
            ("insertRowBelow", "cell A", (3, 2), {}),
            ("deleteRow", "cell A", (1, 2), {}),
            ("insertColumnRight", "cell A", (2, 3), {}),
            ("deleteColumn", "cell B", (2, 1), {}),
            ("merge", "cell B", (2, 2), {}),
            (
                "split",
                "cell A",
                (3, 2),
                {"rows": 2, "columns": 1, "equalRowHeight": True, "mergeFirst": False},
            ),
        ):
            with NativeWorker(library) as w:
                t = open_target(w, seed)
                pos = landmarks(w, t)
                start = pos["cell B"] if kind == "deleteColumn" else pos["cell A"]
                call(w, {"op": "beginEdit", "target": t, "selection": {"anchor": start, "focus": start}})
                baseline = snapshot(save(w, t, "hwpx"))
                assert int.from_bytes(baseline[METADATA][8:12], "little") == 4
                changed = edit(w, t, start, pos[focus], kind, **options)
                assert changed["ok"], (kind, changed)
                t["revision"] = changed["outcome"]["revision"]
                for fmt in ("hwp", "hwpx"):
                    out = save(w, t, fmt)
                    with NativeWorker(library) as reopened:
                        other = open_target(reopened, out)
                        captured = save(reopened, other, "hwpx")
                    parts = snapshot(captured)
                    outer, inner, styles = cells(captured)
                    assert METADATA not in parts and not inner.findall(".//{*}pic")
                    assert (int(inner.get("rowCnt")), int(inner.get("colCnt"))) == shape, (kind, shape)
                    assert (outer.get("rowCnt"), outer.get("colCnt")) == ("1", "2")
                    sibling = outer.findall("./{*}tr/{*}tc")[1]
                    assert "".join(p.text or "" for p in sibling.findall(".//{*}t")) == "sibling"
                    assert all(pen in (None, blue) for value in styles.values() for pen in value)
                    if kind == "merge":
                        assert styles[(0, 0)] == [None] * 4
                        assert styles[(1, 0)][1] == styles[(1, 1)][0] == blue
                    if kind == "insertRowBelow":
                        assert all(styles[(r, 0)][1] == styles[(r, 1)][0] == blue for r in range(3))
                        projected = paint_sample(renderer, captured)
                        if original_ink is not None:
                            assert (
                                abs(projected[0] - original_ink[0]) < 0.13
                                and abs(projected[1] - original_ink[1]) < 0.15
                            )
                t["revision"] = call(w, {"op": "undo", "target": t})["outcome"]["revision"]
                restored = snapshot(save(w, t, "hwpx"))
                assert restored[METADATA] == baseline[METADATA]
                assert restored["Contents/section0.xml"] == baseline["Contents/section0.xml"]
                assert {k: v for k, v in restored.items() if k.startswith("BinData/")} == {
                    k: v for k, v in baseline.items() if k.startswith("BinData/")
                }
                t["revision"] = call(w, {"op": "redo", "target": t})["outcome"]["revision"]
                assert METADATA not in snapshot(save(w, t, "hwpx"))
    for variant in ("incomplete", "scaled", "mixed-perimeter"):
        with NativeWorker(library) as w:
            t = open_target(w, negative_fixture(source, variant))
            pos = landmarks(w, t)
            a = pos["cell A"]
            b = pos["cell B"] if variant == "mixed-perimeter" else a
            call(w, {"op": "beginEdit", "target": t, "selection": {"anchor": a, "focus": a}})
            info = call(w, {"op": "info"})["info"]
            baseline = snapshot(save(w, t, "hwpx"))
            rejected = edit(w, t, a, b, "merge" if variant == "mixed-perimeter" else "insertRowBelow")
            assert not rejected["ok"], (variant, rejected)
            assert call(w, {"op": "info"})["info"] == info
            assert snapshot(save(w, t, "hwpx")) == baseline, variant
    return original_ink


if __name__ == "__main__":
    args = argparse.ArgumentParser()
    args.add_argument("--library", required=True)
    args.add_argument("--renderer-library")
    opts = args.parse_args()
    print(
        "PASS: nested retained border geometry, HWP and HWPX, undo/redo and rejected edits",
        verify(opts.library, opts.renderer_library),
    )
