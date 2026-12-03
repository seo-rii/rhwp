"""Test native DATE/CROSSREF records, bookmark ranges, pagination, and MCP stdio."""

import json
import os
import re
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from xml.etree import ElementTree as ET
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[2]
SERVER = ROOT / "scripts/hwpx_fields_mcp.pyz"
DATE = ROOT / "tests/fixtures/date_path_codes/hancom-date-path-codes.hwpx"
BLOCK = ROOT / "tests/fixtures/block_bookmarks/one-paragraph-block.hwp"
SAMPLE = ROOT / "samples/master-page-section-carry.hwpx"
BIN = os.environ.get("RHWP_BIN", "rhwp")
HP = "{http://www.hancom.co.kr/hwpml/2011/paragraph}"


def call(src, out, **args):
    req = {
        "jsonrpc": "2.0",
        "id": 1,
        "method": "tools/call",
        "params": {
            "name": "hwp_document_fields",
            "arguments": {"path": str(src), "output": str(out), **args},
        },
    }
    r = subprocess.run(
        [sys.executable, SERVER],
        input=json.dumps(req) + "\n",
        check=True,
        capture_output=True,
        text=True,
    )
    return json.loads(r.stdout)["result"]


def run(*args):
    return subprocess.run([BIN, *args], check=True, capture_output=True, text=True)


def fields(src):
    result = []
    with ZipFile(src) as z:
        for name in z.namelist():
            if not name.startswith("Contents/section") or not name.endswith(".xml"):
                continue
            root = ET.fromstring(z.read(name))
            for p in root.findall(HP + "p"):
                item = None
                for run in p.findall(HP + "run"):
                    for node in run:
                        begin = node.find(HP + "fieldBegin")
                        end = node.find(HP + "fieldEnd")
                        if begin is not None:
                            item = (
                                begin.get("type"),
                                begin.get("id"),
                                {n.get("name"): n.text for g in begin for n in g},
                                [],
                            )
                        elif item and node.tag == HP + "t":
                            item[3].append("".join(node.itertext()))
                        elif item and end is not None:
                            assert end.get("beginIDRef") == item[1]
                            result.append((*item[:3], "".join(item[3])))
                            item = None
    return result


class Fields(unittest.TestCase):
    def test_real_hancom_date_and_path_sibling(self):
        with tempfile.TemporaryDirectory() as d:
            w = Path(d)
            changed, inserted, reopened, refreshed = (
                w / (p + ".hwpx") for p in ["changed", "inserted", "reopened", "refreshed"]
            )
            before = fields(DATE)
            result = call(DATE, changed, action="refresh", kind="date", asOf="2030-04-05")
            self.assertFalse(result.get("isError"), result)
            after = fields(changed)
            self.assertEqual([f[:3] for f in before], [f[:3] for f in after])
            self.assertIn(("DATE", "2030년 4월 5일"), [(f[0], f[3]) for f in after])
            self.assertEqual([f for f in before if f[0] == "PATH"], [f for f in after if f[0] == "PATH"])
            with ZipFile(DATE) as a, ZipFile(changed) as b:
                for path in a.namelist():
                    if path != "Contents/section0.xml":
                        self.assertEqual(a.read(path), b.read(path))
            receipt = call(changed, inserted, action="insert", kind="date", asOf="2032-09-20")
            date_id = str(receipt["structuredContent"]["fieldId"])
            run("edit", "insert-text", inserted, "--text", "표지 ", "-o", reopened)
            self.assertFalse(
                call(reopened, refreshed, action="refresh", kind="date", asOf="2040-02-29").get(
                    "isError"
                )
            )
            date_fields = [f for f in fields(refreshed) if f[0] == "DATE"]
            self.assertEqual(len(date_fields), 2)
            self.assertIn(date_id, [f[1] for f in date_fields])
            for _, _, params, text in date_fields:
                self.assertEqual(params["DateFormat"], "YYYY년 M월 D일")
                self.assertEqual(text, "2040년 2월 29일")

    def test_text_reference_follows_real_block_bookmark(self):
        with tempfile.TemporaryDirectory() as d:
            w = Path(d)
            src, inserted, changed, refreshed, unchanged = (
                w / (k + ".hwpx") for k in ["source", "insert", "changed", "refresh", "noop"]
            )
            run("export-hwpx", BLOCK, src)
            receipt = call(
                src,
                inserted,
                action="insert",
                kind="ref",
                bookmark="한",
                display="text",
                paragraph=1,
                offset=1,
            )
            self.assertFalse(receipt.get("isError"), receipt)
            identifier = str(receipt["structuredContent"]["fieldId"])

            def reference(path):
                return next(f for f in fields(path) if f[0] == "CROSSREF" and f[1] == identifier)

            self.assertEqual(reference(inserted)[-1], "다라마")
            run(
                "edit",
                "insert-text",
                inserted,
                "--section",
                "0",
                "--para",
                "0",
                "--offset",
                "3",
                "--text",
                "X",
                "-o",
                changed,
            )
            self.assertEqual(reference(changed)[-1], "다라마")
            self.assertFalse(call(changed, refreshed, action="refresh", kind="ref").get("isError"))
            _, _, params, cache = reference(refreshed)
            self.assertEqual(cache, "다X라마")
            self.assertEqual(params["RefPath"], "?한;")
            self.assertEqual(params["RefType"], "TARGET_BOOKMARK")
            self.assertEqual(params["RefContentType"], "OBJECT_TYPE_NUMBER")
            self.assertEqual(params["Command"], "?한;6;1;0;0;")
            self.assertEqual(
                call(refreshed, unchanged, action="refresh")["structuredContent"]["changedCount"], 0
            )
            self.assertEqual(unchanged.read_bytes(), refreshed.read_bytes())
            bad = w / "failed.hwpx"
            self.assertTrue(
                call(src, bad, action="insert", kind="ref", bookmark="없는 책갈피")["isError"]
            )
            self.assertFalse(bad.exists())

            # A normal writer may remove an empty cached text node entirely.
            empty = w / "empty-cache.hwpx"
            recovered = w / "recovered-cache.hwpx"
            with ZipFile(changed) as src_zip, ZipFile(empty, "w") as dst_zip:
                for info in src_zip.infolist():
                    data = src_zip.read(info)
                    if info.filename == "Contents/section0.xml":
                        pattern = rb'(<hp:fieldBegin[^>]*type="CROSSREF"[^>]*>[\s\S]*?</hp:fieldBegin></hp:ctrl>)<hp:t[^>]*>[^<]*</hp:t>'
                        data, count = re.subn(pattern, rb"\1", data, count=1)
                        self.assertEqual(count, 1)
                    dst_zip.writestr(info, data)
            self.assertFalse(call(empty, recovered, action="refresh", kind="ref").get("isError"))
            self.assertEqual(reference(recovered)[3], "다X라마")

    def test_page_reference_follows_logical_page_numbers(self):
        with tempfile.TemporaryDirectory() as d:
            w = Path(d)
            src, inserted, restart, refreshed = (
                w / (k + ".hwpx") for k in ["source", "insert", "restart", "refresh"]
            )
            run(
                "edit",
                "add-bookmark",
                SAMPLE,
                "--section",
                "1",
                "--para",
                "0",
                "--name",
                "본문",
                "-o",
                src,
            )
            receipt = call(src, inserted, action="insert", kind="ref", display="page", bookmark="본문")
            self.assertFalse(receipt.get("isError"), receipt)
            self.assertEqual([f[-1] for f in fields(inserted) if f[0] == "CROSSREF"], ["2"])
            with ZipFile(inserted) as a, ZipFile(restart, "w") as b:
                for info in a.infolist():
                    data = a.read(info)
                    if info.filename == "Contents/section1.xml":
                        data = data.replace(
                            b'pageStartsOn="BOTH" page="0"', b'pageStartsOn="BOTH" page="23"'
                        )
                    b.writestr(info, data)
            self.assertFalse(call(restart, refreshed, action="refresh", kind="ref").get("isError"))
            ref = next(f for f in fields(refreshed) if f[0] == "CROSSREF")
            self.assertEqual(ref[-1], "23")
            self.assertEqual(ref[2]["RefContentType"], "OBJECT_TYPE_PAGE")
            self.assertEqual(ref[2]["Command"], "?본문;6;0;0;0;")
            svg = json.loads(run("export-svg", refreshed, "-o", w / "svg", "--json").stdout)
            text = "".join(
                n.text or "" for n in ET.parse(svg["pages"][0]["path"]).iter() if n.tag.endswith("}text")
            )
            self.assertIn("23", text)


if __name__ == "__main__":
    unittest.main()
