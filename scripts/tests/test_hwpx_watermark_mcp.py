"""Run with RHWP_BIN pointing to rhwp 0.9.1. Exercises the packaged MCP over stdio."""
import base64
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

    def test_binary_printed_text_picture_and_clear(self):
        with tempfile.TemporaryDirectory() as temp:
            work = Path(temp)
            raw, canonical, text, same, image, cleared = [work/(n+'.hwp') for n in
                ('raw','canonical','text','same','image','cleared')]
            def run(cmd,src,dst):
                subprocess.run([BIN,cmd,src,dst],check=True,capture_output=True)
            run('convert',SAMPLE,raw)
            run('export-hwpx',raw,work/'projection.hwpx')
            run('convert',work/'projection.hwpx',canonical)
            def edit(src,dst,**args):
                result = tool('hwp_set_watermark',src,output=str(dst),**args)
                self.assertFalse(result.get('isError'),result)
                self.assertEqual(result['structuredContent']['outputFormat'],'hwp5')
                return result['structuredContent']['changedCount']
            self.assertEqual(edit(canonical,text,action='set',text='DRAFT'),1)
            self.assertEqual(edit(text,same,action='set',text='DRAFT'),0)
            self.assertEqual(text.read_bytes(),same.read_bytes())
            self.assertEqual(tool('hwp_get_watermark',text)['structuredContent']['watermarks'][0]['text'],'DRAFT')
            png=work/'mark.png'
            png.write_bytes(base64.b64decode('iVBORw0KGgoAAAANSUhEUgAAABQAAAAKCAIAAAA7N+mxAAAAFUlEQVR4nGNoUEggGzGMah7VTAgBAHFUyAHOb4ODAAAAAElFTkSuQmCC'))
            self.assertEqual(edit(text,image,action='set',image=str(png),widthMm=40),1)
            pages=cli('export-svg',image,'-o',work/'pages')['pages']
            self.assertEqual(len(pages),2)
            for page in pages:
                node=next(e for e in ElementTree.parse(page['path']).iter() if e.tag.endswith('}image'))
                self.assertEqual(base64.b64decode(node.get('href').split(',')[1]),png.read_bytes())
            # The only image was image2 before native manifest renumbering.
            updated = work/'updated.hwp'
            png.write_bytes(base64.b64decode('iVBORw0KGgoAAAANSUhEUgAAABQAAAAKCAIAAAA7N+mxAAAAFUlEQVR4nGMQUDImGzGMah7VTAgBAO7lTun7zlRSAAAAAElFTkSuQmCC'))
            self.assertEqual(edit(image,updated,action='set',image=str(png),widthMm=40),1)
            marks = tool('hwp_get_watermark',updated)['structuredContent']['watermarks']
            self.assertEqual([mark['imageId'] for mark in marks], ['image1'])
            run('export-hwpx',updated,work/'updated.hwpx')
            self.assertIn(png.read_bytes(),parts(work/'updated.hwpx').values())
            self.assertEqual(edit(updated,cleared,action='clear'),1)
            self.assertEqual(tool('hwp_get_watermark',cleared)['structuredContent']['watermarks'],[])

    def test_embedded_images_across_pages_and_shared_resources(self):
        with tempfile.TemporaryDirectory() as temp:
            work = Path(temp)
            original = parts(SAMPLE)
            png, jpg = work/'logo.png', work/'logo.jpg'
            png.write_bytes(base64.b64decode('iVBORw0KGgoAAAANSUhEUgAAABQAAAAKCAIAAAA7N+mxAAAAFUlEQVR4nGNoUEggGzGMah7VTAgBAHFUyAHOb4ODAAAAAElFTkSuQmCC'))
            jpg.write_bytes(base64.b64decode('/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAA0JCgsKCA0LCgsODg0PEyAVExISEyccHhcgLikxMC4pLSwzOko+MzZGNywtQFdBRkxOUlNSMj5aYVpQYEpRUk//2wBDAQ4ODhMREyYVFSZPNS01T09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT0//wAARCAAGAAwDASIAAhEBAxEB/8QAFQABAQAAAAAAAAAAAAAAAAAAAAX/xAAUEAEAAAAAAAAAAAAAAAAAAAAA/8QAFQEBAQAAAAAAAAAAAAAAAAAABQb/xAAUEQEAAAAAAAAAAAAAAAAAAAAA/9oADAMBAAIRAxEAPwCAAoQ7/9k='))
            def apply(source, target, **options):
                r = tool('hwp_set_watermark', source, action=options.pop('action', 'set'), output=str(target), **options)
                self.assertFalse(r.get('isError'), r)
                return r['structuredContent']['changedCount']
            add, repeat, normalized, updated, clear = (work/(k+'.hwpx') for k in ('added','repeat','normalized','updated','clear'))
            self.assertEqual(apply(SAMPLE, add, image=str(png), widthMm=40), 1)
            self.assertEqual(apply(add, repeat, image=str(png), widthMm=40), 0)
            self.assertEqual(repeat.read_bytes(), add.read_bytes())
            failed = work/'failed.hwpx'
            for args in ({'text':'X','image':str(png)}, {'image':str(png),'widthMm':0}, {'image':str(SAMPLE)}, {'action':'clear','image':str(png)}):
                r = tool('hwp_set_watermark', add, output=str(failed), **{'action':'set', **args})
                self.assertTrue(r.get('isError'), r)
                self.assertFalse(failed.exists())
            def check_print(source, image, ext, width):
                svgs = cli('export-svg', source, '-o', work/(source.stem+'-svg'))['pages']
                self.assertEqual(len(svgs), 2)
                for page in svgs:
                    root = ElementTree.parse(page['path']).getroot()
                    nodes = list(n for n in root.iter() if n.tag.endswith('}image'))
                    self.assertEqual(len(nodes), 1)
                    node = nodes[0]
                    mime, encoded = node.get('href').split(',', 1)
                    self.assertEqual(mime, 'data:image/'+ext+';base64')
                    self.assertEqual(base64.b64decode(encoded), image.read_bytes())
                    w,h,x,y = (float(node.get(k)) for k in ('width','height','x','y'))
                    self.assertAlmostEqual(w, width * 96 / 25.4, delta=.04)
                    self.assertAlmostEqual(w/h, 2, places=2)
                    self.assertAlmostEqual(x*2+w, float(root.get('width')), delta=1)
                    self.assertAlmostEqual(y*2+h, float(root.get('height')), delta=1)
            check_print(add, png, 'png', 40)
            cli('edit','insert-text',add,'--text','NOTE','-o',normalized)
            marks = tool('hwp_get_watermark', normalized)['structuredContent']['watermarks']
            self.assertEqual(len(marks), 1)
            self.assertIn('imageId', marks[0])
            self.assertEqual(apply(normalized,updated,image=str(jpg),widthMm=60), 1)
            check_print(updated, jpg, 'jpeg', 60)
            exported = parts(updated)
            self.assertNotIn(png.read_bytes(), exported.values())
            self.assertIn(jpg.read_bytes(), exported.values())
            self.assertEqual(apply(add,clear,action='clear'), 1)
            self.assertEqual(parts(clear), original)
            as_text, again_image = work/'as-text.hwpx', work/'again-image.hwpx'
            self.assertEqual(apply(updated, as_text, text='CHECKED'), 1)
            self.assertNotIn(jpg.read_bytes(), parts(as_text).values())
            self.assertEqual(tool('hwp_get_watermark', as_text)['structuredContent']['watermarks'][0]['text'], 'CHECKED')
            self.assertEqual(apply(as_text, again_image, image=str(png)), 1)
            self.assertNotIn(b'CHECKED', parts(again_image)['Contents/masterpage0.xml'])
            # A drawn object in a body paragraph may now share the managed image.
            shared = parts(add)
            pic = re.search(rb'<hp:pic\b.*?</hp:pic>', shared['Contents/masterpage0.xml'], re.S)[0]
            pic = re.sub(rb'<hp:shapeComment>.*?</hp:shapeComment>', b'<hp:shapeComment>Body image</hp:shapeComment>', pic)
            name = 'Contents/section0.xml'
            shared[name] = shared[name].replace(b'</hp:run>', pic+b'</hp:run>', 1)
            shared_file, shared_clear = work/'shared.hwpx', work/'shared-clear.hwpx'
            with ZipFile(shared_file, 'w') as z:
                for name, data in shared.items(): z.writestr(name, data)
            self.assertEqual(apply(shared_file, shared_clear, action='clear'), 1)
            self.assertIn(png.read_bytes(), parts(shared_clear).values())
            self.assertEqual(parts(shared_clear)['Contents/section0.xml'], shared['Contents/section0.xml'])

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
