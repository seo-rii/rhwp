#!/usr/bin/env python3
"""Set, update and clear native printed HWPX text watermarks over MCP stdio."""

import html
import io
import json
import os
import re
import secrets
import tempfile
import unicodedata
import zipfile
import zlib
from pathlib import Path
from xml.parsers import expat

from hwpx_revision_mcp import HEAD, PARA, MAX_FILE, MAX_EXPANDED, XmlPart, load_file, schema, serve

HP = PARA[:-1]
HC = "http://www.hancom.co.kr/hwpml/2011/core"
OPF = "http://www.idpf.org/2007/opf/"
MARK = "rhwp:print-watermark:v1:"
SCOPE = "This operation supports HWPX with visible, double-sided background master pages."
FILE = {"type": "string", "minLength": 1}
SET = schema("hwp_set_watermark", "Set, replace, or clear a printed text watermark across all pages of the current HWPX. Preserves other background objects. Use action=set with text, or action=clear.",
             {"path": FILE, "output": FILE, "action": {"type": "string", "enum": ["set", "clear"]},
              "text": {"type": "string", "minLength": 1, "maxLength": 64},
              "pointSize": {"type": "integer", "minimum": 8, "maximum": 64},
              "color": {"type": "string", "pattern": "^#[0-9A-Fa-f]{6}$"}},
             ["path", "output", "action"])
READ = schema("hwp_get_watermark", "Read managed printed HWPX watermark text, independent of the body or any hidden tracking marks.",
              {"path": FILE}, ["path"])


def one(items, label):
    items = list(items)
    if len(items) != 1:
        raise ValueError("Expected one " + label)
    return items[0]


def opening_attribute(xml, node, key, value):
    if key in node.attrs:
        return xml.attribute_edit(node, key, str(value))
    tail = node.body - (2 if node.empty else 1)
    return tail, tail, f' {key}="{value}"'.encode()


def child_insert(xml, node, content):
    if not node.empty:
        return node.close, node.close, content
    name = xml.data[node.start + 1:node.body - 2].split(maxsplit=1)[0]
    return node.body - 2, node.body, b'>' + content + b'</' + name + b'>'


def box(text, style, size, width, created, previous=None):
    """A borderless floating Hancom drawing anchored to paper, on the back master plane."""
    height = size * 2
    oid = int(previous.attrs['id']) if previous else secrets.randbelow(2**31 - 1) + 1
    ident = int(previous.attrs['instid']) if previous and 'instid' in previous.attrs else secrets.randbelow(2**31 - 1) + 1
    identity = 'e1="1" e2="0" e3="0" e4="0" e5="1" e6="0"'
    sub = 'id="" textDirection="HORIZONTAL" lineWrap="BREAK" vertAlign="CENTER" linkListIDRef="0" linkListNextIDRef="0" textWidth="0" textHeight="0" hasTextRef="0" hasNumRef="0"'
    para = 'id="0" paraPrIDRef="0" styleIDRef="0" pageBreak="0" columnBreak="0" merged="0"'
    return f'''<hp:p xmlns:hp="{HP}" xmlns:hc="{HC}" {para}><hp:run charPrIDRef="0">
<hp:rect id="{oid}" zOrder="0" numberingType="NONE" textWrap="BEHIND_TEXT" textFlow="BOTH_SIDES" lock="0" dropcapstyle="None" href="" groupLevel="0" instid="{ident}" ratio="0">
<hp:offset x="0" y="0"/><hp:orgSz width="{width}" height="{height}"/><hp:curSz width="{width}" height="{height}"/>
<hp:flip horizontal="0" vertical="0"/><hp:rotationInfo angle="0" centerX="{width // 2}" centerY="{height // 2}" rotateimage="0"/>
<hp:renderingInfo><hc:transMatrix {identity}/><hc:scaMatrix {identity}/><hc:rotMatrix {identity}/></hp:renderingInfo>
<hp:lineShape color="#000000" width="0" style="NONE" endCap="FLAT" headStyle="NORMAL" tailStyle="NORMAL" headfill="0" tailfill="0" headSz="MEDIUM_MEDIUM" tailSz="MEDIUM_MEDIUM" outlineStyle="NORMAL" alpha="0"/>
<hp:drawText lastWidth="{width}" name="" editable="0"><hp:subList {sub}><hp:p {para}><hp:run charPrIDRef="{style}"><hp:t>{html.escape(text)}</hp:t></hp:run>
<hp:linesegarray><hp:lineseg textpos="0" vertpos="0" vertsize="{size}" textheight="{size}" baseline="{size * 85 // 100}" spacing="0" horzpos="0" horzsize="{width}" flags="393216"/></hp:linesegarray>
</hp:p></hp:subList><hp:textMargin left="0" right="0" top="0" bottom="0"/></hp:drawText>
<hc:pt0 x="0" y="0"/><hc:pt1 x="{width}" y="0"/><hc:pt2 x="{width}" y="{height}"/><hc:pt3 x="0" y="{height}"/>
<hp:sz width="{width}" widthRelTo="ABSOLUTE" height="{height}" heightRelTo="ABSOLUTE" protect="0"/>
<hp:pos treatAsChar="0" affectLSpacing="0" flowWithText="0" allowOverlap="1" holdAnchorAndSO="0" vertRelTo="PAPER" horzRelTo="PAPER" vertAlign="CENTER" horzAlign="CENTER" vertOffset="0" horzOffset="0"/>
<hp:outMargin left="0" right="0" top="0" bottom="0"/><hp:shapeComment>{MARK}{'generated' if created else 'existing'}</hp:shapeComment></hp:rect><hp:t/></hp:run></hp:p>'''.encode()


def root_master(ident, paragraph, width, height):
    return (f'<?xml version="1.0" encoding="UTF-8"?><masterPage xmlns:hp="{HP}" id="{ident}" type="BOTH" pageNumber="0" pageDuplicate="0" pageFront="0">'
            f'<hp:subList id="" textDirection="HORIZONTAL" lineWrap="BREAK" vertAlign="TOP" linkListIDRef="0" linkListNextIDRef="0" textWidth="{width}" textHeight="{height}" hasTextRef="0" hasNumRef="0">').encode() + paragraph + b'</hp:subList></masterPage>'


def text_of(xml, element):
    return html.unescape(xml.data[element.body:element.close].decode())


def managed(xml):
    found = []
    for node in xml.elements:
        if node.name != PARA + 'shapeComment' or text_of(xml, node) not in (MARK + 'existing', MARK + 'generated'):
            continue
        rect = node.parent
        run = rect.parent
        paragraph = run.parent if run else None
        if (rect.name != PARA + 'rect' or not paragraph or run.name != PARA + 'run'
                or paragraph.name != PARA + 'p' or not paragraph.parent or paragraph.parent.parent != xml.elements[0]
                or any(x is not rect and (x.name != PARA + 't' or text_of(xml, x)) for x in run.children)
                or any(x is not run and x.name != PARA + 'linesegarray' for x in paragraph.children)):
            raise ValueError("The watermark anchor also contains unrelated edits")
        draw = one((n for n in rect.children if n.name == PARA + 'drawText'), 'watermark text box')
        label = one((n for n in xml.elements if draw.start < n.start < draw.end and n.name == PARA + 't'), 'watermark text')
        found.append((paragraph, text_of(xml, node).endswith('generated'), text_of(xml, label), rect))
    if len(found) > 1:
        raise ValueError("A master page has more than one managed watermark")
    return found


def style_for(data, size, color):
    xml = XmlPart(data)
    group = one((n for n in xml.elements if n.name == HEAD + 'charProperties'), 'character properties table')
    styles = [n for n in group.children if n.name == HEAD + 'charPr']
    base = one((n for n in styles if n.attrs.get('id') == '0'), 'default character style')
    # Compare the full character style apart from id. A user style of the same size
    # and colour can carry different underline, outline or highlighting.
    style_id = max(int(n.attrs['id']) for n in styles) + 1
    patches = [opening_attribute(xml, base, 'height', size), opening_attribute(xml, base, 'textColor', color)]
    def fragment(identifier):
        items = patches + [opening_attribute(xml, base, 'id', identifier)]
        body = xml.data[base.start:base.end]
        for start, end, part in sorted(items, reverse=True):
            body = body[:start-base.start] + part + body[end-base.start:]
        return body
    for n in styles:
        if xml.data[n.start:n.end] == fragment(n.attrs['id']):
            return data, n.attrs['id']
    return xml.patch([opening_attribute(xml, group, 'itemCnt', len(styles) + 1),
                      child_insert(xml, group, fragment(style_id))]), style_id


def process(data, args, read=False):
    if not data.startswith(b'PK'):
        raise ValueError(SCOPE)
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        files = z.infolist()
        if len(files) > 4096 or len(set(z.namelist())) != len(files) or sum(f.file_size for f in files) > MAX_EXPANDED or any(f.flag_bits & 1 for f in files):
            raise ValueError("Unsupported HWPX package size, encryption or duplicate path")
        base = 'Contents/content.hpf'
        manifest = XmlPart(z.read(base))
        items = [n for n in manifest.elements if n.name == OPF + '}item']
        sections = [n for n in items if re.fullmatch(r'Contents/section\d+\.xml', n.attrs.get('href', ''))]
        if not sections:
            raise ValueError("No HWPX sections")
        masters = {}
        for item in items:
            path = item.attrs.get('href', '')
            if re.fullmatch(r'Contents/masterpage[^/]*\.xml', path, re.I):
                xml = XmlPart(z.read(path))
                masters[item.attrs['id']] = (item, xml, managed(xml))
        if read:
            return None, {"watermarks": [{"master": key, "text": mark[2]} for key, (_, _, marks) in masters.items() for mark in marks]}
        set_mark = args['action'] == 'set'
        if not set_mark and args['action'] != 'clear':
            raise ValueError("Unknown watermark action")
        text = args.get('text')
        size = args.get('pointSize', 28)
        color = args.get('color', '#C4C4C4')
        if set_mark and (not isinstance(text, str) or not text.strip() or len(text) > 64 or any(unicodedata.category(c).startswith('C') for c in text)
                         or type(size) is not int or not 8 <= size <= 64 or not re.fullmatch(r'#[0-9A-Fa-f]{6}', color)):
            raise ValueError("Use 1–64 printable characters, a size of 8–64 pt and a #RRGGBB colour")
        if not set_mark and set(args) & {'color', 'pointSize', 'text'}:
            raise ValueError("Clear only takes the action")
        changed = {}
        manifest_edits = []
        drop = set()
        getbox = None
        if set_mark:
            font_size = size * 100
            width = int(font_size * (1.0 + sum(1.02 if unicodedata.east_asian_width(c) in ('W','F') else .76 for c in text)))
            header = 'Contents/header.xml'
            updated, style = style_for(z.read(header), font_size, color.upper())
            if updated != z.read(header):
                changed[header] = updated
            def getbox(created, previous=None):
                return box(text, style, font_size, width, created, previous)
        referenced = set()
        parsed = []
        for section in sections:
            path = section.attrs['href']
            xml = XmlPart(z.read(path))
            props = one((n for n in xml.elements if n.name == PARA + 'secPr'), 'section definition')
            refs = [n for n in props.children if n.name == PARA + 'masterPage']
            if int(props.attrs.get('masterPageCnt', 0)) != len(refs) or any(n.attrs.get('idRef') not in masters for n in refs):
                raise ValueError("Unresolved master page references")
            area = None
            if set_mark:
                page = one((n for n in props.children if n.name == PARA + 'pagePr'), 'page definition')
                margins = one((n for n in page.children if n.name == PARA + 'margin'), 'page margins').attrs
                frame_width = int(page.attrs['width']) - sum(int(margins.get(k, '0')) for k in ('left', 'right', 'gutter'))
                frame_height = int(page.attrs['height']) - sum(int(margins.get(k, '0')) for k in ('top', 'bottom', 'header', 'footer'))
                if frame_width <= 0 or frame_height <= 0:
                    raise ValueError("Invalid page content area")
                area = (frame_width, frame_height)
                if width > int(page.attrs['width']) * .9:
                    raise ValueError("The watermark is wider than the paper. Shorten it or reduce pointSize.")
                if len(refs) > 1 or any(n.attrs.get('hideFirstMasterPage') == '1' or n.attrs.get('hideMasterPage') == '1' for n in xml.elements):
                    raise ValueError(SCOPE)
            referenced.update(n.attrs['idRef'] for n in refs)
            parsed.append((section, xml, props, refs, area))
        if referenced != set(masters):
            raise ValueError("A master page has no explicit section reference")
        for key, (item, xml, marks) in masters.items():
            path = item.attrs['href']
            root = xml.elements[0]
            group = one((n for n in root.children if n.name == PARA + 'subList'), 'master page paragraphs')
            if set_mark and (root.attrs.get('type') != 'BOTH' or root.attrs.get('pageFront','0') != '0' or int(group.attrs.get('textWidth', '0')) <= 0 or int(group.attrs.get('textHeight', '0')) <= 0):
                raise ValueError(SCOPE)
            if marks:
                anchor, created, _, rect = marks[0]
                if not set_mark and created and group.children == [anchor]:
                    drop.add(key)
                    manifest_edits.append((item.start, item.end, b''))
                    changed[path] = None
                else:
                    changed[path] = xml.patch([(anchor.start, anchor.end, getbox(created, rect) if set_mark else b'')])
            elif set_mark:
                changed[path] = xml.patch([child_insert(xml, group, getbox(False))])
        for i, (section, xml, props, refs, area) in enumerate(parsed):
            edits = []
            if set_mark and i == 0 and not refs:
                used = {item.attrs.get('id') for item in items}
                n = 0
                while f'masterpage{n}' in used or f'Contents/masterpage{n}.xml' in z.namelist(): n += 1
                key = f'masterpage{n}'
                path = f'Contents/{key}.xml'
                changed[path] = root_master(key, getbox(True), *area)
                manifest_edits.append((section.start, section.start, f'<opf:item xmlns:opf="{OPF}" id="{key}" href="{path}" media-type="application/xml"/>'.encode()))
                edits.extend([child_insert(xml, props, f'<hp:masterPage xmlns:hp="{HP}" idRef="{key}"/>'.encode()), opening_attribute(xml, props, 'masterPageCnt', 1)])
            elif not set_mark:
                removed = [r for r in refs if r.attrs['idRef'] in drop]
                if removed:
                    edits += [(r.start, r.end, b'') for r in removed]
                    edits.append(opening_attribute(xml, props, 'masterPageCnt', len(refs)-len(removed)))
            if edits: changed[section.attrs['href']] = xml.patch(edits)
        if manifest_edits: changed[base] = manifest.patch(manifest_edits)
        changed = {path: part for path, part in changed.items()
                   if path not in z.namelist() or part != z.read(path)}
        if not changed:
            return data, {"changedCount": 0}
        buffer = io.BytesIO()
        with zipfile.ZipFile(buffer, 'w') as out:
            out.comment = z.comment
            for info in files:
                path = info.filename
                part = changed.pop(path) if path in changed else z.read(info)
                if part is not None: out.writestr(info, part)
            for path, part in changed.items(): out.writestr(path, part, compress_type=zipfile.ZIP_DEFLATED)
        if buffer.tell() > MAX_FILE: raise ValueError("Output exceeds 40 MiB")
        return buffer.getvalue(), {"changedCount": 1, "sectionCount": len(parsed)}


def reply(request):
    params = request.get('params', {})
    if request['method'] == 'initialize':
        from hwpx_revision_mcp import reply as shared_reply
        info = shared_reply(request)
        info['serverInfo'] = {'name': 'rhwp-watermark', 'version': '1.0.0'}
        return info
    if request['method'] == 'tools/list': return {'tools': [READ, SET]}
    if request['method'] == 'ping': return {}
    if request['method'] != 'tools/call': raise LookupError('Unknown MCP method')
    try:
        name, args = params['name'], params['arguments']
        tool = one((t for t in (READ, SET) if t['name'] == name), 'watermark tool')['inputSchema']
        if not isinstance(args, dict) or not set(tool['required']) <= args.keys() <= tool['properties'].keys():
            raise ValueError("Invalid watermark arguments")
        src = Path(args['path'])
        data, result = process(load_file(src), args, name == READ['name'])
        if data is not None:
            output = Path(args['output'])
            if output.resolve() == src.resolve() or output.exists() or output.suffix.lower() != '.hwpx':
                raise ValueError("Specify a new .hwpx output path")
            # Publish only a complete ZIP, without replacing an existing destination.
            with tempfile.NamedTemporaryFile(dir=output.parent, delete=False) as tmp:
                temporary = tmp.name
            try:
                Path(temporary).write_bytes(data)
                os.link(temporary, output)
            finally: os.unlink(temporary)
            result.update(output=str(output), outputFormat='hwpx')
        return {'content': [{'type':'text','text':json.dumps(result,ensure_ascii=False)}], 'structuredContent': result}
    except (OSError, KeyError, TypeError, ValueError, RuntimeError, expat.ExpatError, zipfile.BadZipFile, zlib.error) as err:
        return {'isError': True, 'content': [{'type':'text','text':str(err)}]}


if __name__ == '__main__':
    serve(reply)
