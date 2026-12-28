#!/usr/bin/env python3
"""Set, update and clear native printed HWPX watermarks over MCP stdio."""

import hashlib
import html
import io
import json
import os
import re
import secrets
import struct
import subprocess
import tempfile
import unicodedata
import zipfile
import zlib
from pathlib import Path
from xml.parsers import expat

from hwp5_projection import edit_binary_projection, recover_paragraph_ids
from hwpx_revision_mcp import HEAD, PARA, MAX_FILE, MAX_EXPANDED, XmlPart, load_file, schema, serve

HP = PARA[:-1]
HC = "http://www.hancom.co.kr/hwpml/2011/core"
OPF = "http://www.idpf.org/2007/opf/"
MARK = "rhwp:print-watermark:v1:"
SCOPE = "This operation supports HWPX with visible, double-sided background master pages."
FILE = {"type": "string", "minLength": 1}
SET = schema("hwp_set_watermark", "Set, replace, or clear a printed text or image watermark across all pages of the current HWPX or losslessly convertible HWP5. Preserves other background objects. Use action=set with exactly one of text or image (a PNG/JPEG file). widthMm sets image width; aspect ratio is preserved. Use action=clear to remove.",
             {"path": FILE, "output": FILE, "action": {"type": "string", "enum": ["set", "clear"]},
              "text": {"type": "string", "minLength": 1, "maxLength": 64},
              "image": FILE, "widthMm": {"type": "integer", "minimum": 10, "maximum": 160},
              "pointSize": {"type": "integer", "minimum": 8, "maximum": 64},
              "color": {"type": "string", "pattern": "^#[0-9A-Fa-f]{6}$"}},
             ["path", "output", "action"])
READ = schema("hwp_get_watermark", "Read managed printed HWPX or HWP5 watermark text or image IDs, independent of the body or any hidden tracking marks.",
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


def drawing(kind, detail, width, height, created, previous):
    """A borderless floating Hancom drawing anchored to paper, on the back master plane."""
    oid = int(previous.attrs['id']) if previous else secrets.randbelow(2**31 - 1) + 1
    ident = int(previous.attrs['instid']) if previous and 'instid' in previous.attrs else secrets.randbelow(2**31 - 1) + 1
    identity = 'e1="1" e2="0" e3="0" e4="0" e5="1" e6="0"'
    para = 'id="0" paraPrIDRef="0" styleIDRef="0" pageBreak="0" columnBreak="0" merged="0"'
    attr = 'ratio="0"' if kind == 'rect' else 'reverse="0"'
    numbering = 'NONE' if kind == 'rect' else 'PICTURE'
    return f'''<hp:p xmlns:hp="{HP}" xmlns:hc="{HC}" {para}><hp:run charPrIDRef="0">
<hp:{kind} id="{oid}" zOrder="0" numberingType="{numbering}" textWrap="BEHIND_TEXT" textFlow="BOTH_SIDES" lock="0" dropcapstyle="None" href="" groupLevel="0" instid="{ident}" {attr}>
<hp:offset x="0" y="0"/><hp:orgSz width="{width}" height="{height}"/><hp:curSz width="{width}" height="{height}"/>
<hp:flip horizontal="0" vertical="0"/><hp:rotationInfo angle="0" centerX="{width // 2}" centerY="{height // 2}" rotateimage="0"/>
<hp:renderingInfo><hc:transMatrix {identity}/><hc:scaMatrix {identity}/><hc:rotMatrix {identity}/></hp:renderingInfo>
{detail}
<hp:sz width="{width}" widthRelTo="ABSOLUTE" height="{height}" heightRelTo="ABSOLUTE" protect="0"/>
<hp:pos treatAsChar="0" affectLSpacing="0" flowWithText="0" allowOverlap="1" holdAnchorAndSO="0" vertRelTo="PAPER" horzRelTo="PAPER" vertAlign="CENTER" horzAlign="CENTER" vertOffset="0" horzOffset="0"/>
<hp:outMargin left="0" right="0" top="0" bottom="0"/><hp:shapeComment>{MARK}{'generated' if created else 'existing'}</hp:shapeComment></hp:{kind}><hp:t/></hp:run></hp:p>'''.encode()


def box(text, style, size, width, created, previous=None):
    height = size * 2
    sub = 'id="" textDirection="HORIZONTAL" lineWrap="BREAK" vertAlign="CENTER" linkListIDRef="0" linkListNextIDRef="0" textWidth="0" textHeight="0" hasTextRef="0" hasNumRef="0"'
    para = 'id="0" paraPrIDRef="0" styleIDRef="0" pageBreak="0" columnBreak="0" merged="0"'
    detail = f'''<hp:lineShape color="#000000" width="0" style="NONE" endCap="FLAT" headStyle="NORMAL" tailStyle="NORMAL" headfill="0" tailfill="0" headSz="MEDIUM_MEDIUM" tailSz="MEDIUM_MEDIUM" outlineStyle="NORMAL" alpha="0"/>
<hp:drawText lastWidth="{width}" name="" editable="0"><hp:subList {sub}><hp:p {para}><hp:run charPrIDRef="{style}"><hp:t>{html.escape(text)}</hp:t></hp:run>
<hp:linesegarray><hp:lineseg textpos="0" vertpos="0" vertsize="{size}" textheight="{size}" baseline="{size * 85 // 100}" spacing="0" horzpos="0" horzsize="{width}" flags="393216"/></hp:linesegarray>
</hp:p></hp:subList><hp:textMargin left="0" right="0" top="0" bottom="0"/></hp:drawText>
<hc:pt0 x="0" y="0"/><hc:pt1 x="{width}" y="0"/><hc:pt2 x="{width}" y="{height}"/><hc:pt3 x="0" y="{height}"/>'''
    return drawing('rect', detail, width, height, created, previous)


def picture(image_id, size, pixels, created, previous):
    width, height = size
    source_w, source_h = (v * 75 for v in pixels)
    detail = f'''<hp:imgRect><hc:pt0 x="0" y="0"/><hc:pt1 x="{width}" y="0"/><hc:pt2 x="{width}" y="{height}"/><hc:pt3 x="0" y="{height}"/></hp:imgRect>
<hp:imgClip left="0" right="{source_w}" top="0" bottom="{source_h}"/><hp:inMargin left="0" right="0" top="0" bottom="0"/><hp:imgDim dimwidth="{source_w}" dimheight="{source_h}"/>
<hc:img binaryItemIDRef="{html.escape(image_id, quote=True)}" bright="0" contrast="0" effect="REAL_PIC" alpha="0"/><hp:effects/>'''
    return drawing('pic', detail, width, height, created, previous)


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
        if (rect.name not in (PARA + 'rect', PARA + 'pic') or not paragraph or run.name != PARA + 'run'
                or paragraph.name != PARA + 'p' or not paragraph.parent or paragraph.parent.parent != xml.elements[0]
                or any(x is not rect and (x.name != PARA + 't' or text_of(xml, x)) for x in run.children)
                or any(x is not run and x.name != PARA + 'linesegarray' for x in paragraph.children)):
            raise ValueError("The watermark anchor also contains unrelated edits")
        if rect.name == PARA + 'pic':
            image = one((n for n in rect.children if n.name == HC + '}img'), 'watermark picture reference')
            value = {'imageId': image.attrs['binaryItemIDRef']}
        else:
            draw = one((n for n in rect.children if n.name == PARA + 'drawText'), 'watermark text box')
            label = one((n for n in xml.elements if draw.start < n.start < draw.end and n.name == PARA + 't'), 'watermark text')
            value = {'text': text_of(xml, label)}
        found.append((paragraph, text_of(xml, node).endswith('generated'), value, rect))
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


def load_picture(path):
    if not isinstance(path, str) or not Path(path).is_file():
        raise ValueError("Choose a PNG or JPEG file")
    with open(path, 'rb') as stream:
        data = stream.read(5 * 1024 * 1024 + 1)
    if len(data) > 5 * 1024 * 1024:
        raise ValueError("Image exceeds 5 MiB")
    pixels = None
    if data.startswith(b'\x89PNG\r\n\x1a\n'):
        ext = 'png'
        at, has_pixels = 8, False
        while at + 12 <= len(data):
            size = int.from_bytes(data[at:at + 4], 'big')
            kind = data[at + 4:at + 8]
            end = at + 8 + size
            if end + 4 > len(data) or zlib.crc32(data[at + 4:end]) != int.from_bytes(data[end:end + 4], 'big'):
                raise ValueError("Invalid PNG chunk")
            if at == 8:
                if kind != b'IHDR' or size != 13:
                    raise ValueError("Invalid PNG header")
                pixels = struct.unpack('>II', data[at + 8:at + 16])
            has_pixels |= kind == b'IDAT' and size > 0
            at = end + 4
            if kind == b'IEND':
                if size or at != len(data) or not has_pixels:
                    raise ValueError("Invalid PNG ending")
                break
        else:
            raise ValueError("Incomplete PNG")
    elif data.startswith(b'\xff\xd8') and data.endswith(b'\xff\xd9'):
        ext = 'jpg'
        at = 2
        while at + 4 <= len(data) and data[at] == 255:
            while at + 1 < len(data) and data[at + 1] == 255: at += 1
            marker = data[at + 1]
            at += 2
            length = int.from_bytes(data[at:at + 2], 'big')
            if length < 2 or at + length > len(data):
                raise ValueError("Invalid JPEG segment")
            if marker in (0xc0, 0xc1, 0xc2) and length >= 8:
                height, width = struct.unpack('>HH', data[at + 3:at + 7])
                pixels = (width, height)
            if marker == 0xda: break
            at += length
        else:
            raise ValueError("Incomplete JPEG")
    else:
        raise ValueError("Choose a PNG or JPEG file")
    if not pixels or min(pixels) < 1 or pixels[0] * pixels[1] > 24_000_000:
        raise ValueError("Use an image with at most 24 million pixels")
    return data, ext, pixels


def process(data, args, read=False, binary=False):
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
        watermarks = [{"master": key, **mark[2]} for key, (_, _, marks) in masters.items() for mark in marks]
        if read and not binary:
            return None, {"watermarks": watermarks}
        prior_ids = {mark['imageId'] for mark in watermarks if 'imageId' in mark}
        assets = {}
        for ident in prior_ids:
            item = one((i for i in items if i.attrs.get('id') == ident), 'watermark image manifest item')
            path = item.attrs['href']
            if not re.fullmatch(r'BinData/[^/]+\.(?:png|jpe?g)', path, re.I) or path not in z.namelist():
                raise ValueError("Invalid embedded watermark image")
            assets[ident] = item
        if read:
            # HWP5 numbers image references by manifest order. An image moved
            # from image2 to image1 after replacement must keep the same bytes.
            digests = {key: hashlib.sha256(z.read(item.attrs['href'])).digest()
                       for key, item in assets.items()}
            for mark in watermarks:
                if 'imageId' in mark:
                    mark['imageSha256'] = digests[mark.pop('imageId')]
            return None, {"watermarks": watermarks}
        set_mark = args['action'] == 'set'
        if not set_mark and args['action'] != 'clear':
            raise ValueError("Unknown watermark action")
        text = args.get('text')
        size = args.get('pointSize', 28)
        color = args.get('color', '#C4C4C4')
        has_image = 'image' in args
        if (has_image and set(args) & {'text', 'pointSize', 'color'}) or ('widthMm' in args and not has_image):
            raise ValueError("Specify one text or image watermark and its matching options")
        if set_mark and not has_image and (not isinstance(text, str) or not text.strip() or len(text) > 64 or any(unicodedata.category(c).startswith('C') for c in text)
                         or type(size) is not int or not 8 <= size <= 64 or not re.fullmatch(r'#[0-9A-Fa-f]{6}', color)):
            raise ValueError("Use 1–64 printable characters, a size of 8–64 pt and a #RRGGBB colour")
        if not set_mark and set(args) & {'color', 'pointSize', 'text', 'image', 'widthMm'}:
            raise ValueError("Clear only takes the action")
        changed = {}
        manifest_edits = []
        drop = set()
        getbox = None
        current_id = None
        if set_mark and has_image:
            mm = args.get('widthMm', 75)
            if type(mm) is not int or not 10 <= mm <= 160:
                raise ValueError("Image width must be 10–160 mm")
            content, ext, pixels = load_picture(args['image'])
            width = round(mm * 7200 / 25.4)
            height = max(1, round(width * pixels[1] / pixels[0]))
            current_id = next((key for key, item in assets.items() if z.read(item.attrs['href']) == content), None)
            if current_id is None:
                used = {item.attrs.get('id') for item in items}
                n = 1
                while f'image{n}' in used or f'BinData/image{n}.{ext}' in z.namelist(): n += 1
                current_id = f'image{n}'
                path = f'BinData/{current_id}.{ext}'
                mime = 'image/png' if ext == 'png' else 'image/jpeg'
                changed[path] = content
                manifest_edits.append((sections[0].start, sections[0].start, f'<opf:item xmlns:opf="{OPF}" id="{current_id}" href="{path}" media-type="{mime}" isEmbeded="1"/>'.encode()))
            def getbox(created, previous=None):
                return picture(current_id, (width, height), pixels, created, previous)
        elif set_mark:
            font_size = size * 100
            height = font_size * 2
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
                if has_image and height > int(page.attrs['height']) * .9:
                    raise ValueError("The watermark is taller than the paper. Reduce widthMm.")
                if width > int(page.attrs['width']) * .9:
                    raise ValueError("The watermark is wider than the paper. Reduce the watermark size.")
                if len(refs) > 1 or any(n.attrs.get('hideFirstMasterPage') == '1' or n.attrs.get('hideMasterPage') == '1' for n in xml.elements):
                    raise ValueError(SCOPE)
            referenced.update(n.attrs['idRef'] for n in refs)
            parsed.append((section, xml, props, refs, area))
        if referenced != set(masters):
            raise ValueError("A master page has no explicit section reference")
        if binary and set_mark:
            next_id = max((int(n.attrs['id']) for part in z.namelist() if part.endswith('.xml')
                           and part.startswith(('Contents/section','Contents/masterpage'))
                           for n in XmlPart(z.read(part)).elements if n.name == PARA+'p'), default=0) + 1
            original_box = getbox
            def getbox(created, previous=None):
                nonlocal next_id
                new = XmlPart(original_box(created, previous))
                paragraphs = [n for n in reversed(new.elements) if n.name == PARA+'p']
                old = []
                if previous is not None:
                    anchor = previous.parent.parent
                    old = [n.attrs['id'] for n in reversed(xml.elements)
                           if n.name == PARA+'p' and anchor.start <= n.start < anchor.end]
                # Preserve the anchor ID when switching between a picture and
                # a text box; only the latter has a nested text paragraph.
                ids = old[-len(paragraphs):] if old else []
                missing = len(paragraphs)-len(ids)
                ids = [str(i) for i in range(next_id,next_id+missing)] + ids
                next_id += missing
                if next_id > 2**32:
                    raise ValueError("No paragraph identifiers available for the watermark")
                return new.patch([new.attribute_edit(n,'id',v) for n,v in zip(paragraphs,ids)])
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
        # Other objects may share the picture after another editor has saved the document.
        # Remove the old binary only when the resulting XML has no reference to its ID.
        unused = set(assets) - {current_id}
        if unused:
            for path in z.namelist():
                if path == base or not path.lower().endswith(('.xml', '.hpf')): continue
                part = changed[path] if path in changed else z.read(path)
                if part:
                    for node in XmlPart(part).elements: unused.difference_update(node.attrs.values())
                if not unused: break
            for key in unused:
                item = assets[key]
                manifest_edits.append((item.start, item.end, b''))
                if sum(i.attrs.get('href') == item.attrs['href'] for i in items) == 1:
                    changed[item.attrs['href']] = None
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


def binary_watermark(data, args, read):
    with tempfile.TemporaryDirectory() as directory:
        work = Path(directory)
        runtime = os.environ.get('RHWP_BIN','rhwp')
        if read:
            source, projection = work/'source.hwp', work/'source.hwpx'
            source.write_bytes(data)
            subprocess.run([runtime,'export-hwpx',source,projection],check=True,timeout=40,
                           stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
            return process(load_file(projection),args,True)
        def signature(source, path):
            marks = process(source, {}, read=True, binary=True)[1]
            with tempfile.TemporaryDirectory(dir=work) as output:
                subprocess.run([runtime,'export-svg',path,'-o',output],check=True,timeout=60,
                               stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
                pages = sorted(Path(output).glob('*.svg'))
                if not pages or sum(p.stat().st_size for p in pages) > MAX_EXPANDED:
                    raise ValueError("The printed pages could not be verified within the document limit")
                return marks, [hashlib.sha256(p.read_bytes()).digest() for p in pages]
        def edit(source):
            result, report = process(source,args,binary=True)
            candidate = work/'edited.hwpx'
            candidate.write_bytes(result)
            if report['changedCount'] and signature(source,work/'source.hwpx') == signature(result,candidate):
                report['changedCount'] = 0
            return candidate,report
        def recover_ids(source, original, baseline):
            if not process(source,{},True)[1]['watermarks']:
                return None
            with zipfile.ZipFile(io.BytesIO(source)) as archive:
                sections = sum(bool(re.fullmatch(r'Contents/section\d+\.xml',item)) for item in archive.namelist())
            return recover_paragraph_ids(source,original,baseline,sections)
        output, report = edit_binary_projection(data,work,edit,signature,recover_ids)
        return load_file(output),report


def reply(request):
    params = request.get('params', {})
    if request['method'] == 'initialize':
        from hwpx_revision_mcp import reply as shared_reply
        info = shared_reply(request)
        info['serverInfo'] = {'name': 'rhwp-watermark', 'version': '1.1.0'}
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
        source = load_file(src)
        binary = source.startswith(bytes.fromhex('d0cf11e0a1b11ae1'))
        operation = binary_watermark if binary else process
        data, result = operation(source, args, name == READ['name'])
        if data is not None:
            output = Path(args['output'])
            suffix = '.hwp' if binary else '.hwpx'
            if output.resolve() == src.resolve() or output.exists() or output.suffix.lower() != suffix:
                raise ValueError("Specify a new " + suffix + " output path")
            # Publish only a complete ZIP, without replacing an existing destination.
            with tempfile.NamedTemporaryFile(dir=output.parent, delete=False) as tmp:
                temporary = tmp.name
            try:
                Path(temporary).write_bytes(data)
                os.link(temporary, output)
            finally: os.unlink(temporary)
            result.update(output=str(output), outputFormat='hwp5' if binary else 'hwpx')
        return {'content': [{'type':'text','text':json.dumps(result,ensure_ascii=False)}], 'structuredContent': result}
    except (subprocess.SubprocessError, OSError, KeyError, TypeError, ValueError, RuntimeError, expat.ExpatError, zipfile.BadZipFile, zlib.error) as err:
        return {'isError': True, 'content': [{'type':'text','text':str(err)}]}


if __name__ == '__main__':
    serve(reply)
