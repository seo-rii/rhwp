"""Run with RHWP_BIN pointing to rhwp 0.9.1. Exercises the packaged MCP over stdio."""
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import unittest
from xml.etree import ElementTree
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[2]
MCP = ROOT / 'scripts' / 'hwpx_watermark_mcp.pyz'
SAMPLE = ROOT / 'samples/master-page-section-carry.hwpx'
BIN = os.environ.get('RHWP_BIN', 'rhwp')


def tool(name, path, **args):
    req = {'jsonrpc':'2.0', 'id':1, 'method':'tools/call',
           'params':{'name':name,'arguments':{'path':str(path), **args}}}
    reply = subprocess.run([sys.executable, MCP], input=json.dumps(req) + '\n', capture_output=True,
                           text=True, check=True)
    return json.loads(reply.stdout)['result']


def cli(*args):
    result = subprocess.run([BIN, *args, '--json'], capture_output=True, text=True, check=True)
    return json.loads(result.stdout)


def parts(path):
    with ZipFile(path) as z: return {name:z.read(name) for name in z.namelist()}


class Watermark(unittest.TestCase):
    def test_printed_watermark_with_two_sections_header_and_existing_master_table(self):
        with tempfile.TemporaryDirectory() as temp:
            work = Path(temp)
            header, original, added, edited, normalized, cleared = (work / (key + '.hwpx') for key in
                ['header', 'original', 'added', 'edited', 'normalized', 'cleared'])
            cli('edit','insert-header-footer', SAMPLE, '--header','-o',header)
            cli('edit','set-header-footer-text', header, '--header','--text','EXISTINGHEADER','-o',original)
            before = parts(original)
            def apply(src, dst, action='set', **args):
                result = tool('hwp_set_watermark', src, output=str(dst), action=action, **args)
                self.assertFalse(result.get('isError'), result)
                self.assertEqual(result['structuredContent']['changedCount'], 1)
            def check_print(path, name=None, color=None):
                output = cli('export-svg', path, '-o', work / (path.stem + '-svg'))
                self.assertEqual(len(output['pages']), 2)
                for i, page in enumerate(output['pages']):
                    root = ElementTree.parse(page['path']).getroot()
                    nodes = [n for n in root.iter() if n.tag.endswith('}text')]
                    text = ''.join(n.text or '' for n in nodes).replace(' ', '')
                    self.assertIn('MASTERBAND', text)
                    self.assertIn('EXISTINGHEADER', text)
                    self.assertIn(['Sectiononebody.','Sectiontwobody.'][i], text)
                    if name:
                        glyphs = [n for n in nodes if n.get('fill') == color]
                        self.assertEqual(''.join(n.text or '' for n in glyphs), name)
                        x,y = map(float,re.search(r'translate\(([^,]+),([^\)]+)\)',glyphs[0].get('transform')).groups())
                        self.assertTrue(float(root.get('width'))*.1 < x < float(root.get('width'))*.8)
                        self.assertTrue(float(root.get('height'))*.35 < y < float(root.get('height'))*.65)
                    else:
                        self.assertNotIn('APPROVED',text)
            apply(original, added, text='DRAFT', pointSize=28)
            after = parts(added)
            for name in before.keys() - {'Contents/header.xml','Contents/masterpage0.xml'}:
                self.assertEqual(before[name], after[name], name)
            check_print(added, 'DRAFT', '#c4c4c4')
            repeated = work/'repeated.hwpx'
            result = tool('hwp_set_watermark',added,action='set',text='DRAFT',pointSize=28,output=str(repeated))
            self.assertEqual(result['structuredContent']['changedCount'],0)
            self.assertEqual(repeated.read_bytes(), added.read_bytes())
            apply(added, edited, text='APPROVED', color='#A9AFB2', pointSize=22)
            check_print(edited, 'APPROVED', '#a9afb2')
            cli('edit','insert-text',edited,'--text','NOTE','-o',normalized)
            found = tool('hwp_get_watermark',normalized)['structuredContent']['watermarks']
            self.assertEqual([m['text'] for m in found], ['APPROVED'])
            apply(normalized,cleared,'clear')
            self.assertEqual(tool('hwp_get_watermark',cleared)['structuredContent']['watermarks'],[])
            check_print(cleared)
            unchanged = work/'unchanged.hwpx'
            self.assertEqual(tool('hwp_set_watermark',cleared,action='clear',output=str(unchanged))['structuredContent']['changedCount'],0)
            self.assertEqual(cleared.read_bytes(),unchanged.read_bytes())

    def test_new_master_is_removed_without_normalizing_existing_parts(self):
        with tempfile.TemporaryDirectory() as temp:
            work = Path(temp)
            original,added,cleared,failed = (work/(p+'.hwpx') for p in ['original','added','cleared','failed'])
            src = parts(SAMPLE)
            del src['Contents/masterpage0.xml']
            src['Contents/content.hpf'] = re.sub(b'<opf:item [^<>]*id="masterpage0"[^<>]*/>',b'',src['Contents/content.hpf'])
            for p in list(src):
                if re.fullmatch(r'Contents/section\d+\.xml',p):
                    src[p] = re.sub(b'<hp:masterPage [^<>]*/>',b'',src[p]).replace(b'masterPageCnt="1"',b'masterPageCnt="0"')
            with ZipFile(original,'w') as z:
                for name,data in src.items(): z.writestr(name,data)
            set_result=tool('hwp_set_watermark',original,action='set',text='검토본',output=str(added))
            self.assertFalse(set_result.get('isError'),set_result)
            pages=cli('export-svg',added,'-o',work/'new-svg')['pages']
            self.assertEqual(len(pages),2)
            for page in pages:
                self.assertEqual(''.join(t.text or '' for t in ElementTree.parse(page['path']).iter() if t.get('fill')=='#c4c4c4'),'검토본')
            self.assertFalse(tool('hwp_set_watermark',added,action='clear',output=str(cleared)).get('isError'))
            after=parts(cleared)
            self.assertEqual(after.keys(), src.keys())
            for name in src.keys()-{'Contents/header.xml'}: self.assertEqual(after[name],src[name],name)
            failure=tool('hwp_set_watermark',added,action='set',text='X'*64,pointSize=64,output=str(failed))
            self.assertTrue(failure['isError'])
            self.assertFalse(failed.exists())


if __name__ == '__main__':
    unittest.main()
