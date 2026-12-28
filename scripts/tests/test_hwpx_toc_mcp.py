"""Real field data and page references verified against pinned rhwp pagination."""
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import unittest
from xml.etree import ElementTree as ET
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[2]
RUNTIME = ROOT/'scripts/hwpx_toc_mcp.pyz'
SAMPLE = ROOT/'samples/master-page-section-carry.hwpx'
BIN = os.environ.get('RHWP_BIN','rhwp')
HP = '{http://www.hancom.co.kr/hwpml/2011/paragraph}'
HEAD = '{http://www.hancom.co.kr/hwpml/2011/head}'


def package(src,output,change):
    with ZipFile(src) as before, ZipFile(output,'w') as after:
        for info in before.infolist():
            after.writestr(info,change(info.filename,before.read(info)))


def fixture(path):
    def add(name,data):
        if name == 'Contents/header.xml':
            default = re.search(rb'<hh:paraPr\b[^>]*\bid="0".*?</hh:paraPr>',data,re.S)[0]
            ids = re.findall(rb'<hh:paraPr\b[^>]*\bid="(\d+)"',data)
            last = max(map(int,ids))
            nonlocal heading_refs
            heading_refs = [last+1,last+2]
            styles = b''
            for i,identifier in enumerate(heading_refs):
                style = default.replace(b'id="0"',f'id="{identifier}"'.encode(),1)
                style = re.sub(rb'<hh:heading [^>]*/>',f'<hh:heading type="OUTLINE" idRef="1" level="{i}"/>'.encode(),style)
                styles += style
            data = data.replace(b'</hh:paraProperties>',styles+b'</hh:paraProperties>')
            data = re.sub(rb'(<hh:paraProperties itemCnt=")\d+',lambda m:m[1]+str(len(ids)+2).encode(),data)
        if name == 'Contents/section0.xml':
            paragraphs = ''.join(f'<hp:p id="0" paraPrIDRef="{heading_refs[i%2]}" styleIDRef="0" pageBreak="0" columnBreak="0" merged="0"><hp:run charPrIDRef="0"><hp:t>Heading {i+1:02}</hp:t></hp:run></hp:p>' for i in range(30))
            data = data.replace(b'</hs:sec>',paragraphs.encode()+b'</hs:sec>')
        return data
    heading_refs = []
    package(SAMPLE,path,add)


def cli(*args):
    r = subprocess.run([BIN,*args,'--json'],capture_output=True,check=True,text=True)
    return json.loads(r.stdout)


def tool(src,out,action,**opts):
    req={'jsonrpc':'2.0','id':1,'method':'tools/call','params':{'name':'hwp_set_toc','arguments':{'path':str(src),'output':str(out),'action':action,**opts}}}
    r=subprocess.run([sys.executable,RUNTIME],input=json.dumps(req)+'\n',capture_output=True,check=True,text=True)
    return json.loads(r.stdout)['result']


def field(path):
    with ZipFile(path) as z:
        p=list(ET.fromstring(z.read('Contents/section0.xml')).findall(HP+'p'))
    start=next((i,n) for i,para in enumerate(p) for n in para.iter(HP+'fieldBegin') if n.get('type')=='TABLEOFCONTENTS')
    end=next(i for i,para in enumerate(p) for n in para.iter(HP+'fieldEnd') if n.get('beginIDRef')==start[1].get('id'))
    entries=[''.join(n.text or '' for n in para.iter(HP+'t')).strip() for para in p[start[0]:end+1]]
    return start[1].get('id'),entries,end+1


class Toc(unittest.TestCase):
    def test_refresh_external_tab_leader(self):
        sample = ROOT/'samples/issue5872/toc_midline_right_tab.hwpx'
        with tempfile.TemporaryDirectory() as tmp:
            work = Path(tmp)
            source, output, unchanged = [work/(name+'.hwpx') for name in ('source','updated','unchanged')]
            section = 'Contents/section0.xml'
            with ZipFile(sample) as archive:
                paragraphs = ET.fromstring(archive.read(section)).findall(HP+'p')
            entry = next(i for i,p in enumerate(paragraphs) if '총 칙' in ''.join(p.itertext()))
            heading = len(paragraphs)
            def add(name,data):
                if name != section:
                    return data
                data = data.replace(b'/> 1</hp:t>', b'/> 99</hp:t>', 1)
                extra = '<hp:p id="55" paraPrIDRef="0" styleIDRef="0" pageBreak="1" columnBreak="0" merged="0"><hp:run charPrIDRef="0"><hp:t>총 칙</hp:t></hp:run></hp:p>'
                return data.replace(b'</hs:sec>',extra.encode()+b'</hs:sec>')
            package(sample,source,add)
            args = dict(entryParagraph=entry,headingParagraph=heading,headingText='총 칙',originalPage=99)
            result = tool(source,output,'refreshEntry',**args)
            self.assertFalse(result.get('isError'),result)
            page = result['structuredContent']['page']
            self.assertGreater(page,1)
            with ZipFile(source) as before, ZipFile(output) as after:
                for name in before.namelist():
                    expected = before.read(name)
                    if name == section:
                        expected = expected.replace(b'/> 99</hp:t>',f'/> {page}</hp:t>'.encode(),1)
                    self.assertEqual(after.read(name),expected,name)
            self.assertTrue(tool(output,unchanged,'refreshEntry',**args)['isError'])
            self.assertFalse(unchanged.exists())
            args['originalPage'] = page
            self.assertEqual(tool(output,unchanged,'refreshEntry',**args)['structuredContent']['changedCount'],0)
            self.assertEqual(output.read_bytes(),unchanged.read_bytes())
            raw, projected, binary, edited = (work/name for name in ('raw.hwp','projection.hwpx','canonical.hwp','edited.hwp'))
            for command, src, dst in [('convert',source,raw),('export-hwpx',raw,projected),('convert',projected,binary)]:
                subprocess.run([BIN,command,str(src),str(dst)],capture_output=True,check=True)
            args['originalPage'] = 99
            result = tool(binary,edited,'refreshEntry',**args)
            self.assertFalse(result.get('isError'),result)
            self.assertEqual(result['structuredContent']['page'],page)

    def test_refresh_uses_paragraph_tab_and_preserves_split_page_runs(self):
        sample = ROOT/'samples/issue5872/toc_midline_right_tab.hwpx'
        section = 'Contents/section0.xml'
        with ZipFile(sample) as archive:
            paragraphs = ET.fromstring(archive.read(section)).findall(HP+'p')
        entry = next(i for i,p in enumerate(paragraphs) if '총 칙' in ''.join(p.itertext()))
        args = dict(entryParagraph=entry, headingParagraph=len(paragraphs), headingText='총 칙', originalPage=99)
        split = b'</hp:t></hp:run><hp:run charPrIDRef="0"><hp:t>'
        with tempfile.TemporaryDirectory() as tmp:
            work = Path(tmp)
            def make_row(name, data):
                if name != section:
                    return data
                data = re.sub(rb'pageStartsOn="([^"]+)" page="[0-9]+"', rb'pageStartsOn="\1" page="23"', data)
                data = re.sub(rb'<hp:tab [^>]+/> 1</hp:t>',
                              b'<hp:tab width="0" leader="0" type="1"/> 9'+split+b'9</hp:t>', data, count=1)
                extra = '<hp:p id="55" paraPrIDRef="0" styleIDRef="0" pageBreak="1" columnBreak="0" merged="0"><hp:run charPrIDRef="0"><hp:t>총 칙</hp:t></hp:run></hp:p>'
                return data.replace(b'</hs:sec>',extra.encode()+b'</hs:sec>')
            source, output = work/'split.hwpx', work/'updated.hwpx'
            package(sample, source, make_row)
            result = tool(source, output, 'refreshEntry', **args)
            self.assertFalse(result.get('isError'),result)
            digits = str(result['structuredContent']['page']).encode()
            self.assertEqual(len(digits),2)
            with ZipFile(source) as before, ZipFile(output) as after:
                expected = before.read(section).replace(b' 9'+split+b'9', b' '+digits[:1]+split+digits[1:], 1)
                self.assertEqual(after.read(section),expected)
            no_leader = work/'no-leader.hwpx'
            package(source, no_leader, lambda name, data: data.replace(b'leader="DASH"', b'leader="NONE"')
                    if name == 'Contents/header.xml' else data)
            self.assertTrue(tool(no_leader,work/'rejected.hwpx','refreshEntry',**args)['isError'])
            self.assertFalse((work/'rejected.hwpx').exists())

    def test_update_does_not_ignore_heading_promotion_on_same_page(self):
        with tempfile.TemporaryDirectory() as tmp:
            work = Path(tmp)
            original, inserted, changed, updated = (work/(n+'.hwpx') for n in ('src','toc','changed','updated'))
            fixture(original)
            self.assertFalse(tool(original,inserted,'insert').get('isError'))
            def promote(name,data):
                if name == 'Contents/header.xml':
                    old = b'<hh:heading type="OUTLINE" idRef="1" level="1"/>'
                    left, marker, right = data.rpartition(old)
                    self.assertTrue(marker)
                    return left + old.replace(b'level="1"', b'level="0"') + right
                return data
            package(inserted, changed, promote)
            result = tool(changed,updated,'update')
            self.assertEqual(result['structuredContent']['changedCount'],1)
            with ZipFile(changed) as before, ZipFile(updated) as after:
                indent = '\u00a0\u00a0Heading 02'.encode()
                self.assertIn(indent, before.read('Contents/section0.xml'))
                self.assertNotIn(indent, after.read('Contents/section0.xml'))
            self.assertEqual(field(changed)[1],field(updated)[1])

    def test_field_refresh_and_page_shift(self):
        with tempfile.TemporaryDirectory() as tmp:
            w=Path(tmp)
            original,inserted,changed,updated,unchanged=(w/(i+'.hwpx') for i in ['original','inserted','changed','updated','unchanged'])
            fixture(original)
            receipt=tool(original,inserted,'insert')
            self.assertFalse(receipt.get('isError'),receipt)
            self.assertEqual(receipt['structuredContent']['headingCount'],30)
            if os.name == 'posix':
                self.assertEqual(inserted.stat().st_mode & 0o777, 0o600)
            with ZipFile(original) as src, ZipFile(inserted) as dst:
                self.assertEqual(src.namelist(),dst.namelist())
                for f in src.namelist():
                    if f != 'Contents/section0.xml': self.assertEqual(src.read(f),dst.read(f),f)
            def pages(path):
                return {(p['section'],item['paraIndex']):p['pageNumber'] for p in reversed(cli('dump-pages',path)['pages'])
                        for col in p['columns'] for item in col['items'] if item.get('paraIndex') is not None}
            def verify(path,last_name):
                identifier,entries,first_body=field(path)
                self.assertEqual(len(entries),30)
                locations=pages(path)
                for i,row in enumerate(entries):
                    label=last_name if i==29 else f'Heading {i+1:02}'
                    self.assertEqual(re.split(r'\s+···\s+',row),[label,str(locations[0,first_body+i])])
                return identifier, first_body
            identifier,first=verify(inserted,'Heading 30')
            self.assertGreater(pages(inserted)[0,first+29],pages(original)[0,30])
            cli('edit','insert-text',inserted,'--section','0','--para',str(first+29),'--offset','10','--text',' revised','-o',changed)
            self.assertFalse(tool(changed,updated,'update').get('isError'))
            self.assertEqual(verify(updated,'Heading 30 revised')[0],identifier)
            self.assertEqual(tool(updated,unchanged,'update')['structuredContent']['changedCount'],0)
            self.assertEqual(unchanged.read_bytes(), updated.read_bytes())
            # HWP5's %toc survives conversion back into a native TABLEOFCONTENTS field.
            binary,exported=w/'toc.hwp',w/'exported.hwpx'
            subprocess.run([BIN,'convert',str(updated),str(binary)],capture_output=True,check=True)
            subprocess.run([BIN,'export-hwpx',str(binary),str(exported)],capture_output=True,check=True)
            self.assertEqual(field(exported)[0],identifier)
            svg=cli('export-svg',updated,'-o',w/'svg')['pages']
            labels=[''.join(t.text or '' for t in ET.parse(p['path']).iter() if t.tag.endswith('}text')) for p in svg]
            self.assertIn('···', ''.join(labels))

    def test_depth_and_logical_page_restart(self):
        with tempfile.TemporaryDirectory() as tmp:
            work = Path(tmp)
            src, numbered, created, refreshed = (work/(p+'.hwpx') for p in ['src','numbers','created','refreshed'])
            fixture(src)
            def restart(name, data):
                if name != 'Contents/section0.xml': return data
                return data.replace(b'pageStartsOn="BOTH" page="0"', b'pageStartsOn="BOTH" page="23"')
            package(src,numbered,restart)
            result = tool(numbered,created,'insert',maxLevel=1)
            self.assertEqual(result['structuredContent']['headingCount'],15)
            identifier, entries, _ = field(created)
            self.assertTrue(all(int(label.rsplit(' ',1)[-1]) >= 23 for label in entries))
            self.assertTrue(all(int(label.split(' ')[1]) % 2 == 1 for label in entries))
            self.assertEqual(tool(created,refreshed,'update')['structuredContent']['changedCount'],0)
            self.assertEqual(field(refreshed)[0],identifier)

    def test_binary_insert_refresh_depth_and_unchanged_bytes(self):
        with tempfile.TemporaryDirectory() as tmp:
            work = Path(tmp)
            source, projected, reopened = [work/(n+'.hwpx') for n in ('src','proj','opened')]
            raw, canonical, inserted, refreshed, unchanged = [
                work/(n+'.hwp') for n in ('raw','canonical','inserted','refreshed','unchanged')]
            fixture(source)
            def convert(cmd, src, dst):
                subprocess.run([BIN,cmd,str(src),str(dst)],capture_output=True,check=True)
            convert('convert',source,raw)
            self.assertTrue(tool(raw,inserted,'insert')['isError'])
            self.assertFalse(inserted.exists())
            convert('export-hwpx',raw,projected)
            convert('convert',projected,canonical)
            first = tool(canonical,inserted,'insert',maxLevel=1)['structuredContent']
            self.assertEqual((first['headingCount'],first['outputFormat']),(15,'hwp5'))
            second = tool(inserted,refreshed,'update',maxLevel=2)['structuredContent']
            self.assertEqual((second['fieldId'],second['headingCount']),(first['fieldId'],30))
            convert('export-hwpx',refreshed,reopened)
            identifier, lines, body = field(reopened)
            self.assertEqual(identifier,str(first['fieldId']))
            pages = {(p['section'],item['paraIndex']):p['pageNumber'] for p in reversed(cli('dump-pages',refreshed)['pages'])
                     for col in p['columns'] for item in col['items'] if item.get('paraIndex') is not None}
            for i,line in enumerate(lines):
                self.assertEqual(line, f'Heading {i+1:02}  ···  {pages[0,body+i]}')
            self.assertEqual(tool(refreshed,unchanged,'update')['structuredContent']['changedCount'],0)
            self.assertEqual(unchanged.read_bytes(),refreshed.read_bytes())

    def test_missing_headings_reject_without_output(self):
        with tempfile.TemporaryDirectory() as tmp:
            out=Path(tmp)/'new.hwpx'
            result=tool(SAMPLE,out,'insert')
            self.assertTrue(result['isError'])
            self.assertFalse(out.exists())


if __name__ == '__main__':
    unittest.main()
