#!/usr/bin/env python3
"""Exercise a cell-owned PDF rule through nested Native grid commands and both file formats.

Both fixtures derive from pdf/issue7998/structure-borders/native-pen-blue.pdf.
The center #336699 vertical was drawn as two collinear segments in one path,
the other rules as individual strokes. The positive PDF uses the actual HWP
0.15 mm print width (0.480 pt). The negative retains the original nominal PDF
0.15 mm (0.4251968503937008 pt). Both fixtures retain the four imported PNG
crops, their resource and ownership records inside a table with a sibling.
The other source drawing controls were omitted.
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
# Eight red-channel rounding steps shared by two antialiased edges at 8x.
# Each step equals 1/(255-51) of one device pixel of this blue rule.
INK_TOLERANCE = 8 / ((255 - 51) * 8)
# The serialized crop endpoints are integral HWPUNITs (96/7200 CSS px).
CENTER_TOLERANCE = 96 / 7200 + INK_TOLERANCE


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


def cell_right_edge(worker, target, position):
    selection = call(
        worker, {"op": "tableCellSelection", "target": target, "page": 0, "fontGeneration": 0, "anchor": position}
    )["selection"]
    (box,) = selection["bounds"]
    return box["x"] + box["width"], box["y"] + box["height"] / 2


def assert_first_edge(worker, target, expected):
    edge = cell_right_edge(worker, target, landmarks(worker, target)["cell A"])
    assert all(abs(a - b) <= CENTER_TOLERANCE for a, b in zip(expected, edge)), (expected, edge)


def check_followup_rows(worker, target, expected):
    # No source paint records remain after the first edit. The inline table
    # still shares a saved text line with "before", including after reopening.
    for kind, cell in (("insertRowBelow", "cell A"), ("deleteRow", "cell C")):
        pos = landmarks(worker, target)[cell]
        result = edit(worker, target, pos, pos, kind)
        assert result["ok"], (kind, result)
        target["revision"] = result["outcome"]["revision"]
        assert_first_edge(worker, target, expected)


def paint_sample(library, data, expected_width=0.64):
    """Measure on an unoccupied scanline across the selected cell's right edge."""
    with NativeWorker(library) as w:
        if not w.host.call("capabilities")["renderTiledRegion"]:
            return None
        t = open_target(w, data)
        pos = landmarks(w, t)["cell A"]
        x, y = cell_right_edge(w, t, pos)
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
        assert abs(center - x) <= CENTER_TOLERANCE, (center, x)
        assert abs(width - expected_width) <= INK_TOLERANCE, (width, expected_width)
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


def both_formats(library, data):
    with NativeWorker(library) as worker:
        target = open_target(worker, data)
        return (data, save(worker, target, "hwp"))


def verify(library, renderer=None):
    source = FIXTURE.read_bytes()
    renderer = renderer or library
    original_ink = paint_sample(renderer, source)
    off_grid = FIXTURE.with_name("nested-cell-nonmatching-pen.hwpx").read_bytes()
    original_off_grid = paint_sample(renderer, off_grid, 0.15 * 96 / 25.4)
    blue = ("SOLID", "#336699", "0.15 mm")
    for seed in both_formats(library, source):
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
                if kind == "insertRowBelow":
                    original_edge = cell_right_edge(w, t, start)
                changed = edit(w, t, start, pos[focus], kind, **options)
                assert changed["ok"], (kind, changed)
                t["revision"] = changed["outcome"]["revision"]
                if kind == "insertRowBelow":
                    # The untouched first row stays on its original text line, even before saving.
                    assert_first_edge(w, t, original_edge)
                for fmt in ("hwp", "hwpx"):
                    out = save(w, t, fmt)
                    with NativeWorker(library) as reopened:
                        other = open_target(reopened, out)
                        captured = save(reopened, other, "hwpx")
                        if kind == "insertRowBelow":
                            a = landmarks(reopened, other)["cell A"]
                            call(reopened, {"op": "beginEdit", "target": other, "selection": {"anchor": a, "focus": a}})
                            check_followup_rows(reopened, other, original_edge)
                    parts = snapshot(captured)
                    outer, inner, styles = cells(captured)
                    assert METADATA not in parts and not inner.findall(".//{*}pic")
                    assert (int(inner.get("rowCnt")), int(inner.get("colCnt"))) == shape, (kind, shape)
                    assert (outer.get("rowCnt"), outer.get("colCnt")) == ("1", "2")
                    sibling = outer.findall("./{*}tr/{*}tc")[1]
                    assert "".join(p.text or "" for p in sibling.findall(".//{*}t")) == "sibling"
                    for (row, col), pens in styles.items():
                        expected = [None] * 4
                        if kind != "merge" or row != 0:
                            expected[1 if col == 0 else 0] = blue
                        assert pens == expected, (kind, row, col, pens)
                    if kind == "insertRowBelow":
                        projected = paint_sample(renderer, captured)
                        if original_ink is not None:
                            assert (
                                abs(projected[0] - original_ink[0]) <= INK_TOLERANCE
                                and abs(projected[1] - original_ink[1]) <= CENTER_TOLERANCE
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
                if kind == "insertRowBelow":
                    check_followup_rows(w, t, original_edge)
                    for op in ("undo", "undo", "redo", "redo"):
                        t["revision"] = call(w, {"op": op, "target": t})["outcome"]["revision"]
                        assert_first_edge(w, t, original_edge)
                    for fmt in ("hwp", "hwpx"):
                        after = save(w, t, fmt)
                        with NativeWorker(library) as reopened:
                            assert_first_edge(reopened, open_target(reopened, after), original_edge)
                        if original_ink is not None:
                            _, center = paint_sample(renderer, after)
                            assert abs(center - original_ink[1]) <= CENTER_TOLERANCE
    for variant in ("incomplete", "scaled", "mixed-perimeter", "off-grid-pen"):
        variant_data = off_grid if variant == "off-grid-pen" else negative_fixture(source, variant)
        for seed in both_formats(library, variant_data):
            with NativeWorker(library) as w:
                t = open_target(w, seed)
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
    return {"source": original_ink, "nonmatching": original_off_grid, "promoted": projected}


if __name__ == "__main__":
    args = argparse.ArgumentParser()
    args.add_argument("--library", required=True)
    args.add_argument("--renderer-library")
    opts = args.parse_args()
    print(
        "PASS: nested retained border geometry, HWP and HWPX, undo/redo and rejected edits",
        verify(opts.library, opts.renderer_library),
    )
