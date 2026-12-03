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
    def test_index_marks_and_printed_index(self):
        with tempfile.TemporaryDirectory() as d:
            work = Path(d)
            run("export-hwpx", BLOCK, work / "source.hwpx")
            run("convert", work / "source.hwpx", work / "source.hwp")
            for ext in ("hwpx", "hwp"):
                src = work / ("source." + ext)
                original = src.read_bytes()
                marked = work / ("marked." + ext)
                result = call(src, marked, action="insert", kind="index", paragraph=1, term="한글", subterm="찾기")
                self.assertFalse(result.get("isError"), result)
                out = work / ("index." + ext)
                result = call(marked, out, action="generateIndex", kind="index")
                self.assertFalse(result.get("isError"), result)
                view = out
                if ext == "hwp":
                    view = work / "binary-index.hwpx"
                    run("export-hwpx", out, view)
                with ZipFile(view) as pkg:
                    root = ET.fromstring(pkg.read("Contents/section0.xml"))
                    self.assertEqual([n.text for n in root.iter(HP + "firstKey")], ["한글"])
                    self.assertEqual([n.text for n in root.iter(HP + "secondKey")], ["찾기"])
                    self.assertIn("한글 — 찾기  1", [n.text for n in root.iter(HP + "t")])
                self.assertEqual(src.read_bytes(), original)

    def test_native_hwp5_dates_references_and_number_series(self):
        with tempfile.TemporaryDirectory() as d:
            w = Path(d)
            # Canonical HWP5 source with a real Hancom block bookmark.
            run("export-hwpx", BLOCK, w / "source.hwpx")
            src = w / "source.hwp"
            run("convert", w / "source.hwpx", src)
            operations = [
                {"action": "insert", "kind": "date", "asOf": "2034-12-08"},
                {"action": "insert", "kind": "ref", "bookmark": "한", "display": "text"},
                {"action": "insert", "kind": "ref", "bookmark": "한", "display": "page"},
                {"action": "insert", "kind": "sequence", "sequenceName": "그림"},
                {"action": "insert", "kind": "sequence", "sequenceName": "표"},
                {"action": "insert", "kind": "sequence", "sequenceName": "그림"},
                {"action": "refresh", "kind": "date", "asOf": "2035-05-09"},
            ]
            ids = []
            current = src
            for i, op in enumerate(operations):
                out = w / f"edited-{i}.hwp"
                if op["action"] == "insert":
                    op["paragraph"] = 1
                result = call(current, out, **op)
                self.assertFalse(result.get("isError"), result)
                self.assertEqual(result["structuredContent"]["outputFormat"], "hwp5")
                if "fieldId" in result["structuredContent"]:
                    ids.append(str(result["structuredContent"]["fieldId"]))
                current = out
            run("export-hwpx", current, w / "final.hwpx")
            values = {identifier: value for _, identifier, _, value in fields(w / "final.hwpx")}
            self.assertEqual(values[ids[0]], "2035년 5월 9일")
            self.assertTrue(values[ids[1]])
            self.assertTrue(values[ids[2]].isdigit())
            self.assertEqual([values[i] for i in ids[3:]], ["1", "1", "2"])
            noop = w / "noop.hwp"
            self.assertEqual(call(current, noop, action="refresh", kind="sequence")["structuredContent"]["changedCount"], 0)
            self.assertEqual(noop.read_bytes(), current.read_bytes())
            noncanonical = w / "noncanonical.hwp"
            noncanonical.write_bytes(src.read_bytes() + bytes(512))
            refused = w / "refused.hwp"
            self.assertTrue(call(noncanonical, refused, action="insert", kind="date")["isError"])
            self.assertFalse(refused.exists())

    def test_sequence_refresh_across_sections_keeps_two_digit_run_styles(self):
        with tempfile.TemporaryDirectory() as d:
            w = Path(d)
            source, output = w / "source.hwpx", w / "output.hwpx"
            with ZipFile(SAMPLE) as a, ZipFile(source, "w") as b:
                for entry in a.infolist():
                    data = a.read(entry)
                    if entry.filename in ("Contents/section0.xml", "Contents/section1.xml"):
                        members = range(1, 10) if entry.filename.endswith("0.xml") else [10]
                        extras = []
                        for i in members:
                            identifier = 1234000 + i
                            start = (f'<hp:ctrl><hp:fieldBegin type="BOOKMARK" name="RHWP_SEQ_{i:024x}" id="{identifier}" editable="0" dirty="1">'
                                     '<hp:parameters cnt="2" name=""><hp:integerParam name="Prop">2</hp:integerParam>'
                                     '<hp:stringParam name="rhwp.Sequence.v1">도면</hp:stringParam></hp:parameters></hp:fieldBegin></hp:ctrl>')
                            cached = '<hp:t>9</hp:t></hp:run><hp:run charPrIDRef="1"><hp:t>9</hp:t>' if i == 10 else f'<hp:t>{i}</hp:t>'
                            extras.append(f'<hp:p id="0" paraPrIDRef="0" styleIDRef="0" pageBreak="0" columnBreak="0" merged="0">'
                                          f'<hp:run charPrIDRef="0">{start}{cached}<hp:ctrl><hp:fieldEnd beginIDRef="{identifier}"/></hp:ctrl></hp:run></hp:p>')
                        data = data.replace(b'</hs:sec>', ''.join(extras).encode() + b'</hs:sec>')
                    b.writestr(entry, data)
            self.assertEqual(call(source, output, action="refresh", kind="sequence")["structuredContent"]["refreshedCount"], 1)
            with ZipFile(source) as a, ZipFile(output) as b:
                for path in a.namelist():
                    if path != "Contents/section1.xml":
                        self.assertEqual(a.read(path), b.read(path))
                expected = a.read("Contents/section1.xml").replace(
                    b'<hp:t>9</hp:t></hp:run><hp:run charPrIDRef="1"><hp:t>9</hp:t>',
                    b'<hp:t>1</hp:t></hp:run><hp:run charPrIDRef="1"><hp:t>0</hp:t>')
                self.assertEqual(b.read("Contents/section1.xml"), expected)

    def test_named_sequences_follow_body_order_and_keep_unrelated_bookmarks(self):
        def replace_section(src, dst, mutate):
            with ZipFile(src) as a, ZipFile(dst, "w") as b:
                for entry in a.infolist():
                    data = a.read(entry)
                    if entry.filename == "Contents/section0.xml":
                        data = mutate(data.decode()).encode()
                    b.writestr(entry, data)

        def para(label):
            return (f'<hp:p id="0" paraPrIDRef="0" styleIDRef="0" pageBreak="0" columnBreak="0" merged="0">'
                    f'<hp:run charPrIDRef="1"><hp:t>{label}</hp:t></hp:run></hp:p>')

        def rows(path):
            with ZipFile(path) as z:
                root = ET.fromstring(z.read("Contents/section0.xml"))
            entries = []
            for p in root.findall(HP + "p"):
                for run_node in p.findall(HP + "run"):
                    begin = run_node.find(".//" + HP + "fieldBegin")
                    if begin is None: continue
                    name = begin.find(f".//{HP}stringParam[@name='rhwp.Sequence.v1']")
                    if name is None: continue
                    entries.append((name.text, begin.get("name"), begin.get("id"), run_node.get("charPrIDRef"),
                                    "".join(n.text or "" for n in run_node.findall(HP + "t"))))
            return entries

        with tempfile.TemporaryDirectory() as d:
            w = Path(d)
            user = ('<hp:ctrl><hp:bookmark name="사례"/></hp:ctrl>'
                    '<hp:ctrl><hp:fieldBegin id="21" type="BOOKMARK" name="RHWP_SEQ_aaaaaaaaaaaaaaaaaaaaaaaa" editable="0" dirty="1"/></hp:ctrl>'
                    '<hp:t>77</hp:t><hp:ctrl><hp:fieldEnd beginIDRef="21"/></hp:ctrl>')
            src = w / "source.hwpx"
            labels = ["Alpha", "Photo", "Beta", "Gamma"]
            extras = "".join(para(label) for label in labels) + para("일반").replace("</hp:run>", user + "</hp:run>")
            replace_section(DATE, src, lambda xml: xml.replace("</hs:sec>", extras + "</hs:sec>"))
            ordinary = fields(src)
            for idx, (label, series) in enumerate([("Beta", "사례"), ("Gamma", "사례"), ("Photo", "사진"), ("Alpha", "사례")]):
                out = w / f"insert-{idx}.hwpx"
                result = call(src, out, action="insert", kind="sequence", sequenceName=series, paragraph=2+labels.index(label))
                self.assertFalse(result.get("isError"), result)
                src = out
            initial = rows(src)
            self.assertEqual([(r[0], r[3], r[4]) for r in initial],
                             [("사례", "1", "1"), ("사진", "1", "1"), ("사례", "1", "2"), ("사례", "1", "3")])
            self.assertEqual(len({r[1] for r in initial}), 4)
            self.assertEqual([f for f in fields(src) if "rhwp.Sequence.v1" not in f[2]], ordinary)

            # Move a whole paragraph. The bookmark travels with its original number.
            reordered = w / "reordered.hwpx"
            def move(xml):
                first = xml.index(para("Alpha").split("<hp:t>")[0] + "<hp:t>Alpha")
                label = xml.index("<hp:t>Gamma</hp:t>")
                start, end = xml.rindex("<hp:p ", 0, label), xml.index("</hp:p>", label) + len("</hp:p>")
                return xml[:first] + xml[start:end] + xml[first:start] + xml[end:]
            replace_section(src, reordered, move)
            self.assertEqual([r[-1] for r in rows(reordered)], ["3", "1", "1", "2"])
            refreshed = w / "refreshed.hwpx"
            result = call(reordered, refreshed, action="refresh", kind="sequence", sequenceName="사례")
            self.assertEqual(result["structuredContent"]["refreshedCount"], 3)
            final = rows(refreshed)
            order = [3, 0, 1, 2]
            self.assertEqual([r[:4] for r in final], [initial[i][:4] for i in order])
            self.assertEqual([r[-1] for r in final], ["1", "2", "1", "3"])
            self.assertEqual([f for f in fields(refreshed) if "rhwp.Sequence.v1" not in f[2]], ordinary)
            with ZipFile(refreshed) as z:
                self.assertIn('<hp:bookmark name="사례"/>'.encode(), z.read("Contents/section0.xml"))
            roundtrip, stable = w / "native.hwpx", w / "stable.hwpx"
            run("edit", "insert-text", refreshed, "--section", "0", "--para", "0", "--offset", "0", "--text", "앞", "-o", roundtrip)
            self.assertEqual(call(roundtrip, stable, action="refresh", kind="sequence")["structuredContent"]["changedCount"], 0)
            self.assertEqual(stable.read_bytes(), roundtrip.read_bytes())
            svg = json.loads(run("export-svg", stable, "-o", w / "svg", "--json").stdout)
            visible = "".join(n.text or "" for p in svg["pages"] for n in ET.parse(p["path"]).iter() if n.tag.endswith("}text"))
            self.assertIn("Gamma1Alpha2Photo1Beta3", re.sub(r"\s", "", visible))
            for broken, mutate in [
                ("duplicate", lambda xml: xml.replace(final[0][1], final[1][1])),
                ("edited", lambda xml: xml.replace('<hp:t xmlns:hp="http://www.hancom.co.kr/hwpml/2011/paragraph">1</hp:t>', '<hp:t>보존할 글</hp:t>', 1)),
            ]:
                damaged, output = w / (broken + ".hwpx"), w / (broken + "-output.hwpx")
                replace_section(refreshed, damaged, mutate)
                result = call(damaged, output, action="refresh", kind="sequence")
                self.assertTrue(result.get("isError"), result)
                self.assertFalse(output.exists())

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
