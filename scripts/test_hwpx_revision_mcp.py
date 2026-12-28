"""Run with python3 -m unittest discover -s scripts -p test_hwpx_revision_mcp.py."""
import hashlib
import io
import json
import os
from pathlib import Path
import subprocess
import shutil
import struct
import zlib
import sys
import tempfile
import unittest
import zipfile
from xml.etree import ElementTree as ET

from hwpx_revision_mcp import HEAD, PARA, Review, XmlPart, binary_inventory, body_review_anchors, hwp_records, patch_regular_streams, reply

HEADER = "Contents/header.xml"
SECTION = "Contents/section0.xml"
REAL = Path(__file__).resolve().parents[1] / "tests/fixtures/issue5169_tracked_visibility/issue5169_viewtext_changetracking.hwpx"


def compound_streams(path):
    executable = shutil.which("7zz") or shutil.which("7z")
    listing = subprocess.check_output([executable, "l", "-ba", "-slt", "-tCompound", "--", str(path)], text=True)
    names = [line[7:] for line in listing.splitlines() if line.startswith("Path = ")]
    return {n: subprocess.check_output([executable, "x", "-so", "-tCompound", "--", str(path), n])
            for n in names if "/" in n or n not in {"BinData", "BodyText", "ViewText", "Scripts", "DocOptions"}}


def package(section, records):
    header = f"""<hh:head xmlns:hh="{HEAD[:-1]}"><hh:refList>
<hh:charProperties><hh:charPr id="4"/><hh:charPr id="9"/></hh:charProperties>
<hh:paraProperties><hh:paraPr id="2"/><hh:paraPr id="7"/></hh:paraProperties>
<hh:trackChanges itemCnt="{len(records)}">{''.join(f'<hh:trackChange {r}/>' for r in records)}</hh:trackChanges>
<hh:trackChangeAuthors itemCnt="1"><hh:trackChangeAuthor id="8" name="서리"/></hh:trackChangeAuthors>
</hh:refList></hh:head>"""
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as z:
        z.writestr("mimetype", "application/hwp+zip")
        z.writestr(HEADER, header)
        z.writestr(SECTION, f'<hs:sec xmlns:hs="urn:test:section" xmlns:hp="{PARA[:-1]}">{section}</hs:sec>')
        z.writestr("BinData/image.png", b"independent payload")
    return buf.getvalue()


def span(kind, tc, text, identity=1, paraend=0):
    return (f'<hp:{kind}Begin Id="{identity}" TcId="{tc}"/>{text}'
            f'<hp:{kind}End Id="{identity}" TcId="{tc}" paraend="{paraend}"/>')


def body(text):
    return '<hp:p merged="0"><hp:run><hp:t>' + text + '</hp:t></hp:run></hp:p>'


def entry(data, name):
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        return z.read(name)


R1 = 'type="Insert" authorID="8" id="1" hide="0"'
R2 = 'type="Delete" authorID="8" id="2" hide="1"'


class Revisions(unittest.TestCase):
    def setUp(self):
        output = tempfile.TemporaryDirectory()
        self.addCleanup(output.cleanup)
        self.root = Path(output.name)
        self.independent = span("delete", 2, "이전 문구")
        self.source = package(body("왼쪽" + span("insert", 1, "새 &amp; 😀") + self.independent + "오른쪽"), [R1, R2])

    def decide(self, source, tc, decision):
        model = Review(source)
        output = self.root / f"{tc}-{decision}.hwpx"
        result = model.decide(tc, decision, model.sha, output)
        content = output.read_bytes()
        self.assertEqual(result["sha256"], Review(content).sha)
        with zipfile.ZipFile(io.BytesIO(source)) as z:
            for name in z.namelist():
                if name not in {HEADER, SECTION}:
                    self.assertEqual(z.read(name), entry(content, name))
        return content

    def test_preserve_manual_text_in_pending_source(self):
        tracked = body(span("insert",1,"변경"))
        source = package(tracked+body("일반 원본"),[R1])
        before = package(body("변경")+body("일반 원본"),[])
        after = package(body("변경")+body("새 &amp; 내용"),[])
        model, out = Review(source), self.root/"preserved.hwpx"
        r = model.preserve_edits(before,after,model.sha,out)
        self.assertEqual((r["count"],r["remaining"]),(1,1))
        self.assertEqual(entry(out.read_bytes(),SECTION),entry(source,SECTION).replace("일반 원본".encode(),"새 &amp; 내용".encode()))
        self.assertEqual(entry(out.read_bytes(),HEADER),entry(source,HEADER))
        self.assertEqual(Review(out.read_bytes()).list(0)["revisions"][0]["preview"],"변경")
        for invalid in [package(body("다른 제안")+body("일반 원본"),[]),
                        package(body("변경")+body("원본")+body("추가"),[]),
                        package(body("변경")+body("일반 원본"),[R1])]:
            with self.assertRaises(ValueError):
                model.preserve_edits(before,invalid,model.sha,self.root/"invalid.hwpx")
        self.assertFalse((self.root/"invalid.hwpx").exists())

    def test_preserve_identical_or_repaginated_projection_without_rewriting_source(self):
        tracked = body(span("insert",1,"변경"))
        line = '<hp:linesegarray><hp:lineseg vertpos="6840"/></hp:linesegarray>'
        original_p = body("별도 문단").replace('</hp:p>',line+'</hp:p>')
        before = package(body("변경")+original_p,[])
        self.assertNotEqual(before,self.source)
        after = package(body("변경")+original_p.replace('6840','6850'),[])
        model = Review(package(tracked+original_p,[R1]))
        for i,projection in enumerate((before,after)):
            out=self.root/f"untouched-{i}.hwpx"
            result=model.preserve_edits(before,projection,model.sha,out)
            self.assertEqual((result["count"],result["remaining"],result["sha256"]),(0,1,model.sha))
            self.assertEqual(out.read_bytes(),model.data)
        invalid = package(body("변경")+original_p.replace('<hp:run>','<hp:run charPrIDRef="9">'),[])
        with self.assertRaises(ValueError):
            model.preserve_edits(before,invalid,model.sha,self.root/"invalid.hwpx")

    def test_preserve_text_in_independent_formatted_runs(self):
        tracked = body(span("insert",1,"보류"))
        def paragraph(first,second):
            return f'<hp:p><hp:run charPrIDRef="4"><hp:t>{first}</hp:t></hp:run><hp:run charPrIDRef="9"><hp:t>{second}</hp:t></hp:run></hp:p>'
        source = package(tracked+paragraph("첫 &#x26; 글","둘째 &#x1F600; 문장"),[R1])
        original = paragraph("첫 &amp; 글","둘째 😀 문장")
        updated = paragraph("첫 &amp; 글!","둘째 😀 수정")
        before = package(body("보류")+original,[])
        after = package(body("보류")+updated,[])
        model = Review(source)
        out = self.root/"formatted.hwpx"
        model.preserve_edits(before,after,model.sha,out)
        self.assertEqual(entry(out.read_bytes(),SECTION),entry(source,SECTION).replace(" 글<".encode()," 글!<".encode()).replace(" 문장".encode()," 수정".encode()))
        for part in (HEADER,"BinData/image.png"):
            self.assertEqual(entry(out.read_bytes(),part),entry(source,part))
        for invalid in (updated.replace('charPrIDRef="9"','charPrIDRef="4"'),body("합쳐진 글")):
            with self.assertRaises(ValueError):
                model.preserve_edits(before,package(body("보류")+invalid,[]),model.sha,self.root/"invalid.hwpx")
        self.assertFalse((self.root/"invalid.hwpx").exists())

    def test_track_text_roundtrip_preserves_independent_changes_and_source_entities(self):
        source = package(body("원문 &#x26; 😀" + self.independent), [R2])
        model = Review(source)
        output = self.root / "proposal.hwpx"
        result = model.track_replacement(0, 0, "원문 & 😀", "원문 → ✨", 'A & "B"', model.sha, output)
        self.assertEqual((result["deleteId"], result["insertId"], result["remaining"]), ("3", "4", 3))
        proposal = output.read_bytes()
        listing = Review(proposal).list(0)["revisions"]
        self.assertEqual([(r["kind"], r["preview"]) for r in listing[1:]], [("Delete", "& 😀"), ("Insert", "→ ✨")])
        self.assertEqual(listing[1]["author"], 'A & "B"')
        self.assertEqual(entry(proposal, "BinData/image.png"), entry(source, "BinData/image.png"))
        for d1, d2, text in [("accept", "accept", "원문 → ✨"), ("reject", "reject", "원문 &#x26; 😀")]:
            intermediate = self.decide(proposal, "3", d1)
            final = self.decide(intermediate, "4", d2)
            self.assertIn((text + self.independent).encode(), entry(final, SECTION))
            self.assertEqual(Review(final).list(0)["total"], 1)

    def test_formatted_proposal_keeps_byte_exact_deleted_runs_and_uses_first_style(self):
        first = '<hp:run charPrIDRef="1"><hp:t>'
        second = '<hp:run charPrIDRef="2"><hp:t>'
        boundary = '</hp:t></hp:run>'
        text = '<hp:p>' + first + '앞 &#x26; 가' + boundary + second + '😀나 뒤' + boundary + '</hp:p>'
        original = package(text, [])
        model = Review(original)
        output = self.root / 'formatted.hwpx'
        result = model.track_replacement(0, 0, '& 가😀나', '& 새나', '서리', model.sha, output)
        proposal = output.read_bytes()
        delete, insert = result['deleteId'], result['insertId']
        self.assertEqual([x['preview'] for x in Review(proposal).list(0)['revisions']], ['가😀', '새'])
        accepted = self.decide(self.decide(proposal, delete, 'accept'), insert, 'accept')
        expected = entry(original, SECTION).replace('가'.encode(), '새'.encode()).replace('😀'.encode(), b'')
        self.assertEqual(entry(accepted, SECTION), expected)
        rejected = self.decide(self.decide(proposal, insert, 'reject'), delete, 'reject')
        self.assertEqual(entry(rejected, SECTION), entry(original, SECTION))

    def test_formatted_proposal_refuses_inline_controls_and_ambiguous_matches(self):
        for text, message in [('가<hp:tab/>나', 'contiguous'), ('가</hp:t></hp:run><hp:run><hp:t>나 가나', 'more than once')]:
            model = Review(package(body(text), []))
            with self.assertRaisesRegex(ValueError, message):
                model.track_replacement(0, 0, '가나', '다', '서리', model.sha, self.root / 'blocked.hwpx')
            self.assertFalse((self.root / 'blocked.hwpx').exists())

    def test_preserve_cell_edit_without_touching_pending_revisions_or_duplicate_text(self):
        tracked=body(span('insert',1,'변경'))
        def table(text, second='반복',protect='0'):
            def cell(value,col,prot):
                return (f'<hp:tc protect="{prot}"><hp:subList>'+body(value)+
                        f'</hp:subList><hp:cellAddr rowAddr="0" colAddr="{col}"/></hp:tc>')
            return '<hp:p><hp:run><hp:tbl><hp:tr>'+cell(text,0,protect)+cell(second,1,'0')+'</hp:tr></hp:tbl></hp:run></hp:p>'
        source=package(tracked+table('반복'),[R1])
        before=package(body('변경')+table('반복'),[])
        after=package(body('변경')+table('새 &amp; 작업'),[])
        model=Review(source)
        out=self.root/'cell.hwpx'
        info=model.preserve_edits(before,after,model.sha,out)
        self.assertEqual((info['count'],info['remaining']),(1,1))
        self.assertEqual(entry(out.read_bytes(),SECTION),entry(package(tracked+table('새 &amp; 작업'),[R1]),SECTION))
        self.assertEqual(entry(out.read_bytes(),HEADER),entry(source,HEADER))
        for data,changed in [(package(tracked+table('반복',protect='1'),[R1]),after),
                             (source,package(body('변경')+table('새',protect='1'),[]))]:
            model=Review(data)
            with self.assertRaises(ValueError):
                model.preserve_edits(before,changed,model.sha,self.root/'blocked.hwpx')
            self.assertFalse((self.root/'blocked.hwpx').exists())

    def test_track_cell_targets_the_anchor_and_inner_paragraph(self):
        table = ('<hp:tbl><hp:tr><hp:tc protect="0"><hp:subList>' + body('반복') + body('반복') +
                 '</hp:subList><hp:cellAddr rowAddr="0" colAddr="0"/></hp:tc>' +
                 '<hp:tc protect="1"><hp:subList>' + body('반복') +
                 '</hp:subList><hp:cellAddr rowAddr="0" colAddr="2"/></hp:tc></hp:tr></hp:tbl>')
        source = package('<hp:p><hp:run><hp:t>반복</hp:t>' + table + '</hp:run></hp:p>', [])
        model = Review(source)
        cell = dict(table=0, row=0, column=0, paragraph=1)
        output = self.root / 'cell.hwpx'
        result = model.track_replacement(0, 0, '반복', '목표', '서리', model.sha, output, cell)
        self.assertEqual(result['cell'], cell)
        proposal = output.read_bytes()
        final = self.decide(self.decide(proposal, result['deleteId'], 'accept'), result['insertId'], 'accept')
        self.assertEqual([n.text for n in ET.fromstring(entry(final, SECTION)).iter('{' + PARA + 't')],
                         ['반복', '반복', '목표', '반복'])
        final = self.decide(self.decide(proposal, result['deleteId'], 'reject'), result['insertId'], 'reject')
        self.assertEqual(entry(final, SECTION), entry(source, SECTION))
        for bad in [dict(table=1), dict(row=1), dict(column=1), dict(column=2), dict(paragraph=2), dict(paragraph=True)]:
            with self.assertRaises(ValueError):
                model.track_replacement(0, 0, '반복', '목표', '서리', model.sha, self.root / 'bad.hwpx', cell | bad)
        self.assertFalse((self.root / 'bad.hwpx').exists())

    def test_track_clean_anchor_insert_delete_and_refusals(self):
        source = package(body("왼쪽 &amp; 오른쪽"), [])
        # Hancom blank documents commonly omit both optional metadata collections.
        src = io.BytesIO()
        with zipfile.ZipFile(io.BytesIO(source)) as old, zipfile.ZipFile(src, "w") as out:
            for name in old.namelist():
                data = old.read(name)
                if name == HEADER:
                    start = data.index(b"<hh:trackChanges ")
                    end = data.index(b"</hh:trackChangeAuthors>") + len(b"</hh:trackChangeAuthors>")
                    data = data[:start] + data[end:]
                out.writestr(name, data)
        source = src.getvalue()
        for original, replacement, expected in [("왼쪽", "왼쪽 추가", (None, "1")), ("오른쪽", "", ("1", None))]:
            model = Review(source)
            path = self.root / (original + ".hwpx")
            res = model.track_replacement(0, 0, original, replacement, "서리", model.sha, path)
            self.assertEqual((res["deleteId"], res["insertId"]), expected)
            self.assertTrue(Review(path.read_bytes()).list(0)["revisions"][0]["canReject"])
        for data, text, error in [(self.source, "새", "overlaps"), (package(body("반복 반복"), []), "반복", "more than once")]:
            model = Review(data)
            with self.assertRaisesRegex(ValueError, error):
                model.track_replacement(0, 0, text, "대상", "서리", model.sha, self.root / "failed.hwpx")
            with self.assertRaisesRegex(ValueError, "Source changed"):
                model.track_replacement(0, 0, text, "대상", "서리", "old", self.root / "failed.hwpx")
        self.assertFalse((self.root / "failed.hwpx").exists())

    def test_each_decision_keeps_the_other_revision_and_mixed_text_exact(self):
        for tc, decision, expected in [
            ("1", "accept", "새 &amp; 😀"), ("1", "reject", ""),
            ("2", "accept", ""), ("2", "reject", "이전 문구"),
        ]:
            with self.subTest(tc=tc, decision=decision):
                output = self.decide(self.source, tc, decision)
                original_span = span("insert", 1, "새 &amp; 😀") if tc == "1" else self.independent
                wanted = entry(self.source, SECTION).decode().replace(original_span, expected).encode()
                self.assertEqual(entry(output, SECTION), wanted)
                remaining = Review(output).list(0)
                self.assertEqual(remaining["total"], 1)
                self.assertEqual(remaining["revisions"][0]["author"], "서리")
                self.assertEqual(remaining["revisions"][0]["preview"], "이전 문구" if tc == "1" else "새 & 😀")

    def test_crossing_ranges_and_cross_run_source_text(self):
        text = ('''<hp:insertBegin Id="1" TcId="1"/>가</hp:t></hp:run>'''
                '''<hp:run><hp:t><hp:deleteBegin Id="1" TcId="2"/>나'''
                '''<hp:insertEnd Id="1" TcId="1"/><hp:deleteEnd Id="1" TcId="2"/>''')
        source = package(body(text), [R1, R2])
        model = Review(source)
        listed = model.list(0)["revisions"]
        self.assertEqual(listed[0]["preview"], "가나")
        self.assertFalse(listed[0]["canReject"])
        self.assertFalse(listed[1]["canAccept"])
        self.assertTrue(listed[0]["canAccept"])
        with self.assertRaisesRegex(ValueError, "overlapping"):
            self.decide(source, "1", "reject")
        self.assertFalse((self.root / "1-reject.hwpx").exists())
        kept = self.decide(source, "1", "accept")
        self.assertEqual(Review(kept).list(0)["revisions"][0]["preview"], "나")

    def test_record_split_and_join_at_styled_text_boundaries(self):
        def propose(xml, original, replacement, tag):
            review = Review(package(xml, []))
            out = self.root / (tag + ".hwpx")
            receipt = review.track_replacement(0, 0, original, replacement, "Reviewer", review.sha, out)
            data = out.read_bytes()
            ident = receipt["deleteId"] or receipt["insertId"]
            self.assertTrue(Review(data).list(0)["revisions"][0]["locations"][0]["paragraphEnd"])
            return data, ident
        def visible(data):
            return ["".join(p.itertext()) for p in ET.fromstring(entry(data, SECTION))]
        split = body("앞&amp;뒤").replace('<hp:p ', '<hp:p id="42" pageBreak="1" ', 1).replace('<hp:run>', '<hp:run charPrIDRef="4">')
        for decision, expected in (("accept", ["앞&", "뒤"]), ("reject", ["앞&뒤"])):
            data, tc = propose(split, "앞&뒤", "앞&\n뒤", "split-" + decision)
            result = self.decide(data, tc, decision)
            self.assertEqual(visible(result), expected)
            if decision == "accept":
                self.assertIn(b'pageBreak="0"', entry(result, SECTION))
                self.assertEqual(entry(result, SECTION).count(b'charPrIDRef="4"'), 2)
                self.assertEqual(entry(result, SECTION).count(b'id="42"'), 1)
        xml = body("앞&amp;") + body("뒤").replace('<hp:run>', '<hp:run charPrIDRef="9">')
        for decision, expected in (("accept", ["앞&뒤"]), ("reject", ["앞&", "뒤"])):
            # Each decision writes a new file.
            (self.root / f"1-{decision}.hwpx").unlink()
            data, tc = propose(xml, "&\n뒤", "&뒤", "join-" + decision)
            self.assertEqual(visible(self.decide(data, tc, decision)), expected)
        for source, original, replacement in [(xml, "앞\n뒤", "앞뒤"), (xml, "&\n뒤", "새글"),
                                              (body("앞") + body(span("insert", 1, "뒤")), "앞\n뒤", "앞뒤")]:
            review = Review(package(source, [R1] if "insertBegin" in source else []))
            with self.assertRaises(ValueError):
                review.track_replacement(0, 0, original, replacement, "Reviewer", review.sha, self.root / "unsupported.hwpx")
        self.assertFalse((self.root / "unsupported.hwpx").exists())

    def test_paragraph_mark_resolution_reflows_and_preserves_tracked_neighbour(self):
        first = body("앞" + span("delete", 2, "", paraend=1)).replace('</hp:p>', '<hp:linesegarray/></hp:p>')
        second = body(span("insert", 1, "뒤")).replace('merged="0"', 'merged="1"')
        source = package(first + second, [R1, R2])
        for decision, count in [("accept", 1), ("reject", 2)]:
            result = self.decide(source, "2", decision)
            xml = ET.fromstring(entry(result, SECTION))
            paragraphs = xml.findall("{" + PARA + "p")
            self.assertEqual(len(paragraphs), count)
            self.assertEqual("".join(xml.itertext()), "앞뒤")
            self.assertEqual(Review(result).list(0)["revisions"][0]["preview"], "뒤")
            self.assertNotIn(b"linesegarray", entry(result, SECTION))
            if count == 2:
                self.assertEqual(paragraphs[1].get("merged"), "0")

    def test_formatting_retains_current_or_restores_previous_style(self):
        para = '<hp:p paraPrIDRef="7" paraTcId="4"><hp:run charPrIDRef="9" charTcId="3"><hp:t>본문</hp:t></hp:run></hp:p>'
        source = package(para, ['type="CharShape" id="3" charshapeID="4"', 'type="ParaShape" id="4" parashapeID="2"'])
        for tc, prev, curr, attr in [("3", "4", "9", "charPrIDRef"), ("4", "2", "7", "paraPrIDRef")]:
            for decision in ["accept", "reject"]:
                result = self.decide(source, tc, decision)
                self.assertIn(f'{attr}="{curr if decision == "accept" else prev}"'.encode(), entry(result, SECTION))
                self.assertEqual(Review(result).list(0)["revisions"][0]["spanCount"], 1)

    def test_hash_mismatch_overwrite_and_dtd_leave_no_new_output(self):
        review = Review(self.source)
        target = self.root / "new.hwpx"
        with self.assertRaisesRegex(ValueError, "changed"):
            review.decide("1", "accept", "wrong", target)
        self.assertFalse(target.exists())
        target.write_bytes(b"do not overwrite")
        with self.assertRaises(FileExistsError):
            review.decide("1", "accept", review.sha, target)
        self.assertEqual(target.read_bytes(), b"do not overwrite")
        with self.assertRaises(ValueError):
            XmlPart(b'<!DOCTYPE x [<!ENTITY y "foo">]><x>&y;</x>')

    @unittest.skipUnless(shutil.which("7zz") or shutil.which("7z"), "HWP5 CFB reader requires 7-Zip")
    def test_hwp5_viewtext_before_visibility_projection(self):
        binary = REAL.parents[3] / "samples/issue5169_viewtext_changetracking.hwp"
        origin = binary.read_bytes()
        listing = binary_inventory(origin, 0)
        self.assertEqual((listing["total"], listing["nextOffset"]), (229, 20))
        item = listing["revisions"][0]
        self.assertEqual((item["kind"], item["preview"], item["author"]), ("Delete", "제도", "400"))
        self.assertEqual(item["locations"][0]["part"], "ViewText/Section0")
        self.assertTrue(item["hidden"])
        self.assertFalse(item["canAccept"] or item["canReject"])
        self.assertEqual(binary.read_bytes(), origin)

    @unittest.skipUnless(shutil.which("7zz") or shutil.which("7z"), "HWP5 CFB reader requires 7-Zip")
    def test_hwp5_accepts_neutral_last_insert_and_preserves_other_streams(self):
        binary = REAL.parents[3] / "samples/issue5169_viewtext_changetracking.hwp"
        original = binary.read_bytes()
        baseline = binary_inventory(original, 220)
        self.assertTrue(baseline["revisions"][-1]["canAccept"])
        self.assertEqual([r["id"] for r in baseline["revisions"] if r["canReject"]], ["221", "222", "223", "224", "225", "226", "227", "229"])
        out = self.root / "resolved.hwp"
        args = {"path": str(binary), "id": "229", "decision": "accept", "expectedSha256": baseline["sha256"], "output": str(out)}

        def run(**overrides):
            return reply({"method": "tools/call", "params": {"name": "hwp_decide_revision", "arguments": args | overrides}})

        for bad in [{"id": "228"}, {"decision": "invalid"}, {"expectedSha256": "stale"},
                    {"output": str(self.root / "wrong.hwpx")}]:
            self.assertTrue(run(**bad)["isError"])
        self.assertFalse(out.exists())
        res = json.loads(run()["content"][0]["text"])
        self.assertEqual((res["id"], res["remaining"]), ("229", 228))
        self.assertEqual(res["sha256"], hashlib.sha256(out.read_bytes()).hexdigest())
        self.assertTrue(run()["isError"])
        self.assertEqual(binary.read_bytes(), original)
        before, after = compound_streams(binary), compound_streams(out)
        self.assertEqual(set(before), set(after))
        self.assertEqual({n for n in before if before[n] != after[n]}, {"DocInfo", "ViewText/Section0"})
        for offset in range(0, 228, 20):
            old = binary_inventory(original, offset)["revisions"]
            new = binary_inventory(out.read_bytes(), offset)["revisions"]
            def source_fields(revision):
                return {k: v for k, v in revision.items() if k not in {"canAccept", "canReject", "acceptReason", "rejectReason"}}
            self.assertEqual([source_fields(r) for r in old if r["id"] != "229"], [source_fields(r) for r in new])
        # In DocInfo only the final metadata record and the corresponding count may change.
        pairs = [[(t, lvl, r) for t, lvl, r in hwp_records(zlib.decompress(x["DocInfo"], -15))] for x in (before, after)]
        old, new = pairs
        last = max(i for i, (t, _, _) in enumerate(old) if t == 96)
        old.pop(last)
        idx = next(i for i, (t, _, _) in enumerate(old) if t == 17)
        tag, lvl, data = old[idx]
        old[idx] = (tag, lvl, data[:64] + (228).to_bytes(4, "little") + data[68:])
        self.assertEqual(old, new)
        # All UTF-16 original text remains, including hidden independent revisions.
        for tag in (67, 68, 69):
            self.assertEqual(*[[r for t, _, r in hwp_records(zlib.decompress(x["ViewText/Section0"], -15)) if t == tag]
                               for x in (before, after)])

    @unittest.skipUnless(shutil.which("7zz") or shutil.which("7z"), "HWP5 CFB reader requires 7-Zip")
    def test_hwp5_format_and_text_acceptance_preserves_ranges_styles_and_visible_pages(self):
        binary = REAL.parents[3] / "samples/issue5169_viewtext_changetracking.hwp"
        data = binary.read_bytes()
        def records(streams, name):
            return list(hwp_records(zlib.decompress(streams[name], -15)))
        def ranges(streams):
            paragraph = -1
            results = []
            for tag, _, raw in records(streams, "ViewText/Section0"):
                if tag == 66:
                    paragraph += 1
                if tag == 70:
                    results.extend((paragraph, *span) for span in struct.iter_unpack("<III", raw))
            return results
        before = compound_streams(binary)
        cli = os.environ.get("RHWP_BIN")
        if cli:
            folder = self.root / "original"
            subprocess.run([cli, "export-svg", str(binary), "-o", str(folder)], capture_output=True, check=True)
            baseline = [p.read_bytes() for p in sorted(folder.glob("*.svg"))]
            self.assertEqual(len(baseline), 6)
        for tc in (10, 15, 222):  # character style, paragraph style, text insertion
            out = self.root / f"accepted-{tc}.hwp"
            result = reply({"method": "tools/call", "params": {"name": "hwp_decide_revision",
                            "arguments": {"path": str(binary), "id": str(tc), "decision": "accept", "output": str(out),
                                          "expectedSha256": hashlib.sha256(data).hexdigest()}}})
            self.assertEqual(json.loads(result["content"][0]["text"])["remaining"], 228)
            after = compound_streams(out)
            self.assertEqual({n for n in before if after[n] != before[n]}, {"DocInfo", "ViewText/Section0"})
            old = [r for tag, _, r in records(before, "DocInfo") if tag == 96]
            new = [r for tag, _, r in records(after, "DocInfo") if tag == 96]
            self.assertEqual(new, old[:tc - 1] + old[tc:])
            expected = []
            for p, left, right, key in ranges(before):
                ident, kind = key & 0xffffff, key >> 24
                if kind in (16, 17, 18, 19):
                    if ident == tc:
                        continue
                    key -= int(ident > tc)
                expected.append((p, left, right, key))
            self.assertEqual(ranges(after), expected)
            for tag in (67, 68, 69):
                self.assertEqual([r for t, _, r in records(before, "ViewText/Section0") if tag == t],
                                 [r for t, _, r in records(after, "ViewText/Section0") if tag == t])
            if cli:
                destination = self.root / out.stem
                subprocess.run([cli, "export-svg", str(out), "-o", str(destination)], capture_output=True, check=True)
                self.assertEqual([p.read_bytes() for p in sorted(destination.glob("*.svg"))], baseline)

    @unittest.skipUnless(shutil.which("7zz") or shutil.which("7z"), "HWP5 CFB reader requires 7-Zip")
    def test_hwp5_accept_and_reject_hidden_cell_deletion(self):
        source = REAL.parents[3] / "samples/issue5169_viewtext_changetracking.hwp"
        data = source.read_bytes()
        before = compound_streams(source)
        def texts(streams, name):
            return [payload for tag, _, payload in hwp_records(zlib.decompress(streams[name], -15)) if tag == 67]
        for decision in ("accept", "reject"):
            out = self.root / (decision + ".hwp")
            args = {"path": str(source), "id": "11", "decision": decision, "output": str(out),
                    "expectedSha256": hashlib.sha256(data).hexdigest()}
            reply_data = reply({"method": "tools/call", "params": {"name": "hwp_decide_revision", "arguments": args}})
            self.assertEqual(json.loads(reply_data["content"][0]["text"])["remaining"], 228)
            after = compound_streams(out)
            changed = {n for n in before if before[n] != after[n]}
            expected = {"ViewText/Section0", "DocInfo"}
            if decision == "reject":
                expected.add("BodyText/Section0")
            self.assertEqual(changed, expected)
            modified = "ViewText/Section0" if decision == "accept" else "BodyText/Section0"
            unchanged = "BodyText/Section0" if decision == "accept" else "ViewText/Section0"
            self.assertEqual(texts(before, unchanged), texts(after, unchanged))
            pairs = list(zip(texts(before, modified), texts(after, modified), strict=True))
            [(old, new)] = [(a, b) for a, b in pairs if a != b]
            shorter, longer = (new, old) if decision == "accept" else (old, new)
            word = "제안".encode("utf-16-le")
            self.assertTrue(any(shorter[:i] + word + shorter[i:] == longer
                                for i in range(0, len(shorter) + 1, 2)))
            if os.environ.get("RHWP_BIN"):
                render = self.root / (decision + "-pages")
                subprocess.run([os.environ["RHWP_BIN"], "export-svg", str(out), "-o", str(render)], capture_output=True, check=True)
                pages = [p.read_bytes() for p in sorted(render.glob("*.svg"))]
                if decision == "accept":
                    original = self.root / "original-pages"
                    subprocess.run([os.environ["RHWP_BIN"], "export-svg", str(source), "-o", str(original)], capture_output=True, check=True)
                    baseline = [p.read_bytes() for p in sorted(original.glob("*.svg"))]
                    self.assertEqual(len(baseline), 6)
                    self.assertEqual(pages, baseline)
                else:
                    self.assertEqual(sum(a != b for a, b in zip(pages, baseline, strict=True)), 1)

    @unittest.skipUnless(shutil.which("7zz") or shutil.which("7z"), "HWP5 CFB reader requires 7-Zip")
    def test_record_native_hwp5_replacement_and_resolve_both_outcomes(self):
        source = REAL.parents[3] / "samples/issue5169_viewtext_changetracking.hwp"
        original = source.read_bytes()
        def tool(name, **args):
            return reply({"method": "tools/call", "params": {"name": name, "arguments": args}})
        def contents(result):
            self.assertFalse(result.get("isError"), result)
            return json.loads(result["content"][0]["text"])
        proposal = self.root / "proposal.hwp"
        args = {"path": str(source), "output": str(proposal), "section": 0, "paragraph": 21,
                "original": "연구의 필요성", "replacement": "조사의 필요성", "author": "교정팀",
                "expectedSha256": hashlib.sha256(original).hexdigest()}
        for overrides in ({"expectedSha256": "stale"}, {"paragraph": 0}, {"original": "없는 문구"},
                          {"cell": {"table": 0, "row": 0, "column": 0, "paragraph": 0}}):
            self.assertTrue(tool("hwp_track_text_replacement", **(args | overrides))["isError"])
            self.assertFalse(proposal.exists())
        result = contents(tool("hwp_track_text_replacement", **args))
        self.assertEqual((result["remaining"], result["deleteId"], result["insertId"]), (231, "230", "231"))
        proposed = proposal.read_bytes()
        fresh = binary_inventory(proposed, 229)
        self.assertEqual([(item["kind"], item["preview"], item["author"]) for item in fresh["revisions"]],
                         [("Delete", "연구", "교정팀"), ("Insert", "조사", "교정팀")])
        before = compound_streams(source)
        after = compound_streams(proposal)
        self.assertEqual({k for k in before if before[k] != after[k]}, {"BodyText/Section0", "ViewText/Section0", "DocInfo"})
        self.assertEqual(source.read_bytes(), original)
        def final_paragraph(file):
            raw = zlib.decompress(compound_streams(file)["BodyText/Section0"], -15)
            return [r for t, l, r in hwp_records(raw) if (t, l) == (67, 1)]
        base = final_paragraph(source)
        for decision in ("accept", "reject"):
            current, digest = proposal, result["sha256"]
            for ident in ("231", "230"):
                out = self.root / f"{decision}-{ident}.hwp"
                receipt = contents(tool("hwp_decide_revision", path=str(current), output=str(out), id=ident,
                                        expectedSha256=digest, decision=decision))
                current, digest = out, receipt["sha256"]
            self.assertEqual(receipt["remaining"], 229)
            outcome = final_paragraph(current)
            if decision == "reject":
                self.assertEqual(outcome, base)
            else:
                [(prior, accepted)] = [(a, b) for a, b in zip(base, outcome, strict=True) if a != b]
                self.assertEqual(accepted, prior.replace("연구".encode("utf-16-le"), "조사".encode("utf-16-le")))
            for offset in range(0, 229, 20):
                old = binary_inventory(original, offset, include_capabilities=False)["revisions"]
                new = binary_inventory(current.read_bytes(), offset, include_capabilities=False)["revisions"]
                self.assertEqual(old, new)

    @unittest.skipUnless(shutil.which("7zz") or shutil.which("7z"), "HWP5 CFB reader requires 7-Zip")
    def test_record_and_resolve_hwp5_with_trailing_character_style(self):
        original = REAL.parents[3]/"samples/issue5169_viewtext_changetracking.hwp"
        def call(name, **args):
            result = reply({"method":"tools/call","params":{"name":name,"arguments":args}})
            self.assertFalse(result.get("isError"),result)
            return json.loads(result["content"][0]["text"])
        before = compound_streams(original)
        proposal = self.root/"styled-proposal.hwp"
        result = call("hwp_track_text_replacement",path=str(original),section=0,paragraph=91,original="개인별",
                      replacement="개별😀참여자",author="서식 검토",output=str(proposal),
                      expectedSha256=hashlib.sha256(original.read_bytes()).hexdigest())
        self.assertEqual(result["remaining"],231)
        for decision in ("reject","accept"):
            current,digest = proposal,result["sha256"]
            for key in ("insertId","deleteId"):
                out = self.root/f"{decision}-{key}.hwp"
                response = call("hwp_decide_revision",path=str(current),id=result[key],expectedSha256=digest,
                                decision=decision,output=str(out))
                current,digest = out,response["sha256"]
            self.assertEqual(response["remaining"],229)
            edited = compound_streams(current)
            for n in ("ViewText/Section0","BodyText/Section0"):
                old,new = [list(hwp_records(zlib.decompress(stream,-15))) for stream in (before[n],edited[n])]
                self.assertEqual(len(old),len(new))
                changes = [(a,b) for a,b in zip(old,new) if a!=b]
                if decision=="reject":
                    self.assertEqual(changes,[])
                else:
                    self.assertEqual([a[0] for a,b in changes],[66,67,68])
                    self.assertEqual(changes[1][1][2],"참여인력 개별😀참여자 이력사항\r".encode("utf-16-le"))
                    self.assertEqual(list(struct.iter_unpack("<II",changes[2][1][2])),[(0,62),(17,48)])
            for n in before.keys()-{"ViewText/Section0","BodyText/Section0","DocInfo"}:
                self.assertEqual(before[n],edited[n])

    def assert_binary_paragraph_edit(self, before, after, old, new, level=0, styles=None):
        # The fixture carries a saved line only in ViewText. All records
        # outside the edited paragraph must be byte-exact in both streams.
        previous = list(hwp_records(zlib.decompress(before, -15)))
        current = list(hwp_records(zlib.decompress(after, -15)))
        index = previous.index((67, level+1, (old+"\r").encode("utf-16-le")))
        tag, depth, original = previous[index-1]
        self.assertEqual((tag, depth), (66, level))
        self.assertEqual(previous[index+1][:2], (68, level+1))
        header = bytearray(original)
        text = (new+"\r").encode("utf-16-le")
        units = len(text)//2 | (int.from_bytes(original[:4], "little") & 0x80000000)
        struct.pack_into("<I",header,0,units)
        struct.pack_into("<H",header,16,0)
        expected = [(66,level,bytes(header))]
        if new:
            expected.append((67,level+1,text))
        expected.append(previous[index+1] if styles is None else (68,level+1,styles))
        end = index+2
        if previous[end][:2] == (69,level+1):
            end += 1
        self.assertEqual(current, previous[:index-1]+expected+previous[end:])

    @unittest.skipUnless(os.environ.get("RHWP_BIN"), "Binary projection test requires the native CLI")
    def test_preserve_binary_manual_edit_without_changing_author_or_revision_streams(self):
        source = REAL.parents[3]/"samples/issue5169_viewtext_changetracking.hwp"
        before, after = self.root/"before.hwpx", self.root/"after.hwpx"
        subprocess.run([os.environ["RHWP_BIN"],"export-hwpx",source,before],capture_output=True,check=True)
        untouched = self.root/"untouched.hwp"
        check = reply({"method":"tools/call","params":{"name":"hwp_preserve_revision_text_edits","arguments":{
            "path":str(source),"before":str(before),"after":str(before),"output":str(untouched),
            "expectedSha256":hashlib.sha256(source.read_bytes()).hexdigest()}}})
        self.assertFalse(check.get("isError"),check)
        self.assertEqual(json.loads(check["content"][0]["text"])["count"],0)
        self.assertEqual(untouched.read_bytes(),source.read_bytes())
        def edit(old,new):
            with zipfile.ZipFile(before) as src, zipfile.ZipFile(after,"w") as dst:
                for item in src.infolist():
                    data = src.read(item)
                    if item.filename==SECTION:
                        self.assertEqual(data.count(old.encode()),1)
                        data=data.replace(old.encode(),new.encode())
                        # Studio refreshes cached line positions in unchanged paragraphs too.
                        data=data.replace(b'vertpos="6840"',b'vertpos="6841"')
                    dst.writestr(item,data)
        old = "1. 연구의 필요성 및 목적"
        original = compound_streams(source)
        for index, new in enumerate(("1. 조사의 필요성 및 목적", "", "줄 바꿈이 필요한 연구 목적 " * 12)):
            with self.subTest(replacement=index):
                out = self.root/f"manual-{index}.hwp"
                edit(old,new)
                args={"path":str(source),"before":str(before),"after":str(after),"output":str(out),
                      "expectedSha256":hashlib.sha256(source.read_bytes()).hexdigest()}
                result=reply({"method":"tools/call","params":{"name":"hwp_preserve_revision_text_edits","arguments":args}})
                self.assertFalse(result.get("isError"),result)
                self.assertEqual(json.loads(result["content"][0]["text"])["remaining"],229)
                modified = compound_streams(out)
                self.assertEqual({n for n in original if original[n]!=modified[n]},{"BodyText/Section0","ViewText/Section0"})
                for name in ("BodyText/Section0","ViewText/Section0"):
                    self.assert_binary_paragraph_edit(original[name],modified[name],old,new)

    @unittest.skipUnless(os.environ.get("RHWP_BIN"), "The binary run projection needs the native CLI")
    def test_preserve_binary_formatted_text_and_move_run_boundaries_in_both_views(self):
        source = REAL.parents[3]/"samples/issue5169_viewtext_changetracking.hwp"
        before, after, out = [self.root/name for name in ("formatted-before.hwpx","formatted-after.hwpx","formatted.hwp")]
        subprocess.run([os.environ["RHWP_BIN"],"export-hwpx",source,before],capture_output=True,check=True)
        with zipfile.ZipFile(before) as src, zipfile.ZipFile(after,"w") as dst:
            for item in src.infolist():
                data = src.read(item)
                if item.filename == SECTION:
                    xml = XmlPart(data)
                    p = [p for p in xml.elements[0].children if p.name == PARA+"p"][91]
                    runs = [r for r in p.children if r.name == PARA+"run"]
                    self.assertEqual([r.attrs["charPrIDRef"] for r in runs],["62","48"])
                    text = runs[0].children[0]
                    self.assertEqual(xml.data[text.body:text.close].decode(),"참여인력 개인별 이력사항")
                    data = xml.patch([(text.close,text.close,"😀 ".encode())])
                dst.writestr(item,data)
        args = {"path":str(source),"before":str(before),"after":str(after),"output":str(out),
                "expectedSha256":hashlib.sha256(source.read_bytes()).hexdigest()}
        result = reply({"method":"tools/call","params":{"name":"hwp_preserve_revision_text_edits","arguments":args}})
        self.assertFalse(result.get("isError"),result)
        self.assertEqual(json.loads(result["content"][0]["text"])["remaining"],229)
        orig, edited = compound_streams(source), compound_streams(out)
        self.assertEqual({name for name in orig if orig[name] != edited[name]},{"ViewText/Section0","BodyText/Section0"})
        for name in ("ViewText/Section0","BodyText/Section0"):
            self.assert_binary_paragraph_edit(orig[name], edited[name], "참여인력 개인별 이력사항",
                                              "참여인력 개인별 이력사항😀 ", styles=struct.pack("<IIII",0,62,16,48))

    @unittest.skipUnless(os.environ.get("RHWP_BIN"), "The binary run projection needs the native CLI")
    def test_preserve_two_populated_character_runs_and_verify_native_style_ids(self):
        origin = REAL.parents[3]/"samples/issue5169_viewtext_changetracking.hwp"
        source, before, after, out = [self.root/name for name in ("two-runs.hwp","before.hwpx","after.hwpx","edited.hwp")]
        payloads = self.make_two_style_source(origin,source)
        subprocess.run([os.environ["RHWP_BIN"],"export-hwpx",source,before],check=True,capture_output=True)
        def edit(target, spoof):
            with zipfile.ZipFile(before) as src, zipfile.ZipFile(target,"w") as dst:
                for item in src.infolist():
                    data = src.read(item)
                    if item.filename == SECTION:
                        xml = XmlPart(data)
                        p = [p for p in xml.elements[0].children if p.name == PARA+"p"][91]
                        first,second = [r for r in p.children if r.name == PARA+"run"]
                        a,b = first.children[0],second.children[0]
                        self.assertEqual([data[x.body:x.close].decode() for x in (a,b)],["참여인력 ","개인별 이력사항"])
                        edits = [(a.body,a.body,"새 ".encode()),(b.close,b.close," 개정".encode())]
                        if spoof:
                            edits.append(xml.attribute_edit(second,"charPrIDRef","62"))
                        data = xml.patch(edits)
                    dst.writestr(item,data)
        edit(after,False)
        args = {"path":str(source),"before":str(before),"after":str(after),"output":str(out),
                "expectedSha256":hashlib.sha256(source.read_bytes()).hexdigest()}
        result = reply({"method":"tools/call","params":{"name":"hwp_preserve_revision_text_edits","arguments":args}})
        self.assertFalse(result.get("isError"),result)
        for name,value in compound_streams(out).items():
            if name in ("BodyText/Section0","ViewText/Section0"):
                self.assertIn(struct.pack("<IIII",0,62,7,48),zlib.decompress(value,-15))
            else:
                self.assertEqual(value,payloads[name])
        edit(after,True)
        args["output"] = str(self.root/"unmatched.hwp")
        self.assertTrue(reply({"method":"tools/call","params":{"name":"hwp_preserve_revision_text_edits","arguments":args}})["isError"])
        self.assertFalse(Path(args["output"]).exists())

    @unittest.skipUnless(os.environ.get("RHWP_BIN"), "The binary projection needs the native CLI")
    def test_preserve_binary_cell_edit_only_patches_native_text_records(self):
        source=REAL.parents[3]/"samples/issue5169_viewtext_changetracking.hwp"
        before,after,out=[self.root/name for name in ("before.hwpx","after.hwpx","result.hwp")]
        subprocess.run([os.environ["RHWP_BIN"],"export-hwpx",source,before],capture_output=True,check=True)
        with zipfile.ZipFile(before) as src, zipfile.ZipFile(after,"w") as dst:
            for item in src.infolist():
                data=src.read(item)
                if item.filename==SECTION:
                    old,new=[f"<hp:t>{v}</hp:t>".encode() for v in ("경제학","통계학")]
                    self.assertEqual(data.count(old),1)
                    data=data.replace(old,new)
                dst.writestr(item,data)
        response=reply({"method":"tools/call","params":{"name":"hwp_preserve_revision_text_edits","arguments":{
            "path":str(source),"before":str(before),"after":str(after),"output":str(out),
            "expectedSha256":hashlib.sha256(source.read_bytes()).hexdigest()}}})
        self.assertFalse(response.get("isError"),response)
        self.assertEqual(json.loads(response["content"][0]["text"])["remaining"],229)
        original,edited=compound_streams(source),compound_streams(out)
        for name in original:
            if name not in ("BodyText/Section0","ViewText/Section0"):
                self.assertEqual(original[name],edited[name])
                continue
            self.assert_binary_paragraph_edit(original[name], edited[name], "경제학", "통계학", level=2)

    def make_two_style_source(self, origin, source):
        # Place the fixture's existing end style on the second half of this title.
        payloads = compound_streams(origin)
        changed = {}
        old = struct.pack("<IIII",0,62,13,48)
        new = struct.pack("<IIII",0,62,5,48)
        for name in ("BodyText/Section0","ViewText/Section0"):
            raw = zlib.decompress(payloads[name],-15)
            self.assertEqual(raw.count(old),1)
            encoder = zlib.compressobj(6,wbits=-15)
            changed[name] = (payloads[name],encoder.compress(raw.replace(old,new))+encoder.flush())
        source.write_bytes(patch_regular_streams(origin.read_bytes(),changed))
        return payloads

    @unittest.skipUnless(shutil.which("7zz") or shutil.which("7z"), "HWP5 CFB reader requires 7-Zip")
    def test_reject_and_accept_hwp5_replacement_across_two_character_styles(self):
        source, proposed = self.root/"styled.hwp",self.root/"proposal.hwp"
        self.make_two_style_source(REAL.parents[3]/"samples/issue5169_viewtext_changetracking.hwp",source)
        def call(name,**args):
            return reply({"method":"tools/call","params":{"name":name,"arguments":args}})
        def result(response):
            self.assertFalse(response.get("isError"),response)
            return json.loads(response["content"][0]["text"])
        args = dict(path=str(source),output=str(proposed),section=0,paragraph=91,original="인력 개인",
                    replacement="😀가나다라",author="검토",expectedSha256=hashlib.sha256(source.read_bytes()).hexdigest())
        refused = call("hwp_track_text_replacement",**(args|{"replacement":"짧게"}))
        self.assertTrue(refused["isError"])
        self.assertFalse(proposed.exists())
        tracked = result(call("hwp_track_text_replacement",**args))
        for decision in ("reject","accept"):
            current,sha = proposed,tracked["sha256"]
            for key in ("insertId","deleteId"):
                out = self.root/f"{decision}-{key}.hwp"
                info = result(call("hwp_decide_revision",path=str(current),id=tracked[key],decision=decision,
                                   output=str(out),expectedSha256=sha))
                current,sha = out,info["sha256"]
            self.assertEqual(info["remaining"],229)
            before, after = compound_streams(source),compound_streams(current)
            for name in ("ViewText/Section0","BodyText/Section0"):
                original, edited = [zlib.decompress(st[name],-15) for st in (before,after)]
                if decision=="reject":
                    self.assertEqual(original,edited)
                else:
                    self.assertIn("참여😀가나다라별 이력사항".encode("utf-16-le"),edited)
                    self.assertIn(struct.pack("<IIII",0,62,6,48),edited)

    @unittest.skipUnless(shutil.which("7zz") or shutil.which("7z"), "HWP5 CFB reader requires 7-Zip")
    def test_propose_and_resolve_real_binary_table_cell(self):
        source = REAL.parents[3]/"samples/issue5169_viewtext_changetracking.hwp"
        proposed = self.root/"cell-proposal.hwp"
        cell = dict(table=0,row=1,column=3,paragraph=0)
        args = dict(path=str(source),output=str(proposed),section=0,paragraph=89,cell=cell,original="경제학",
                    replacement="통계학",author="검토",expectedSha256=hashlib.sha256(source.read_bytes()).hexdigest())
        def call(name,**args):
            return reply({"method":"tools/call","params":{"name":name,"arguments":args}})
        def result(response):
            self.assertFalse(response.get("isError"),response)
            return json.loads(response["content"][0]["text"])
        for incorrect in ({"paragraph":1},{"column":777},{"row":0},{"table":1}):
            self.assertTrue(call("hwp_track_text_replacement",**(args|{"cell":cell|incorrect}))["isError"])
            self.assertFalse(proposed.exists())
        change = result(call("hwp_track_text_replacement",**args))
        self.assertEqual(change["cell"],cell)
        before = compound_streams(source)
        for decision in ("accept","reject"):
            path,sha = proposed,change["sha256"]
            for key in ("insertId","deleteId"):
                target = self.root/f"cell-{decision}-{key}.hwp"
                review = result(call("hwp_decide_revision",path=str(path),output=str(target),id=change[key],
                                     decision=decision,expectedSha256=sha))
                path,sha = target,review["sha256"]
            self.assertEqual(review["remaining"],229)
            after = compound_streams(path)
            for name in ("BodyText/Section0","ViewText/Section0"):
                original,edited = [zlib.decompress(st[name],-15) for st in (before,after)]
                if decision=="reject":
                    self.assertEqual(edited,original)
                else:
                    self.assertEqual(edited.count("통계학".encode("utf-16-le")),original.count("통계학".encode("utf-16-le"))+1)

    @unittest.skipUnless(os.environ.get("RHWP_BIN"), "Reopen the intermediate empty cell with the native CLI")
    def test_whole_cell_replacement_reopens_an_empty_cell_between_rejections(self):
        source = REAL.parents[3]/"samples/issue5169_viewtext_changetracking.hwp"
        def result(name, **args):
            response=reply({"method":"tools/call","params":{"name":name,"arguments":args}})
            self.assertFalse(response.get("isError"),response)
            return json.loads(response["content"][0]["text"])
        proposed = self.root/"proposal.hwp"
        change = result("hwp_track_text_replacement",path=str(source),output=str(proposed),
            expectedSha256=hashlib.sha256(source.read_bytes()).hexdigest(),section=0,paragraph=89,
            cell=dict(table=0,row=0,column=1,paragraph=0),original="성명",replacement="이름",author="교정팀")
        current,sha = proposed,change["sha256"]
        for key,expected in (("insertId",""),("deleteId","성명")):
            target=self.root/(key+".hwp")
            decided=result("hwp_decide_revision",path=str(current),output=str(target),id=change[key],
                           decision="reject",expectedSha256=sha)
            projected=self.root/(key+".hwpx")
            subprocess.run([os.environ["RHWP_BIN"],"export-hwpx",target,projected],check=True,capture_output=True)
            xml=ET.fromstring(entry(projected.read_bytes(),SECTION))
            paragraphs=xml.findall("{"+PARA+"p")
            cells=list(paragraphs[89].iter("{"+PARA+"tc"))
            self.assertEqual("".join(t.text or "" for t in cells[1].iter("{"+PARA+"t")),expected)
            current,sha=target,decided["sha256"]
        self.assertEqual(decided["remaining"],229)
        original,restored=compound_streams(source),compound_streams(current)
        for name in ("BodyText/Section0","ViewText/Section0"):
            self.assertEqual(zlib.decompress(original[name],-15),zlib.decompress(restored[name],-15))

    def test_unique_three_paragraph_context_for_body_edits(self):
        def frames(words):
            values = []
            for text in words:
                raw = (text + "\r").encode("utf-16-le")
                values.append((66, 0, struct.pack("<I", len(raw) // 2), b""))
                if text:  # Empty HWP5 paragraphs have an implicit terminator.
                    values.append((67, 1, raw, b""))
            return values
        window = ["앞", "같은 문구", "뒤"]
        source = frames(window)
        self.assertEqual(body_review_anchors(source, source, []), {2: 2})
        self.assertEqual(body_review_anchors(source, frames(window + window), []), {})
        self.assertEqual(body_review_anchors(frames(window + window), source, []), {})
        self.assertEqual(body_review_anchors(source, frames(["다름", *window[1:]]), []), {})
        blanks = frames(["", "같은 문구", ""])
        self.assertEqual(body_review_anchors(blanks, blanks, []), {1: 1})

    @unittest.skipUnless(shutil.which("7zz") or shutil.which("7z"), "HWP5 CFB reader requires 7-Zip")
    def test_reject_body_insertion_in_real_hwp5(self):
        source = REAL.parents[3] / "samples/issue5169_viewtext_changetracking.hwp"
        data = source.read_bytes()
        out = self.root / "body-rejected.hwp"
        args = {"path": str(source), "id": "5", "decision": "reject", "output": str(out),
                "expectedSha256": hashlib.sha256(data).hexdigest()}
        result = reply({"method": "tools/call", "params": {"name": "hwp_decide_revision", "arguments": args}})
        self.assertEqual(json.loads(result["content"][0]["text"])["remaining"], 228)
        def body_paragraphs(file):
            raw = compound_streams(file)["BodyText/Section0"]
            return [text for tag, level, text in hwp_records(zlib.decompress(raw, -15)) if (tag, level) == (67, 1)]
        old, new = body_paragraphs(source), body_paragraphs(out)
        [(before, after)] = [(a, b) for a, b in zip(old, new, strict=True) if a != b]
        proposal = "(안)".encode("utf-16-le")
        self.assertEqual(before.count(proposal), 1)
        self.assertEqual(after, before.replace(proposal, b""))

    @unittest.skipUnless(shutil.which("7zz") or shutil.which("7z"), "HWP5 CFB reader requires 7-Zip")
    def test_hwp5_rejects_checked_final_cell_insert_and_preserves_both_axes(self):
        binary = REAL.parents[3] / "samples/issue5169_viewtext_changetracking.hwp"
        original = binary.read_bytes()
        out = self.root / "rejected.hwp"
        args = {"path": str(binary), "id": "229", "decision": "reject", "expectedSha256": hashlib.sha256(original).hexdigest(),
                "output": str(out)}
        result = reply({"method": "tools/call", "params": {"name": "hwp_decide_revision", "arguments": args}})
        self.assertEqual(json.loads(result["content"][0]["text"])["remaining"], 228)
        self.assertEqual(binary.read_bytes(), original)
        before, after = compound_streams(binary), compound_streams(out)
        self.assertEqual({n for n in before.keys() | after.keys() if before[n] != after[n]},
                         {"DocInfo", "ViewText/Section0", "BodyText/Section0"})
        def records(source, part):
            return list(hwp_records(zlib.decompress(source[part], -15)))

        old_track = [raw for tag, _, raw in records(before, "DocInfo") if tag == 96]
        self.assertEqual(old_track[:-1], [raw for tag, _, raw in records(after, "DocInfo") if tag == 96])
        axes = {"ViewText/Section0": {"2.37%\r": "2.3%\r", "30,000×56인×3회=450540,000\r": "30,000×56인×3회=450,000\r"},
                "BodyText/Section0": {"2.7%\r": "2.%\r", "30,000×6인×3회=540,000\r": "30,000×6인×3회=,000\r"}}
        for part, expected in axes.items():
            old, new = records(before, part), records(after, part)
            self.assertEqual([(t, l) for t, l, _ in old], [(t, l) for t, l, _ in new])
            changed = [(tag, a, b) for (tag, _, a), (_, _, b) in zip(old, new) if a != b]
            self.assertEqual({a.decode("utf-16-le"): b.decode("utf-16-le") for t, a, b in changed if t == 67}, expected)
            self.assertEqual([t for t, _, _ in changed], [66, 67, 70, 66, 67, 70] if part.startswith("View") else [66, 67, 66, 67])
            for tag, a, b in changed:
                if tag == 70:
                    tags = list(struct.iter_unpack("<III", a))
                    left, right, _ = next(r for r in tags if r[2] == (16 << 24 | 229))
                    def move(pos):
                        return pos - max(0, min(pos, right) - left)
                    self.assertEqual(list(struct.iter_unpack("<III", b)),
                                     [(move(s), move(e), k) for s, e, k in tags if k != (16 << 24 | 229)])
        rhwp = os.environ.get("RHWP_BIN")
        if rhwp:
            pages = []
            for file, folder in [(binary, "source-pages"), (out, "rejected-pages")]:
                target = self.root / folder
                subprocess.run([rhwp, "export-svg", str(file), "-o", str(target)], capture_output=True, check=True)
                pages.append([p.read_bytes() for p in sorted(target.glob("*.svg"))])
            self.assertEqual([len(p) for p in pages], [6, 6])
            self.assertEqual(pages[0][:5], pages[1][:5])
            old_page, new_page = [ET.fromstring(p[-1]) for p in pages]
            for clip, old_text, new_text in [("95", "2.7%", "2.%"), ("98", "30,000×6인×3회=540,000", "30,000×6인×3회=,000")]:
                for page, expected in [(old_page, old_text), (new_page, new_text)]:
                    group = page.find(".//{*}g[@clip-path='url(#cell-clip-" + clip + ")']")
                    glyphs = group.findall("{*}text")
                    self.assertEqual("".join(glyph.text for glyph in glyphs), expected)
                    for glyph in glyphs:
                        group.remove(glyph)
            self.assertEqual(ET.tostring(old_page), ET.tostring(new_page))

        # A mismatching persisted final cell cannot be safely edited even if the
        # raw ViewText target and its offsets still look valid.
        key = "BodyText/Section0"
        raw = zlib.decompress(before[key], -15)
        marker = "2.7%\r".encode("utf-16-le")
        self.assertEqual(raw.count(marker), 1)
        altered = raw.replace(marker, "2.8%\r".encode("utf-16-le"))
        compressor = zlib.compressobj(wbits=-15)
        inconsistent = patch_regular_streams(original, {key: (before[key], compressor.compress(altered) + compressor.flush())})
        unsupported = binary_inventory(inconsistent, 228)["revisions"][0]
        self.assertTrue(unsupported["canAccept"])
        self.assertFalse(unsupported["canReject"])
        self.assertIn("final cell", unsupported["rejectReason"])

    def test_stdio_and_real_hancom_source(self):
        commands = [{"id": 1, "method": "initialize", "params": {"protocolVersion": "2025-03-26"}},
                    {"method": "notifications/initialized"}, {"id": 2, "method": "tools/list"},
                    {"id": 3, "method": "tools/call", "params": {"name": "hwp_list_revisions", "arguments": {"path": str(REAL)}}}]
        process = subprocess.run([sys.executable, str(Path(__file__).with_name("hwpx_revision_mcp.py"))],
                                 input="".join(json.dumps(c) + "\n" for c in commands), text=True, capture_output=True, check=True)
        init, tools, result = (json.loads(line) for line in process.stdout.splitlines())
        self.assertEqual(init["result"]["protocolVersion"], "2025-03-26")
        self.assertEqual({t["name"] for t in tools["result"]["tools"]}, {"hwp_list_revisions", "hwp_decide_revision",
                         "hwp_track_text_replacement", "hwp_preserve_revision_text_edits"})
        inventory = json.loads(result["result"]["content"][0]["text"])
        self.assertEqual((inventory["total"], inventory["nextOffset"]), (229, 20))
        self.assertEqual(inventory["revisions"][0]["preview"], "제도")
        self.assertEqual(inventory["revisions"][0]["locations"][0]["part"], SECTION)
        original = REAL.read_bytes()
        first = self.decide(original, "1", "accept")
        second = self.decide(first, "5", "reject")
        parsed = Review(second)
        self.assertEqual(len(parsed.records), 227)
        for tc in ("2", "6", "196"):
            self.assertEqual(parsed.records[tc].attrs, Review(original).records[tc].attrs)
        self.assertEqual(entry(second, "BinData/image1.jpg"), entry(original, "BinData/image1.jpg"))


if __name__ == "__main__":
    unittest.main()
