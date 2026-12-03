"""Exercise the shipped file MCP through its public stdio protocol."""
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
