#!/usr/bin/env python3
"""Insert or refresh a native HWPX table of contents using rhwp pagination."""
import html
import io
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import struct
import subprocess
import tempfile
from xml.parsers import expat
import zipfile
import zlib

from hwp5_projection import edit_binary_projection
from hwpx_revision_mcp import HEAD, PARA, MAX_EXPANDED, MAX_FILE, XmlPart, hwp_records, load_file, schema, serve

HP = PARA[:-1]
OWNER = "rhwp:toc:v1"
FIELD = "TABLEOFCONTENTS"
FILE = {"type": "string", "minLength": 1}
INDEX = {"type": "integer", "minimum": 0}
TOOL = schema("hwp_set_toc", "Insert or update an editable HWPX or losslessly convertible HWP5 table-of-contents field. Includes actual body outline headings and their final printed page numbers. Insert after a zero-based paragraph (default: section 0, paragraph 0). Update a managed TOC or refresh one external tab-leader entry using its current page number and an explicitly addressed matching heading.",
              {"path": FILE, "output": FILE, "action": {"type": "string", "enum": ["insert", "update", "refreshEntry"]},
               "section": INDEX, "entryParagraph": INDEX, "headingSection": INDEX, "headingParagraph": INDEX,
               "headingText": FILE, "originalPage": {"type": "integer", "minimum": 1}, "afterParagraph": INDEX, "maxLevel": {"type": "integer", "minimum": 1, "maximum": 7}},
              ["path", "output", "action"])


def text_content(xml, node):
    chunks = []
    offset = node.body
    for child in node.children:
        chunks.append(html.unescape(xml.data[offset:child.start].decode()))
        if child.name in {PARA + t for t in ('tab', 'lineBreak', 'nbSpace', 'fwSpace')}:
            chunks.append(' ')
        offset = child.end
    chunks.append(html.unescape(xml.data[offset:node.close].decode()))
    return ''.join(chunks)


def paragraph_text(xml, paragraph):
    return ''.join(text_content(xml, child) for run in paragraph.children if run.name == PARA + 'run'
                   for child in run.children if child.name == PARA + 't').strip()


def source_parts(data):
    if not data.startswith(b'PK'):
        raise ValueError("Native TOC editing currently requires HWPX.")
    stream = io.BytesIO(data)
    with zipfile.ZipFile(stream) as archive:
        parts = archive.infolist()
        if (len(parts) > 4096 or len(set(archive.namelist())) != len(parts) or
                sum(p.file_size for p in parts) > MAX_EXPANDED or any(p.flag_bits & 1 for p in parts)):
            raise ValueError("Unsupported HWPX package size, encryption or duplicate path.")
        files = sorted((int(m[1]), m[0]) for path in archive.namelist() if (m := re.fullmatch(r'Contents/section(\d+)\.xml', path)))
        if not files or [i for i, _ in files] != list(range(len(files))):
            raise ValueError("No contiguous HWPX sections.")
        manifest = XmlPart(archive.read('Contents/content.hpf'))
        package = 'http://www.idpf.org/2007/opf/}'
        items = {n.attrs.get('id'): n.attrs.get('href') for n in manifest.elements if n.name == package+'item'}
        file_set = {path for _, path in files}
        spine = [items.get(n.attrs.get('idref')) for n in manifest.elements if n.name == package+'itemref']
        if [path for path in spine if path in file_set] != [path for _, path in files]:
            raise ValueError("Nonstandard section order in HWPX spine.")
        header = XmlPart(archive.read('Contents/header.xml'))
        properties = {}
        for node in header.elements:
            if node.name != HEAD + 'paraPr': continue
            heading = next((n for n in node.children if n.name == HEAD + 'heading'), None)
            properties[node.attrs['id']] = (int(heading.attrs['level']) + 1
                if heading and heading.attrs.get('type') == 'OUTLINE' else 0)
        normal = next((k for k in ['0', *properties] if properties.get(k) == 0), None)
        if normal is None or not re.fullmatch(r'[0-9]+', normal):
            raise ValueError("The document has no body paragraph format.")
        styles = {n.attrs['id']: n.attrs.get('paraPrIDRef') for n in header.elements if n.name == HEAD + 'style'}
        sections = []
        headings = []
        pair = None
        for section, path in files:
            xml = XmlPart(archive.read(path))
            paragraphs = [p for p in xml.elements[0].children if p.name == PARA + 'p']
            markers = {}
            for node in xml.elements:
                if node.name != PARA+'bookmark':
                    continue
                match = re.fullmatch(r'RHWP_TOC_(\d+)_([1-7])', node.attrs.get('name',''))
                if match:
                    if match[1] in markers:
                        raise ValueError("The table of contents has duplicate ownership bookmarks.")
                    markers[match[1]] = (node, int(match[2]))
            starts = [n for n in xml.elements if n.name == PARA+'fieldBegin'
                      and n.attrs.get('type') in ('TOC', FIELD, 'TABLE_OF_CONTENTS')
                      and (re.fullmatch(re.escape(OWNER) + r'(?::[1-7])?', n.attrs.get('name',''))
                           or n.attrs.get('id') in markers)]
            if starts:
                if pair or len(starts) != 1: raise ValueError("More than one managed table of contents.")
                begin = starts[0]
                ends = [n for n in xml.elements if n.name == PARA+'fieldEnd' and n.attrs.get('beginIDRef') == begin.attrs.get('id')]
                if len(ends) != 1: raise ValueError("The table-of-contents field has no unique end.")
                end = ends[0]
                def body_index(node):
                    return next((i for i,p in enumerate(paragraphs) if p.start <= node.start < p.end), None)
                first, last = body_index(begin), body_index(end)
                if first is None or last is None or first > last or begin.start >= end.start:
                    raise ValueError("The managed field must be in the main body.")
                marker, marker_depth = markers.get(begin.attrs['id'], (None,None))
                if marker and body_index(marker) != first:
                    raise ValueError("The ownership bookmark must share the first TOC paragraph.")
                # A refresh owns the cached labels only. Never replace adjacent text,
                # another field, a bookmark, a nested table/drawing, or section properties.
                for p in paragraphs[first:last+1]:
                    for run in p.children:
                        if run.name == PARA+'linesegarray': continue
                        if run.name != PARA+'run': raise ValueError("The TOC contains unrelated paragraph objects.")
                        for child in run.children:
                            if child.name == PARA+'ctrl' and child.children in ([begin],[end],[marker]): continue
                            if child.name != PARA+'t' or any(x.name not in {PARA+'tab',PARA+'fwSpace',PARA+'nbSpace'} for x in child.children):
                                raise ValueError("The TOC contains unrelated controls.")
                            if (child.start < begin.start or child.start > end.start) and text_content(xml, child).strip():
                                raise ValueError("Adjacent body text shares the TOC paragraph.")
                saved_level = marker_depth or (int(begin.attrs['name'].split(':')[-1]) if begin.attrs['name'] != OWNER else 7)
                pair = (section, first, last, int(begin.attrs['id']), saved_level)
            for i, paragraph in enumerate(paragraphs):
                if pair and pair[0] == section and pair[1] <= i <= pair[2]: continue
                level = properties.get(paragraph.attrs.get('paraPrIDRef',styles.get(paragraph.attrs.get('styleIDRef'))),0)
                if level:
                    title = paragraph_text(xml,paragraph)
                    if title:
                        headings.append((section,i,level,title))
            sections.append((path,xml,paragraphs))
        return sections, headings, pair, normal


def toc_xml(rows, pages, field_id, body_format, max_level, paragraph_ids=None):
    result = []
    for i, ((_, _, level, title), page) in enumerate(zip(rows,pages)):
        begin = (f'<hp:ctrl><hp:fieldBegin id="{field_id}" type="{FIELD}" name="{OWNER}:{max_level}" editable="0" dirty="0" fieldid="{field_id}"/></hp:ctrl>'
                 if i == 0 else '')
        if i == 0 and paragraph_ids is not None:
            begin = f'<hp:ctrl><hp:bookmark name="RHWP_TOC_{field_id}_{max_level}"/></hp:ctrl>' + begin
        end = (f'<hp:ctrl><hp:fieldEnd beginIDRef="{field_id}" fieldid="{field_id}"/></hp:ctrl>'
               if i+1 == len(rows) else '')
        indent = '\u00a0\u00a0' * (level - 1)
        result.append(f'<hp:p xmlns:hp="{HP}" id="{paragraph_ids[i] if paragraph_ids else 0}" paraPrIDRef="{body_format}" styleIDRef="0" pageBreak="0" columnBreak="0" merged="0">'
                      f'<hp:run charPrIDRef="0">{begin}<hp:t>{indent}{html.escape(title)}  ···  {page}</hp:t>{end}</hp:run></hp:p>')
    return ''.join(result).encode()


def replace_part(data, path, value):
    out = io.BytesIO()
    with zipfile.ZipFile(io.BytesIO(data)) as src, zipfile.ZipFile(out,'w') as dst:
        dst.comment = src.comment
        for info in src.infolist():
            dst.writestr(info,value if info.filename == path else src.read(info))
    if out.tell() > MAX_FILE: raise ValueError("The result exceeds 40 MiB.")
    return out.getvalue()


def page_refs(path, addresses, work):
    layout = work/'pagination.json'
    with layout.open('wb') as output:
        run = subprocess.run([os.environ.get('RHWP_BIN','rhwp'),'dump-pages',str(path),'--json'],
                             stdout=output,stderr=subprocess.DEVNULL,timeout=40)
    if run.returncode or layout.stat().st_size > 64*1024*1024:
        raise ValueError("Could not paginate the updated document.")
    pages = json.loads(layout.read_bytes())['pages']
    locations = {}
    targets = set(addresses)
    for page in pages:
        for column in page['columns']:
            for item in column['items']:
                if item.get('isEndnote') or 'paraIndex' not in item: continue
                address = page['section'],item['paraIndex']
                if address in targets:
                    locations.setdefault(address,page['pageNumber'])
    if any(key not in locations for key in addresses): raise ValueError("The engine could not locate every outline heading.")
    return [locations[key] for key in addresses]


def edit(data, args, work, binary_marker=False):
    sections, headings, pair, normal = source_parts(data)
    max_level = args.get('maxLevel',pair[4] if pair else 7)
    if type(max_level) is not int or not 1 <= max_level <= 7: raise ValueError("maxLevel must be 1 to 7.")
    rows = [h for h in headings if h[2] <= max_level]
    if not rows: raise ValueError("Apply a real outline heading to at least one body paragraph first.")
    if len(rows) > 2000: raise ValueError("The TOC exceeds 2000 headings.")
    if args['action'] == 'insert':
        if pair: raise ValueError("A managed table of contents already exists. Use update.")
        section, after = args.get('section',0), args.get('afterParagraph',0)
        if type(section) is not int or type(after) is not int or not 0 <= section < len(sections) or not 0 <= after < len(sections[section][2]):
            raise ValueError("Invalid section or paragraph.")
        path, xml, paragraphs = sections[section]
        start = end = paragraphs[after].end
        first, previous_count = after+1,0
        used = {n.attrs.get('id') for _,part,_ in sections for n in part.elements if n.name == PARA+'fieldBegin'}
        field_id = secrets.randbelow(2**31-1)+1
        while str(field_id) in used: field_id = secrets.randbelow(2**31-1)+1
    elif args['action'] == 'update':
        if not pair: raise ValueError("The document does not contain a managed table of contents.")
        if 'afterParagraph' in args or 'section' in args: raise ValueError("Only insert takes a target location.")
        section,first,last,field_id,_ = pair
        path,xml,paragraphs = sections[section]
        start,end,previous_count = paragraphs[first].start,paragraphs[last].end,last-first+1
    else: raise ValueError("Unknown table-of-contents action.")
    addresses = [(s, p + len(rows)-previous_count if s == section and p >= first+previous_count else p) for s,p,_,_ in rows]
    paragraph_ids = None
    if binary_marker:
        with zipfile.ZipFile(io.BytesIO(data)) as archive:
            ids = [int(n.attrs['id']) for item in archive.namelist() if item.endswith('.xml')
                   and item.startswith(('Contents/section', 'Contents/masterpage'))
                   for n in XmlPart(archive.read(item)).elements if n.name == PARA+'p']
        old_ids = [int(p.attrs['id']) for p in paragraphs[first:first+previous_count]]
        next_id = max(ids, default=0) + 1
        if next_id + len(rows) >= 2**32:
            raise ValueError("No paragraph identifiers available for this table of contents.")
        paragraph_ids = (old_ids + list(range(next_id,next_id+len(rows))))[:len(rows)]
    pages = [1]*len(rows)
    candidate = work/'candidate.hwpx'
    os.close(os.open(candidate, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600))
    for _ in range(8):
        content = xml.patch([(start,end,toc_xml(rows,pages,field_id,normal,max_level,paragraph_ids))])
        result = data if content == xml.data else replace_part(data,path,content)
        candidate.write_bytes(result)
        actual = page_refs(candidate,addresses,work)
        if pages == actual:
            if binary_marker and pair and max_level == pair[4]:
                old_lines = [paragraph_text(xml,p) for p in paragraphs[first:first+previous_count]]
                if old_lines == [f'{h[3]}  ···  {page}' for h,page in zip(rows,pages)]:
                    result = data
                    candidate.write_bytes(result)
            return result, {'changedCount':int(result!=data),'fieldId':field_id,'headingCount':len(rows),'section':section,'paragraph':first}
        pages = actual
    raise ValueError("The page references did not stabilize after repagination.")


def external_entry(sections, args):
    def locate(section_key, paragraph_key):
        section, paragraph = args.get(section_key, 0), args[paragraph_key]
        if (type(section) is not int or type(paragraph) is not int or
                not 0 <= section < len(sections) or not 0 <= paragraph < len(sections[section][2])):
            raise ValueError("Invalid external TOC address.")
        path, xml, paragraphs = sections[section]
        return (section, paragraph), path, xml, paragraphs[paragraph]

    address, path, xml, entry = locate('section', 'entryParagraph')
    target, _, body_xml, body = locate('headingSection', 'headingParagraph')
    title = args['headingText']
    if address == target or not isinstance(title, str) or not title.strip() or paragraph_text(body_xml, body) != title:
        raise ValueError("The addressed heading does not match headingText.")
    nodes = []
    for run in entry.children:
        if run.name == PARA+'linesegarray':
            continue
        if run.name != PARA+'run' or any(child.name != PARA+'t' for child in run.children):
            raise ValueError("The entry contains unrelated controls.")
        nodes.extend(run.children)
    tab = None
    for node in nodes:
        for child in node.children:
            if child.name != PARA+'tab':
                raise ValueError("The entry contains unsupported inline controls.")
            tab = child
    if tab is None or not tab.attrs.get('leader','0').isdigit() or int(tab.attrs.get('leader','0')) == 0:
        raise ValueError("The entry must contain a tab leader before its page number.")
    text = paragraph_text(xml, entry)
    last = next((node for node in reversed(nodes) if text_content(xml,node).strip()), None)
    if last is None:
        raise ValueError("Empty table-of-contents entry.")
    start = max(tab.end,last.body)
    digits = re.fullmatch(rb'\s*([1-9][0-9]*)\s*',xml.data[start:last.close])
    tails = ''.join(html.unescape(xml.data[max(n.body, tab.end):n.close].decode()) for n in nodes if n.close > tab.end)
    if not digits or tails.strip() != digits[1].decode():
        raise ValueError("Expected one decimal page number after the tab leader.")
    label = ' '.join(text[:-len(digits[1])].split())
    if not (label == ' '.join(title.split()) or label.endswith(' ' + ' '.join(title.split()))):
        raise ValueError("The entry label does not match its heading.")
    return target, path, xml, start+digits.start(1), start+digits.end(1), int(digits[1])


def refresh_entry(data, args, work):
    sections, _, _, _ = source_parts(data)
    target, path, xml, start, end, old = external_entry(sections, args)
    if type(args['originalPage']) is not int or old != args['originalPage']:
        raise ValueError("The displayed page number has changed.")
    candidate = work/'candidate.hwpx'
    os.close(os.open(candidate, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600))
    shown = old
    for _ in range(8):
        result = data if shown == old else replace_part(data,path,xml.patch([(start,end,str(shown).encode())]))
        candidate.write_bytes(result)
        actual, = page_refs(candidate,[target],work)
        if actual == shown:
            return candidate, {'changedCount': int(old != shown), 'originalPage':old, 'page':shown}
        shown = actual
    raise ValueError("The page reference did not stabilize after repagination.")


def prepared(data, args, work):
    if args["action"] == "refreshEntry":
        return refresh_entry(data, args, work)
    _, report = edit(data, args, work, binary_marker=True)
    return work/'candidate.hwpx', report


def recover_toc_paragraph_ids(source, original, baseline):
    # HWPX export allocates fresh sequential paragraph IDs. Recover the stored
    # IDs of a previous managed TOC, then require exact input reproduction.
    sections, _, pair, _ = source_parts(source)
    executable = shutil.which('7zz') or shutil.which('7z')
    if not pair or not executable:
        return None
    def paragraph_ids(path, section):
        with tempfile.TemporaryFile() as stream:
            cmd = [executable,'x','-so','-tCompound','--',str(path),f'BodyText/Section{section}']
            result = subprocess.run(cmd,stdout=stream,stderr=subprocess.DEVNULL,timeout=20)
            if result.returncode or stream.tell() > MAX_FILE:
                raise ValueError("Could not read native paragraph identifiers.")
            stream.seek(0)
            decoder = zlib.decompressobj(-15)
            raw = decoder.decompress(stream.read(), min(MAX_EXPANDED,40*1024*1024)+1)
            if not decoder.eof or decoder.unconsumed_tail:
                raise ValueError("Invalid or oversized paragraph record stream.")
            return [struct.unpack_from('<I',payload,18)[0] for tag,_,payload in hwp_records(raw)
                    if tag == 66 and len(payload) >= 22]
    mapping = {}
    for section in range(len(sections)):
        old, new = paragraph_ids(original,section), paragraph_ids(baseline,section)
        if len(old) != len(new):
            return None
        for x,y in zip(new,old):
            if x in mapping and mapping[x] != y:
                return None
            mapping[x] = y
    with zipfile.ZipFile(io.BytesIO(source)) as archive:
        for item in archive.namelist():
            if not (item.startswith(('Contents/section','Contents/masterpage')) and item.endswith('.xml')):
                continue
            xml = XmlPart(archive.read(item))
            patches = []
            for node in xml.elements:
                if node.name != PARA+'p':
                    continue
                new = int(node.attrs['id'])
                if mapping.get(new,new) == new:
                    continue
                opening = xml.data[node.start:node.body]
                tag = re.sub(rb'(?<= id=")\d+(?=")', str(mapping[new]).encode(), opening)
                patches.append((node.start,node.body,tag))
            if patches:
                source = replace_part(source,item,xml.patch(patches))
    return source


def edit_hwp(data, args, work):
    def signature(source, path):
        sections, headings, pair, _ = source_parts(source)
        if args["action"] == "refreshEntry":
            target, _, _, _, _, shown = external_entry(sections, args)
            return shown, page_refs(path, [target], work)
        if not pair:
            raise ValueError("The saved document is missing its managed table of contents")
        section, first, last, _, depth = pair
        _, xml, paragraphs = sections[section]
        lines = [paragraph_text(xml, p) for p in paragraphs[first:last + 1]]
        pages = page_refs(path, [(s, p) for s, p, level, _ in headings if level <= depth], work)
        return pair, headings, lines, pages
    return edit_binary_projection(data, work, lambda source: prepared(source, args, work), signature, recover_toc_paragraph_ids)


def reply(request):
    method = request['method']
    if method == 'initialize':
        from hwpx_revision_mcp import reply as shared_reply
        result = shared_reply(request)
        result['serverInfo'] = {'name':'rhwp-toc','version':'1.2.0'}
        return result
    if method == 'tools/list': return {'tools':[TOOL]}
    if method == 'ping': return {}
    if method != 'tools/call': raise LookupError("Unknown method")
    try:
        params = request['params']
        args = params['arguments']
        spec = TOOL['inputSchema']
        if params['name'] != TOOL['name'] or not isinstance(args,dict) or not set(spec['required']) <= args.keys() <= spec['properties'].keys():
            raise ValueError("Invalid TOC arguments.")
        src, output = Path(args['path']),Path(args['output'])
        if src.suffix.lower() not in ('.hwp','.hwpx') or output.suffix.lower() != src.suffix.lower() or src.resolve() == output.resolve() or output.exists():
            raise ValueError("Specify a source and a new output of the same HWP or HWPX format.")
        with tempfile.TemporaryDirectory(dir=output.parent) as tmp:
            work = Path(tmp)
            binary = src.suffix.lower() == '.hwp'
            published,report = (edit_hwp if binary else prepared)(load_file(src),args,work)
            os.link(published,output)
        report.update(output=str(output),outputFormat='hwp5' if binary else 'hwpx')
        return {'content':[{'type':'text','text':json.dumps(report)}],'structuredContent':report}
    except (ValueError,TypeError,OSError,KeyError,RuntimeError,expat.ExpatError,zipfile.BadZipFile,zlib.error,subprocess.TimeoutExpired) as e:
        return {'isError':True,'content':[{'type':'text','text':str(e)}]}


if __name__ == '__main__':
    serve(reply)
