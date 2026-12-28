"""관계형. 중첩 표의 셀 모양 복사 MCP를 표준 입출력으로 호출하는 API 계약 검사.

주석 갱신 2026-12-28T10:53:08+09:00.
직전 변경 c96495a92a1f8dc27ce87222bf04e1077737339e (2026-12-04T02:55:36+09:00).
save_fixture는 samples/hwpx/basic-table-01.hwpx의 첫 표를 첫 셀에 복제하고
안쪽 셀의 borderFillIDRef를 1로 바꾼다. scripts/hwpx_cell_appearance_mcp.py의
hwp_copy_nested_cell_appearance 계약에 따라 지정한 두 참조만 바뀌고 보호된 셀과
범위 밖 요청은 파일을 만들지 않아야 한다. HWP5 왕복은 HWPX의 각 부분을 대조한다.
XML과 저장 바이트를 검사하므로 테두리·채우기 출력의 Native/fresh WASM 시각 측정은 비대상이다.
"""
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import unittest
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[2]
BIN = os.environ.get("RHWP_BIN", "rhwp")
TOOL = "hwp_copy_nested_cell_appearance"
ARGS = dict(sourceTable=1, sourceRow=0, sourceColumn=0, sourceRows=1, sourceColumns=1,
            targetTable=2, targetRow=0, targetColumn=0, targetRows=1, targetColumns=2)
PART = "Contents/section0.xml"


def call(source, dest, **options):
    req = {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":TOOL,"arguments":{
        **ARGS,**options,"path":str(source),"output":str(dest)}}}
    proc = subprocess.run([sys.executable,ROOT/"scripts/hwpx_cell_appearance_mcp.pyz"],
                          input=json.dumps(req)+"\n",capture_output=True,text=True,check=True)
    return json.loads(proc.stdout)["result"]


def save_fixture(path, protected=False):
    with ZipFile(ROOT/"samples/hwpx/basic-table-01.hwpx") as src, ZipFile(path,"w") as dst:
        for item in src.infolist():
            data = src.read(item)
            if item.filename == PART:
                table = re.search(rb"<hp:tbl\b.*?</hp:tbl>", data, re.S)[0]
                inner = re.sub(rb'(<hp:tc\b[^>]*borderFillIDRef=")\d+',rb'\g<1>1',table)
                inner = re.sub(rb'(<hp:tbl id=")\d+',rb'\g<1>12345',inner,count=1)
                if protected: inner = re.sub(rb'(<hp:tc\b[^>]*?protect=")0"',rb'\g<1>1"',inner,count=1)
                start = table.index(b"<hp:tc ")
                point = re.search(rb"<hp:run\b[^>]*>",table[start:]).end()+start
                data = data.replace(table,table[:point]+inner+table[point:],1)
            dst.writestr(item,data)


def parts(path):
    with ZipFile(path) as z: return {n:z.read(n) for n in z.namelist()}


def convert(command,source,dest):
    subprocess.run([BIN,command,source,dest],capture_output=True,check=True)


class NestedAppearance(unittest.TestCase):
    def test_only_selected_cell_references_change(self):
        with tempfile.TemporaryDirectory() as tmp:
            work = Path(tmp)
            src,dst = work/"input.hwpx",work/"output.hwpx"
            save_fixture(src)
            reply = call(src,dst)
            self.assertEqual(reply.get("structuredContent",{}).get("changedCount"),2,reply)
            before,after = parts(src),parts(dst)
            self.assertEqual(before.keys(),after.keys())
            for name in before.keys()-{PART}: self.assertEqual(before[name],after[name],name)
            expected = re.sub(rb'(<hp:tc\b[^>]*borderFillIDRef=")1"',rb'\g<1>3"',before[PART],count=2)
            self.assertNotEqual(expected,before[PART])
            self.assertEqual(expected,after[PART])
            save_fixture(work/"locked.hwpx", True)
            self.assertTrue(call(work/"locked.hwpx",work/"fail.hwpx")["isError"])
            self.assertFalse((work/"fail.hwpx").exists())
            self.assertTrue(call(src,work/"fail.hwpx",targetColumn=99)["isError"])
            self.assertFalse((work/"fail.hwpx").exists())

    def test_binary_roundtrip_or_rejection(self):
        with tempfile.TemporaryDirectory() as tmp:
            work = Path(tmp)
            src,raw,canonical = work/"in.hwpx",work/"raw.hwp",work/"baseline.hwp"
            save_fixture(src)
            convert("convert",src,raw)
            convert("export-hwpx",raw,work/"projection.hwpx")
            convert("convert",work/"projection.hwpx",canonical)
            if raw.read_bytes() != canonical.read_bytes():
                self.assertTrue(call(raw,work/"fail.hwp")["isError"])
                self.assertFalse((work/"fail.hwp").exists())
            dst = work/"edited.hwp"
            reply = call(canonical,dst)
            self.assertEqual(reply.get("structuredContent",{}).get("changedCount"),2,reply)
            convert("export-hwpx",canonical,work/"before.hwpx")
            convert("export-hwpx",dst,work/"after.hwpx")
            predicted = work/"expected.hwpx"
            self.assertEqual(call(work/"before.hwpx",predicted)["structuredContent"]["changedCount"],2)
            for name,data in parts(predicted).items():
                if not name.startswith("Preview/"):
                    self.assertEqual(data,parts(work/"after.hwpx")[name],name)


if __name__ == "__main__":
    unittest.main()
