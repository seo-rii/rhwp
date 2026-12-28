#!/usr/bin/env python3
"""Source-preserving HWP/HWPX tracked changes over MCP stdio (Python 3.10+)."""

from functools import lru_cache
from datetime import datetime, timezone
import hashlib
import html
import io
from itertools import islice
import json
import os
import re
import struct
import subprocess
import shutil
import sys
import zlib
import tempfile
import zipfile
from collections import Counter, defaultdict
from dataclasses import dataclass, field
from pathlib import Path
from xml.parsers import expat

HEAD = "http://www.hancom.co.kr/hwpml/2011/head}"
PARA = "http://www.hancom.co.kr/hwpml/2011/paragraph}"
MARKS = {PARA + kind.lower() + end: (kind, end)
         for kind in ("Insert", "Delete") for end in ("Begin", "End")}
FORMAT = {"CharShape": (PARA + "run", "charTcId", "charPrIDRef", "charshapeID", HEAD + "charPr"),
          "ParaShape": (PARA + "p", "paraTcId", "paraPrIDRef", "parashapeID", HEAD + "paraPr")}
MAX_FILE = 40 * 1024 * 1024
MAX_EXPANDED = 160 * 1024 * 1024
TAG_END = re.compile(rb"""(?:[^>"']+|"[^"]*"|'[^']*')*>""")
ATTR = re.compile(rb"""\s+([^\s=<>/]+)\s*=\s*(["'])(.*?)\2""", re.S)


@dataclass(eq=False)
class Element:
    name: str
    attrs: dict
    start: int
    body: int
    parent: object
    empty: bool
    close: int = 0
    end: int = 0
    children: list = field(default_factory=list)


class XmlPart:
    """Retain source byte offsets. A decision patches only the affected XML tokens."""

    def __init__(self, data):
        if len(data) > 24 * 1024 * 1024:
            raise ValueError("HWPX XML part too large")
        data.decode("utf-8-sig")
        self.data = data
        self.elements = []
        stack = []
        parser = expat.ParserCreate(namespace_separator="}")

        def open_tag(name, attrs):
            if len(self.elements) >= 250_000 or len(stack) >= 256:
                raise ValueError("HWPX XML structure too large")
            start = parser.CurrentByteIndex
            match = TAG_END.match(data, start)
            if not match:
                raise ValueError("Invalid XML start tag")
            body = match.end()
            node = Element(name, attrs, start, body, stack[-1] if stack else None,
                           data[body - 2:body] == b"/>")
            if stack:
                stack[-1].children.append(node)
            stack.append(node)
            self.elements.append(node)

        def close_tag(_):
            node = stack.pop()
            node.close = node.body if node.empty else parser.CurrentByteIndex
            node.end = node.body if node.empty else data.index(b">", node.close) + 1

        def reject_doctype(*_):
            raise ValueError("HWPX XML DTD is unsupported")

        parser.StartElementHandler = open_tag
        parser.EndElementHandler = close_tag
        parser.StartDoctypeDeclHandler = reject_doctype
        parser.Parse(data, True)

    def attribute_edit(self, element, name, value):
        for match in ATTR.finditer(self.data, element.start, element.body):
            if match[1] == name.encode():
                if value is None:
                    return (match.start(), match.end(), b"")
                return (match.start(3), match.end(3), value.encode())
        raise ValueError("Missing source attribute " + name)

    def patch(self, edits):
        chunks = []
        offset = 0
        for start, end, new in sorted(set(edits)):
            if start < offset:
                raise ValueError("Overlapping revision edits")
            chunks.extend([self.data[offset:start], new])
            offset = end
        chunks.append(self.data[offset:])
        return b"".join(chunks)


def direct_cell_paragraphs(owner):
    """Index direct cells by table ordinal, anchor coordinates and inner paragraph."""
    result = {}
    tables = [table for run in owner.children if run.name == PARA + "run"
              for table in run.children if table.name == PARA + "tbl"]
    for table_index, table in enumerate(tables):
        cells = (cell for row in table.children if row.name == PARA + "tr"
                 for cell in row.children if cell.name == PARA + "tc")
        for cell in cells:
            addresses = [n for n in cell.children if n.name == PARA + "cellAddr"]
            sublists = [n for n in cell.children if n.name == PARA + "subList"]
            if len(addresses) != 1 or len(sublists) != 1:
                raise ValueError("Ambiguous table cell address")
            coords = [addresses[0].attrs.get(key, "") for key in ("rowAddr", "colAddr")]
            if not all(re.fullmatch(r"[0-9]{1,5}", value) for value in coords):
                raise ValueError("Invalid native table cell address")
            paragraphs = [n for n in sublists[0].children if n.name == PARA + "p"]
            for index, paragraph in enumerate(paragraphs):
                key = (table_index, int(coords[0]), int(coords[1]), index)
                if key in result:
                    raise ValueError("Duplicate table cell address")
                result[key] = (paragraph, cell, table)
    return result


def table_shell(xml, owner, entries):
    """Compare the exact outer bytes after excluding cell paragraphs and line caches."""
    cuts = [(para.start, para.end) for para, _, _ in entries.values()]
    cuts.extend((node.start, node.end) for node in owner.children if node.name == PARA + "linesegarray"
                and all(child.name == PARA + "lineseg" and not child.children for child in node.children))
    parts, offset = [], owner.start
    for begin, end in sorted(cuts):
        parts.append(xml.data[offset:begin])
        offset = end
    parts.append(xml.data[offset:owner.end])
    return b"".join(parts)


def ancestor(node, name):
    while node and node.name != name:
        node = node.parent
    return node


class Section:
    def __init__(self, data, revisions):
        self.xml = XmlPart(data)
        self.markers = defaultdict(list)
        self.spans = defaultdict(list)
        self.formats = defaultdict(list)
        self.incomplete = set()
        self.in_paragraph = defaultdict(list)
        self.ordinal = {}
        self.boundary_owners = defaultdict(set)
        self.content = defaultdict(list)
        active = {}
        for node in self.xml.elements:
            location = ancestor(node, PARA + "p")
            if location is node:
                self.ordinal[node] = len(self.ordinal)
            if node.name in MARKS:
                kind, end = MARKS[node.name]
                tc = node.attrs.get("TcId")
                identity = node.attrs.get("Id")
                if tc not in revisions or revisions[tc].attrs.get("type") != kind or identity is None or location is None:
                    raise ValueError("Revision marker has an invalid record or paragraph address")
                self.markers[tc].append(node)
                if node.attrs.get("paraend") in ("1", "true"):
                    self.boundary_owners[location].add(tc)
                key = (location, tc, identity)
                if end == "Begin":
                    if key in active:
                        self.incomplete.add(tc)
                    active[key] = node
                elif key in active:
                    begin = active.pop(key)
                    self.spans[tc].append((location, begin.end, node.start))
                    self.in_paragraph[location].append((tc, begin.end, node.start))
                # An extra end (a run split in Hancom files) encloses no content.
            for kind, (tag, attr, *_) in FORMAT.items():
                if node.name == tag and attr in node.attrs:
                    tc = node.attrs[attr]
                    if tc not in revisions or revisions[tc].attrs.get("type") != kind:
                        raise ValueError("Invalid tracked formatting reference")
                    self.formats[tc].append(node)
            if location is None or node.name in MARKS:
                continue
            if node.name == PARA + "t":
                start = node.body
                for child in node.children:
                    if start < child.start:
                        self.content[location].append((start, child.start, "text"))
                    start = child.end
                if start < node.close:
                    self.content[location].append((start, node.close, "text"))
            elif node.parent and node.parent.name in (PARA + "run", PARA + "t"):
                self.content[location].append((node.start, node.end, "object"))
        self.incomplete.update(key[1] for key in active)


def erase(node):
    return (node.start, node.end, b"")


def load_file(path):
    with open(path, "rb") as stream:
        data = stream.read(MAX_FILE + 1)
    if len(data) > MAX_FILE:
        raise ValueError("Document exceeds 40 MiB")
    return data


class Review:
    def __init__(self, data):
        self.data = data
        self.sha = hashlib.sha256(data).hexdigest()
        if data.startswith(bytes.fromhex("d0cf11e0a1b11ae1")):
            raise ValueError("HWP5 binary tracked revisions require a ViewText record reviewer")
        self.sections = {}
        with zipfile.ZipFile(io.BytesIO(data)) as z:
            entries = z.infolist()
            if (len(entries) > 4096 or len({e.filename for e in entries}) != len(entries)
                    or sum(e.file_size for e in entries) > MAX_EXPANDED or any(e.flag_bits & 1 for e in entries)):
                raise ValueError("Unsupported HWPX package size, encryption or duplicate parts")
            if z.read("mimetype").strip() != b"application/hwp+zip":
                raise ValueError("Expected an HWPX document")
            self.header = XmlPart(z.read("Contents/header.xml"))
            self.records = {}
            self.authors = {}
            self.style_ids = defaultdict(set)
            for node in self.header.elements:
                if node.name == HEAD + "trackChangeAuthor":
                    self.authors[node.attrs["id"]] = node.attrs.get("name", "")
                elif node.name == HEAD + "trackChange" and node.parent and node.parent.name == HEAD + "trackChanges":
                    tc = node.attrs["id"]
                    if tc in self.records:
                        raise ValueError("Duplicate tracked change id")
                    self.records[tc] = node
                elif node.name in (HEAD + "charPr", HEAD + "paraPr"):
                    self.style_ids[node.name].add(node.attrs.get("id"))
            for name in z.namelist():
                if not name.startswith("Contents/") or not name.endswith(".xml") or name == "Contents/header.xml":
                    continue
                part = z.read(name)
                if b"TcId" in part:
                    self.sections[name] = Section(part, self.records)

    def decision(self, tc, decision):
        record = self.records[tc]
        kind = record.attrs["type"]
        remove = (kind, decision) in (("Insert", "reject"), ("Delete", "accept"))
        edits = {}
        locations = 0
        for name, part in self.sections.items():
            changes = []
            dirty = set()
            markers = part.markers.get(tc, [])
            spans = part.spans.get(tc, [])
            refs = part.formats.get(tc, [])
            locations += len(spans) + len(refs)
            if tc in part.incomplete or (markers and not spans):
                raise ValueError("Incomplete change range")
            boundaries = [m for m in markers if m.attrs.get("paraend") in ("1", "true")]
            for mark in boundaries:
                p = ancestor(mark, PARA + "p")
                siblings = p.parent.children
                index = siblings.index(p)
                next_p = siblings[index + 1] if index + 1 < len(siblings) else None
                if not next_p or next_p.name != PARA + "p":
                    raise ValueError("Tracked paragraph end has no adjacent paragraph in the same list")
                if part.boundary_owners[p] - {tc}:
                    raise ValueError("Another revision owns the same paragraph boundary")
                if next_p.attrs.get("paraTcId") and remove:
                    raise ValueError("Joining the paragraph would remove an independent tracked format")
                if p.empty or next_p.empty:
                    raise ValueError("Empty element in a tracked paragraph join")
                # A change can touch a paragraph mark separately from its text.
                # Keep the first paragraph's properties when removing that mark.
                if remove:
                    changes.extend([(p.close, p.end, b""), (next_p.start, next_p.body, b"")])
                elif next_p.attrs.get("merged") in ("1", "true"):
                    changes.append(part.xml.attribute_edit(next_p, "merged", "0"))
                dirty.update((p, next_p))
            if kind in FORMAT:
                _, attr, current_ref, previous_ref, table = FORMAT[kind]
                for node in refs:
                    changes.append(part.xml.attribute_edit(node, attr, None))
                    if decision == "reject":
                        previous = record.attrs.get(previous_ref)
                        if previous not in self.style_ids[table]:
                            raise ValueError("Previous formatting does not exist")
                        changes.append(part.xml.attribute_edit(node, current_ref, previous))
                        dirty.add(ancestor(node, PARA + "p"))
            elif kind in ("Insert", "Delete"):
                changes.extend(erase(mark) for mark in markers)
                for paragraph, start, end in spans:
                    if remove and any(other != tc and left < end and right > start
                                      for other, left, right in part.in_paragraph[paragraph]):
                        raise ValueError("Removing this text would also modify an overlapping tracked change")
                    for left, right, mode in part.content[paragraph]:
                        if not (start <= left < right <= end):
                            continue
                        if remove:
                            if mode == "object" and b"TcId" in part.xml.data[left:right]:
                                raise ValueError("Object contains another tracked change")
                            changes.append((left, right, b""))
                            dirty.add(paragraph)
            else:
                raise ValueError("Unsupported tracked change type " + kind)
            if remove or boundaries or (kind in FORMAT and decision == "reject"):
                dirty.update(paragraph for paragraph, _, _ in spans)
                for p in dirty:
                    if p:
                        changes.extend(erase(n) for n in p.children if n.name == PARA + "linesegarray")
            if changes:
                edits[name] = changes
        if not locations:
            raise ValueError("No matching revision location in this document")
        container = record.parent
        count = sum(n.name == HEAD + "trackChange" for n in container.children)
        edits["Contents/header.xml"] = [erase(container)] if count == 1 and len(container.children) == 1 else [
            erase(record), self.header.attribute_edit(container, "itemCnt", str(count - 1))]
        return edits

    def preview(self, tc):
        sample = ""
        for part in self.sections.values():
            ranges = list(part.spans.get(tc, ()))
            for node in part.formats.get(tc, ()):
                ranges.append((ancestor(node, PARA + "p"), node.body, node.close))
            for paragraph, start, end in ranges:
                for left, right, mode in part.content[paragraph]:
                    if start <= left < right <= end:
                        if mode == "object":
                            sample += " [개체] "
                        else:
                            # Decode XML entities, retaining the wire excerpt's Unicode boundaries.
                            sample += html.unescape(part.xml.data[left:min(right, left + 1000)].decode("utf-8", "ignore"))
                        if len(sample) >= 150:
                            return sample[:150]
        return sample

    def locations(self, tc):
        for name, part in self.sections.items():
            boundaries = {m.start for m in part.markers.get(tc, ()) if m.attrs.get("paraend") in ("1", "true")}
            for paragraph, start, end in part.spans.get(tc, ()):
                yield {"part": name, "paragraph": part.ordinal[paragraph],
                       "startByte": start, "endByte": end, **({"paragraphEnd": True} if end in boundaries else {})}
            for node in part.formats.get(tc, ()):
                paragraph = ancestor(node, PARA + "p")
                yield {"part": name, "paragraph": part.ordinal[paragraph],
                       "startByte": node.start, "endByte": node.body}

    def list(self, offset):
        if type(offset) is not int or not 0 <= offset <= len(self.records):
            raise ValueError("Invalid revision offset")
        items = []
        for tc in list(self.records)[offset:offset + 20]:
            attrs = self.records[tc].attrs
            count = sum(len(s.spans.get(tc, [])) + len(s.formats.get(tc, [])) for s in self.sections.values())
            item = {"id": tc, "kind": attrs["type"], "date": attrs.get("date", ""),
                    "author": self.authors.get(attrs.get("authorID"), ""),
                    "hidden": attrs.get("hide") in ("true", "1"), "spanCount": count}
            for decision in ("accept", "reject"):
                key = "can" + decision.title()
                try:
                    self.decision(tc, decision)
                    item[key] = True
                except ValueError as e:
                    item[key] = False
                    item[decision + "Reason"] = str(e)
            item["preview"] = self.preview(tc)
            item["locations"] = list(islice(self.locations(tc), 8))
            items.append(item)
        result = {"sha256": self.sha, "total": len(self.records), "revisions": items}
        if offset + len(items) < len(self.records):
            result["nextOffset"] = offset + len(items)
        return result

    def decide(self, tc, decision, expected, output):
        if expected != self.sha:
            raise ValueError("Source changed; list revisions again")
        if decision not in ("accept", "reject") or tc not in self.records:
            raise ValueError("Unknown tracked change or decision")
        edits = self.decision(tc, decision)
        result, reviewed = self.rebuild(edits, set(self.records) - {tc})
        publish(result, output, ".hwpx")
        return {"sha256": reviewed.sha, "sourceSha256": self.sha, "id": tc, "decision": decision,
                "remaining": len(reviewed.records), "written": True}

    def track_replacement(self, section, paragraph, original, replacement, author, expected, output, cell=None):
        if expected != self.sha:
            raise ValueError("Source changed; read the current document again")
        if any(type(n) is not int or n < 0 for n in (section, paragraph)):
            raise ValueError("Invalid section or paragraph")
        boundary = None
        if "\n" in original or "\n" in replacement:
            marked, plain = (original, replacement) if "\n" in original else (replacement, original)
            if marked.count("\n") != 1 or marked.replace("\n", "") != plain or marked.startswith("\n") or marked.endswith("\n"):
                raise ValueError("A tracked paragraph split or join requires text on both sides of exactly one paragraph break")
            boundary = "join" if marked == original else "split"
            anchor, following = marked.split("\n")
        if (not original or original == replacement or not author.strip() or len(author) > 128
                or any(ord(c) < 32 for c in (original + replacement).replace("\n", "") + author)):
            raise ValueError("Provide a distinct plain-text replacement and reviewer")
        name = f"Contents/section{section}.xml"
        if name not in self.sections:
            with zipfile.ZipFile(io.BytesIO(self.data)) as source:
                if name not in source.namelist():
                    raise ValueError("Section does not exist")
                self.sections[name] = Section(source.read(name), self.records)
        part = self.sections[name]
        top = [p for p in part.xml.elements[0].children if p.name == PARA + "p"]
        if paragraph >= len(top):
            raise ValueError("Top-level paragraph does not exist")
        p = top[paragraph]
        if cell is not None:
            if (not isinstance(cell, dict) or set(cell) != {"table", "row", "column", "paragraph"} or
                    any(type(v) is not int or v < 0 for v in cell.values())):
                raise ValueError("Invalid tracked cell address")
            # The table ordinal belongs to this body paragraph. Only owning
            # runs, rows and cells participate; nested tables have their own list.
            tables = [t for run in p.children if run.name == PARA + "run"
                      for t in run.children if t.name == PARA + "tbl"]
            if cell["table"] >= len(tables):
                raise ValueError("Table not found in the target paragraph")
            table = tables[cell["table"]]
            matches = [c for row in table.children if row.name == PARA + "tr"
                       for c in row.children if c.name == PARA + "tc"
                       for pos in c.children if pos.name == PARA + "cellAddr" and
                       pos.attrs.get("rowAddr") == str(cell["row"]) and pos.attrs.get("colAddr") == str(cell["column"])]
            if len(matches) != 1 or matches[0].attrs.get("protect") not in (None, "0", "false"):
                raise ValueError("The target cell is missing, ambiguous or protected")
            lists = [n for n in matches[0].children if n.name == PARA + "subList"]
            paras = [n for li in lists for n in li.children if n.name == PARA + "p"]
            if len(lists) != 1 or cell["paragraph"] >= len(paras):
                raise ValueError("Paragraph not found in the target cell")
            if ("paraTcId" in p.attrs or p.attrs.get("merged") in ("1", "true") or part.boundary_owners[p]
                    or "charTcId" in table.parent.attrs or
                    any(left < table.end and right > table.start for _, left, right in part.in_paragraph[p])
                    or any(ancestor(n, PARA + "p") is p for tc in part.incomplete for n in part.markers[tc])):
                raise ValueError("Table anchor overlaps another tracked change")
            p = paras[cell["paragraph"]]
        if p.end - p.start > 512 * 1024:
            raise ValueError("Target paragraph is too large for a tracked text proposal")
        if "paraTcId" in p.attrs or p.attrs.get("merged") in ("1", "true") or part.boundary_owners[p]:
            raise ValueError("Paragraph has tracked formatting or a tracked boundary")
        if any(ancestor(n, PARA + "p") is p for tc in part.incomplete for n in part.markers[tc]):
            raise ValueError("Paragraph has incomplete tracked changes")

        ranges = text_ranges(part, p)
        neighbour = None
        if boundary:
            # A paragraph-end revision must own the actual boundary. Fields,
            # nested controls and independently tracked ranges have other owners.
            first_text = boundary_text(part, p, ranges)
            if boundary == "join":
                siblings = p.parent.children
                pos = siblings.index(p) + 1
                if pos >= len(siblings) or siblings[pos].name != PARA + "p":
                    raise ValueError("There is no adjacent paragraph in the same text list")
                neighbour = siblings[pos]
                second_text = boundary_text(part, neighbour, text_ranges(part, neighbour))
                if not first_text.endswith(anchor) or not second_text.startswith(following):
                    raise ValueError("Original text does not match both sides of the paragraph boundary")
                original = anchor
            else:
                if set(p.attrs) - {"id", "merged", "paraPrIDRef", "styleIDRef", "columnBreak", "pageBreak"}:
                    raise ValueError("Splitting this paragraph would duplicate unknown paragraph properties")
        match = None
        for chars in ranges:
            decoded = "".join(c[0] for c in chars)
            pos = decoded.find(original)
            if pos >= 0:
                if match is not None or decoded.find(original, pos + 1) >= 0:
                    raise ValueError("Original text occurs more than once in the paragraph")
                match = chars[pos:pos + len(original)]
        if not match:
            raise ValueError("Original text must match contiguous text in the paragraph")
        if (any("charTcId" in c[3].attrs for c in match)
                or any(a < match[-1][2] and b > match[0][1] for _, a, b in part.in_paragraph[p])):
            raise ValueError("Original text overlaps another tracked change")
        prefix, suffix = change_window(original, replacement)
        changed = match[prefix:len(original) - suffix]
        # Pure insertion inherits the preceding character's style, or the
        # following character's style at the start of the anchor.
        first = changed[0] if changed else match[max(0, prefix - 1)]
        left = first[2] if not changed and prefix else first[1]
        right = changed[-1][2] if changed else left
        last = changed[-1] if changed else first
        new_text = replacement[prefix:len(replacement) - suffix]
        structural_edits = []
        if boundary:
            first = last = match[len(anchor) - 1]
            left = right = first[2]
            changed, new_text = (match, "") if boundary == "join" else ([], "\n")
        refs = [n for n in self.header.elements if n.name == HEAD + "refList"]
        if len(refs) != 1 or refs[0].empty:
            raise ValueError("Expected a single populated header reference list")
        ref = refs[0]
        head_prefix = xml_prefix(self.header, ref)
        start_prefix = xml_prefix(part.xml, first[4])
        end_prefix = xml_prefix(part.xml, last[4])
        groups = {}
        for group_name, item_name in (("trackChanges", "trackChange"), ("trackChangeAuthors", "trackChangeAuthor")):
            groups_found = [n for n in ref.children if n.name == HEAD + group_name]
            if len(groups_found) > 1:
                raise ValueError("Duplicate tracked change metadata container")
            if groups_found:
                group = groups_found[0]
                if any(n.name != HEAD + item_name for n in group.children) or str(len(group.children)) != group.attrs.get("itemCnt"):
                    raise ValueError("Inconsistent tracked change metadata count")
                groups[group_name] = group

        author_id = next((k for k, v in self.authors.items() if v == author), None)
        new_author = author_id is None
        if new_author:
            author_id = str(next_xml_id(self.authors))
        tc = next_xml_id(self.records)
        marker_id = next_xml_id(n.attrs["Id"] for sec in self.sections.values()
                                for markers in sec.markers.values() for n in markers)
        timestamp = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
        inserted = []
        text_edits = defaultdict(bytearray)
        records = []
        for kind, needed in (("Delete", bool(changed)), ("Insert", bool(new_text))):
            if not needed:
                continue
            identifier = str(tc + len(inserted))
            marker = marker_id + len(inserted)
            inserted.append((kind, identifier))
            if boundary:
                mark = kind.lower()
                fragment = (f'<{start_prefix}{mark}Begin Id="{marker}" TcId="{identifier}"/>'
                            f'<{start_prefix}{mark}End Id="{marker}" TcId="{identifier}" paraend="1"/>').encode()
                if boundary == "split":
                    run, text = first[3:5]
                    if set(run.attrs) - {"charPrIDRef"} or set(text.attrs) - {"http://www.w3.org/XML/1998/namespace}space"}:
                        raise ValueError("Splitting this run would duplicate unknown properties")
                    source = part.xml.data
                    # The original paragraph keeps its ID and page/column break.
                    # A zero paragraph ID is the native unassigned value.
                    extra = [(a - p.start, b - p.start, new)
                             for key in ("id", "pageBreak", "columnBreak") if key in p.attrs
                             for a, b, new in [part.xml.attribute_edit(p, key, "0")]]
                    header = source[p.start:p.body]
                    for a, b, new in sorted(extra, reverse=True):
                        header = header[:a] + new + header[b:]
                    fragment += (source[text.close:text.end] + source[run.close:run.end] + source[p.close:p.end] +
                                 header + source[run.start:run.body] + source[text.start:text.body])
                else:
                    if "merged" in neighbour.attrs:
                        structural_edits.append(part.xml.attribute_edit(neighbour, "merged", "1"))
                    else:
                        structural_edits.append((neighbour.body - 1, neighbour.body - 1, b' merged="1"'))
                    structural_edits.extend(erase(n) for n in neighbour.children if n.name == PARA + "linesegarray")
                text_edits[left].extend(fragment)
            elif kind == "Delete":
                text_edits[left].extend(f'<{start_prefix}deleteBegin Id="{marker}" TcId="{identifier}"/>'.encode())
                text_edits[right].extend(f'<{end_prefix}deleteEnd Id="{marker}" TcId="{identifier}" paraend="0"/>'.encode())
            else:
                # Keep inserted text in the first changed run. Adjacent markers
                # at the same byte offset must be emitted in document order.
                fragment = (f'<{start_prefix}insertBegin Id="{marker}" TcId="{identifier}"/>'
                            + html.escape(new_text, quote=False)
                            + f'<{start_prefix}insertEnd Id="{marker}" TcId="{identifier}" paraend="0"/>').encode()
                if first[4] is last[4]:
                    text_edits[right].extend(fragment)
                else:
                    text_edits[left][:0] = fragment
            records.append(f'<{head_prefix}trackChange type="{kind}" date="{timestamp}" authorID="{author_id}" hide="{int(kind == "Delete")}" id="{identifier}"/>')

        def container_edits(group_name, fragments):
            if not fragments:
                return []
            contents = "".join(fragments)
            group = groups.get(group_name)
            if group:
                count = self.header.attribute_edit(group, "itemCnt", str(len(group.children) + len(fragments)))
                if group.empty:
                    qname = xml_prefix(self.header, group) + group_name
                    return [count, (group.body - 2, group.body, f">{contents}</{qname}>".encode())]
                return [count, (group.close, group.close, contents.encode())]
            position = ref.close
            if group_name == "trackChanges" and "trackChangeAuthors" in groups:
                position = groups["trackChangeAuthors"].start
            return [(position, position, f'<{head_prefix}{group_name} itemCnt="{len(fragments)}">{contents}</{head_prefix}{group_name}>'.encode())]

        metadata = container_edits("trackChanges", records)
        if new_author:
            author_tag = f'<{head_prefix}trackChangeAuthor name="{html.escape(author, quote=True)}" mark="1" id="{author_id}"/>'
            authors = container_edits("trackChangeAuthors", [author_tag])
            if len(metadata) == len(authors) == 1 and metadata[0][:2] == authors[0][:2]:
                a, b, changes = metadata[0]
                metadata = [(a, b, changes + authors[0][2])]
            else:
                metadata += authors
        edits = {name: structural_edits + [(pos, pos, bytes(markers)) for pos, markers in text_edits.items()] + [erase(n) for n in p.children if n.name == PARA + "linesegarray"],
                 "Contents/header.xml": metadata}
        expected_ids = set(self.records) | {i for _, i in inserted}
        data, reopened = self.rebuild(edits, expected_ids)
        for kind, identifier in inserted:
            if reopened.records[identifier].attrs["type"] != kind or len(list(reopened.locations(identifier))) != 1:
                raise ValueError("New tracked range failed verification")
            reopened.decision(identifier, "accept")
            reopened.decision(identifier, "reject")
        publish(data, output, ".hwpx")
        ids = dict(inserted)
        return {"written": True, "sourceSha256": self.sha, "sha256": reopened.sha, "remaining": len(expected_ids),
                "section": section, "paragraph": paragraph, **({"cell": cell} if cell is not None else {}), "deleteId": ids.get("Delete"), "insertId": ids.get("Insert")}

    def preserve_edits(self, before, after, expected, output):
        if self.sha != expected or not self.records:
            raise ValueError("Expected the original pending revision source")
        edits, changes = self.projected_text_changes(before,after)
        result, reviewed = self.rebuild(edits,set(self.records)) if changes else (self.data,self)
        publish(result,output,'.hwpx')
        return {"written":True,"sourceSha256":self.sha,"sha256":reviewed.sha,"remaining":len(reviewed.records),"count":len(changes)}

    def projected_text_changes(self, before, after):
        edits = {}
        changes = []
        with zipfile.ZipFile(io.BytesIO(self.data)) as source, zipfile.ZipFile(io.BytesIO(before)) as previous, zipfile.ZipFile(io.BytesIO(after)) as edited:
            for archive in (previous,edited):
                parts = archive.infolist()
                if len(parts)>4096 or len({f.filename for f in parts})!=len(parts) or sum(f.file_size for f in parts)>MAX_EXPANDED:
                    raise ValueError("Invalid editor projection package")
            if set(previous.namelist()) != set(edited.namelist()):
                raise ValueError("Editor changed package structure")
            for part_name in previous.namelist():
                old, new = previous.read(part_name), edited.read(part_name)
                if old == new:
                    continue
                if not re.fullmatch(r'Contents/section\d+\.xml',part_name):
                    raise ValueError("Editor changed a non-body part: "+part_name)
                original = self.sections.get(part_name)
                if original is None:
                    original = Section(source.read(part_name),self.records)
                    self.sections[part_name] = original
                old_xml, new_xml = XmlPart(old), XmlPart(new)
                def body(xml):
                    return [n for n in xml.elements[0].children if n.name == PARA+'p']
                source_paras, old_paras, new_paras = map(body,(original.xml,old_xml,new_xml))
                if not len(source_paras) == len(old_paras) == len(new_paras):
                    raise ValueError("Body paragraph boundaries changed")
                replacements, source_edits = [], []
                def text_nodes(xml, para):
                    nodes = []
                    if any(key.endswith('TcId') for key in para.attrs):
                        return None
                    for run in para.children:
                        if run.name == PARA+'linesegarray':
                            continue
                        if (run.name != PARA+'run' or len(run.children) != 1
                                or any(key.endswith('TcId') for key in run.attrs)):
                            return None
                        node = run.children[0]
                        if node.name != PARA+'t' or node.children:
                            return None
                        content = b'' if node.empty else xml.data[node.body:node.close]
                        if b'<' in content or b'\r' in content:
                            return None
                        nodes.append((node,html.unescape(content.decode())))
                    return nodes or None
                source_values = [text_nodes(original.xml,p) for p in source_paras]
                frequencies = Counter(''.join(value for _,value in nodes) for nodes in source_values if nodes)
                opened, linked = set(), set()
                for n in original.xml.elements:
                    if n.name == PARA+'p' and opened:
                        linked.add(n)
                    elif n.name == PARA+'fieldBegin': opened.add(('field',n.attrs.get('id')))
                    elif n.name == PARA+'fieldEnd': opened.discard(('field',n.attrs.get('beginIDRef')))
                    elif n.name in MARKS:
                        kind, side = MARKS[n.name]
                        key = (kind,n.attrs.get('Id'),n.attrs.get('TcId'))
                        if side=='Begin': opened.add(key)
                        else: opened.discard(key)
                def skeleton(xml,p,nodes=()):
                    # Studio repaginates subsequent paragraphs after typing. Only
                    # native line-segment cache entries may differ in those rows.
                    pieces=[(node.body,node.close) for node,_ in nodes if not node.empty]
                    pieces.extend((n.start,n.end) for n in p.children if n.name==PARA+'linesegarray'
                                  and all(c.name==PARA+'lineseg' and not c.children for c in n.children))
                    data=xml.data[p.start:p.end]
                    for start,end in sorted(pieces,reverse=True):
                        data=data[:start-p.start]+data[end-p.start:]
                    return data
                targets=[]
                for index,(a,b) in enumerate(zip(old_paras,new_paras)):
                    if old[a.start:a.end]==new[b.start:b.end]:
                        continue
                    replacements.append((a.start,a.end,new[b.start:b.end]))
                    if skeleton(old_xml,a)==skeleton(new_xml,b):
                        continue
                    before_cells,after_cells=direct_cell_paragraphs(a),direct_cell_paragraphs(b)
                    if not before_cells and not after_cells:
                        targets.append((index,None,source_paras[index],a,b))
                        continue
                    if (before_cells.keys()!=after_cells.keys()
                            or table_shell(old_xml,a,before_cells)!=table_shell(new_xml,b,after_cells)):
                        raise ValueError("The editor changed a table position or surrounding table properties")
                    owner=source_paras[index]
                    source_cells=direct_cell_paragraphs(owner)
                    for key,(previous_cell,_,_) in before_cells.items():
                        current_cell=after_cells[key][0]
                        if skeleton(old_xml,previous_cell)==skeleton(new_xml,current_cell):
                            continue
                        match=source_cells.get(key)
                        if not match:
                            raise ValueError("Missing original table cell")
                        para,c,table=match
                        previous_key=(*key[:3],key[3]-1)
                        previous_in_cell=source_cells.get(previous_key)
                        if (previous_in_cell and original.boundary_owners.get(previous_in_cell[0])):
                            raise ValueError("A pending paragraph boundary precedes the edited cell paragraph")
                        if (c.attrs.get('protect') not in (None,'0','false') or owner in linked
                                or any(k.endswith('TcId') for k in (*owner.attrs,*table.parent.attrs))
                                or original.boundary_owners.get(owner) or owner.attrs.get("merged") in ("1","true")
                                or any(left < table.end and right > table.start for _,left,right in original.in_paragraph.get(owner,()))
                                or any(ancestor(n,PARA+'p') is owner for tc in original.incomplete for n in original.markers[tc])):
                            raise ValueError("A protected or tracked table anchor contains the edited cell")
                        targets.append((index,key,para,previous_cell,current_cell))
                for index,cell,orig,a,b in targets:
                    actual = text_nodes(original.xml,orig) if cell else source_values[index]
                    prev, curr = text_nodes(old_xml,a), text_nodes(new_xml,b)
                    if not actual or not prev or not curr or len(prev) != len(curr):
                        raise ValueError("The source paragraph or editor operation is not plain formatted text")
                    old_runs = [value for _,value in prev]
                    new_runs = [value for _,value in curr]
                    if [value for _,value in actual] != old_runs or old_runs == new_runs:
                        raise ValueError("The source and projected text run boundaries must match")
                    old_text, new_text = ''.join(old_runs), ''.join(new_runs)
                    if (not cell and frequencies[old_text] != 1) or old_text == new_text:
                        raise ValueError("The source paragraph text must be unique and changed")
                    if original.in_paragraph.get(orig):
                        raise ValueError("A pending revision overlaps the edited paragraph")
                    # Reject multi-paragraph fields and unmatched revision boundaries.
                    if (orig in linked or original.boundary_owners.get(orig)
                            or (index and original.boundary_owners.get(source_paras[index-1]))):
                        raise ValueError("A pending control or paragraph boundary spans the edited paragraph")
                    # Each source run owns its formatting. Keep other runs, XML entities,
                    # source metadata and independent revision ranges byte-for-byte.
                    for (node, old_value), new_value in zip(actual,new_runs):
                        if old_value == new_value:
                            continue
                        if node.empty:
                            raise ValueError("A self-closing source text run cannot be expanded in place")
                        raw = original.xml.data[node.body:node.close]
                        left, right = change_window(old_value,new_value)
                        stop = len(old_value)-right
                        if b'&' in raw:
                            offsets = {len(old_value):len(raw)}
                            for i,token in enumerate(re.finditer(rb'&[^;]+;|[\xc0-\xf4][\x80-\xbf]+|[\x00-\x7f]',raw)):
                                if i in (left,stop):
                                    offsets[i] = token.start()
                            if left not in offsets or stop not in offsets:
                                raise ValueError("Cannot locate source character boundaries")
                            start, end = offsets[left], offsets[stop]
                        else:
                            start = len(old_value[:left].encode())
                            end = len(raw)-len(old_value[stop:].encode())
                        value = new_value[left:len(new_value)-right]
                        source_edits.append((node.body+start,node.body+end,html.escape(value,quote=False).encode()))
                    if skeleton(old_xml,a,prev)!=skeleton(new_xml,b,curr):
                        raise ValueError("The editor also changed formatting or paragraph controls")
                    source_edits.extend((n.start,n.end,b'') for n in orig.children if n.name==PARA+'linesegarray')
                    styles = [node.parent.attrs.get('charPrIDRef') for node,_ in prev]
                    changes.append((int(re.fullmatch(r'Contents/section(\d+)\.xml',part_name)[1]),index,
                                    old_text,new_text,tuple(zip(styles,old_runs,new_runs)),cell))
                if old_xml.patch(replacements)!=new:
                    raise ValueError("The editor changed section metadata outside the verified paragraphs")
                edits[part_name] = source_edits
        return edits, changes

    def rebuild(self, edits, expected_records):
        # Build and reopen the full result before publishing any output path.
        with tempfile.TemporaryFile() as temp:
            with zipfile.ZipFile(io.BytesIO(self.data)) as source, zipfile.ZipFile(temp, "w") as out:
                out.comment = source.comment
                for entry in source.infolist():
                    name = entry.filename
                    if name in edits:
                        part = self.header if name == "Contents/header.xml" else self.sections[name].xml
                        data = part.patch(edits[name])
                    else:
                        data = source.read(entry)
                    out.writestr(entry, data)
            temp.seek(0)
            result = temp.read(MAX_FILE + 1)
        if len(result) > MAX_FILE:
            raise ValueError("Output exceeds 40 MiB")
        reviewed = Review(result)
        if set(reviewed.records) != expected_records:
            raise ValueError("Resulting tracked changes failed verification")
        for name, part in self.sections.items():
            after = reviewed.sections.get(name)
            for identifier, nodes in part.markers.items():
                remaining = after.markers.get(identifier, ()) if after else ()
                if identifier in expected_records and [(n.name, n.attrs) for n in nodes] != [(n.name, n.attrs) for n in remaining]:
                    raise ValueError("An independent tracked range changed")
            for identifier, nodes in part.formats.items():
                if identifier in expected_records and len(nodes) != (len(after.formats.get(identifier, ())) if after else 0):
                    raise ValueError("An independent tracked formatting reference changed")
        return result, reviewed


def change_window(original, replacement):
    prefix = 0
    while prefix < min(len(original), len(replacement)) and original[prefix] == replacement[prefix]:
        prefix += 1
    suffix = 0
    while (suffix < min(len(original), len(replacement)) - prefix
           and original[-suffix - 1] == replacement[-suffix - 1]):
        suffix += 1
    return prefix, suffix


def text_ranges(part, p):
    # Collect characters from consecutive text nodes, keeping byte offsets and
    # their owning runs. Controls (including existing revision markers)
    # divide the paragraph into independent searchable ranges.
    ranges = [[]]
    for run in p.children:
        if run.name != PARA + "run":
            ranges.append([])
            continue
        for node in run.children:
            if node.name != PARA + "t":
                ranges.append([])
                continue
            left = node.body
            for child in [*node.children, None]:
                right = child.start if child else node.close
                raw = part.xml.data[left:right].decode("utf-8")
                if "<" in raw or "\r" in raw:
                    ranges.append([])
                else:
                    for token in re.finditer(r"&[^;]+;|[^&]", raw, re.S):
                        entity = token[0]
                        if entity.startswith("&#x"):
                            value = chr(int(entity[3:-1], 16))
                        elif entity.startswith("&#"):
                            value = chr(int(entity[2:-1]))
                        else:
                            value = {"&amp;": "&", "&lt;": "<", "&gt;": ">", "&apos;": "'", "&quot;": '"'}.get(entity, entity)
                        end = left + len(entity.encode())
                        ranges[-1].append((value, left, end, run, node))
                        left = end
                if child:
                    ranges.append([])
                    left = child.end
    return ranges


def boundary_text(part, para, groups):
    if (any(child.name not in (PARA + "run", PARA + "linesegarray") for child in para.children)
            or any(child.name != PARA + "t" or child.children or b"<" in part.xml.data[child.body:child.close] for run in para.children if run.name == PARA + "run" for child in run.children)
            or any("charTcId" in run.attrs for run in para.children)
            or "paraTcId" in para.attrs or para.attrs.get("merged") in ("1", "true")):
        raise ValueError("Tracked paragraph boundaries require adjacent plain-text paragraphs")
    return "".join(c[0] for group in groups for c in group)


def next_xml_id(values):
    ids = list(values)
    if any(not re.fullmatch(r"[0-9]{1,9}", value) for value in ids):
        raise ValueError("Unsupported non-numeric tracking identity")
    candidate = 1 + max((int(value) for value in ids), default=0)
    if candidate >= 999_999_999:
        raise ValueError("Tracking identity limit reached")
    return candidate


def xml_prefix(part, element):
    name = re.match(rb"<([^\s/>]+)", part.data[element.start:element.body])[1].decode()
    return name.rpartition(":")[0] + ":" if ":" in name else ""


def publish(data, output, extension):
    target = Path(output)
    if target.suffix.lower() != extension:
        raise ValueError("Output must be a new " + extension + " file")
    with tempfile.NamedTemporaryFile(dir=target.parent, prefix=".rhwp-review-") as staged:
        staged.write(data)
        staged.flush()
        os.link(staged.name, target)



def hwp_records(data):
    offset = 0
    while offset < len(data):
        if len(data) - offset < 4:
            raise ValueError("Truncated HWP5 record")
        header, = struct.unpack_from("<I", data, offset)
        offset += 4
        length = header >> 20
        if length == 4095:
            if len(data) - offset < 4:
                raise ValueError("Truncated HWP5 record length")
            length, = struct.unpack_from("<I", data, offset)
            offset += 4
        if length > len(data) - offset:
            raise ValueError("HWP5 record outside its source stream")
        yield header & 1023, (header >> 10) & 1023, data[offset:offset + length]
        offset += length


def patch_regular_streams(source, changes):
    # Restricted CFB v3 overwrite. Keep every other stream, directory entry,
    # sector and mini-stream intact. No new allocation or storage conversion.
    empty, end = 0xffffffff, 0xfffffffe
    head = source[:512]
    if (head[26:32] != bytes.fromhex("0300feff0900") or len(source) % 512
            or struct.unpack_from("<I", head, 56)[0] != 4096 or struct.unpack_from("<I", head, 72)[0]):
        raise ValueError("Requires a standard version 3 CFB allocation table without extended DIFAT")
    sector_count = len(source) // 512 - 1
    fat_ids = [i for i in struct.unpack_from("<109I", head, 76) if i != empty]
    if (not fat_ids or len(fat_ids) != struct.unpack_from("<I", head, 44)[0]
            or len(set(fat_ids)) != len(fat_ids) or max(fat_ids) >= sector_count):
        raise ValueError("Invalid CFB FAT directory")

    def sector_offset(number):
        return (number + 1) * 512

    def take(ids):
        return b"".join(source[sector_offset(i):sector_offset(i) + 512] for i in ids)

    fat = [entry[0] for entry in struct.iter_unpack("<I", take(fat_ids))]
    used = set(fat_ids)

    def chain(first):
        result = []
        i = first
        while i != end:
            if i >= min(len(fat), sector_count) or i in used:
                raise ValueError("Invalid or shared CFB sector chain")
            used.add(i)
            result.append(i)
            i = fat[i]
        return result

    directory = chain(struct.unpack_from("<I", head, 48)[0])
    mini_fat = chain(struct.unpack_from("<I", head, 60)[0])
    if len(mini_fat) != struct.unpack_from("<I", head, 64)[0]:
        raise ValueError("Invalid CFB mini-FAT")
    identified = {}
    entries = take(directory)
    section_names = []
    for i in range(0, len(entries), 128):
        entry = entries[i:i + 128]
        object_type = entry[66]
        if object_type not in (2, 5):
            continue
        name_len, = struct.unpack_from("<H", entry, 64)
        if not 2 <= name_len <= 64 or name_len % 2:
            raise ValueError("Invalid CFB stream name")
        name = entry[:name_len - 2].decode("utf-16-le")
        if re.fullmatch(r"Section\d+", name):
            section_names.append(name)
        length, = struct.unpack_from("<Q", entry, 120)
        if length < 4096 and object_type != 5:
            continue
        ids = chain(struct.unpack_from("<I", entry, 116)[0])
        if len(ids) != (length + 511) // 512:
            raise ValueError("Noncanonical CFB regular stream allocation")
        for key, (before, after) in changes.items():
            if key.rsplit("/", 1)[-1] == name and len(before) == length and take(ids)[:length] == before:
                if key in identified or not 4096 <= len(after) <= len(ids) * 512:
                    raise ValueError("Output requires a new or ambiguous CFB allocation")
                directory_offset = sector_offset(directory[i // 512]) + i % 512
                identified[key] = (directory_offset, ids)
    if sorted(section_names) != ["Section0", "Section0"] or set(identified) != set(changes):
        raise ValueError("Requires one regular ViewText section plus its final-mode BodyText section")

    result = bytearray(source)
    for key, (entry, ids) in identified.items():
        after = changes[key][1]
        struct.pack_into("<Q", result, entry + 120, len(after))
        keep = (len(after) + 511) // 512
        for index, i in enumerate(ids):
            if index >= keep - 1:
                fat_offset = sector_offset(fat_ids[i // 128]) + 4 * (i % 128)
                struct.pack_into("<I", result, fat_offset, end if index == keep - 1 else empty)
            pos = sector_offset(i)
            result[pos:pos + 512] = after[index * 512:(index + 1) * 512].ljust(512, b"\0")
    return bytes(result)


def body_review_anchors(view, body, metadata):
    """Match the complete text of three adjacent top-level paragraphs on both axes."""
    def windows(frames, project):
        paragraphs = []
        for index, (tag, level, raw, _) in enumerate(frames):
            if tag == 66 and level == 0:
                paragraphs.append([index, None, [], True])
            elif level == 1 and paragraphs:
                item = paragraphs[-1]
                if tag == 67:
                    if item[1] is not None:
                        item[3] = False
                    item[1] = raw
                elif tag == 70 and project:
                    if len(raw) % 12:
                        item[3] = False
                        continue
                    for left, right, key in struct.iter_unpack("<III", raw):
                        ident, kind = key & 0xffffff, key >> 24
                        if kind not in (16, 17):
                            continue
                        if not 1 <= ident <= len(metadata):
                            item[3] = False
                            continue
                        change = metadata[ident - 1]
                        if len(change) != 26 or int.from_bytes(change[:4], "little") != kind or change[22:] not in (bytes(4), b"\1\0\0\0"):
                            item[3] = False
                        elif change[22]:
                            item[2].append((left * 2, right * 2))
        texts = []
        for index, raw, hidden, valid in paragraphs:
            header = frames[index][2]
            if raw is None and len(header) >= 4 and int.from_bytes(header[:4], "little") & 0x7fffffff == 1:
                raw = b"\r\0"  # implicit terminator of an actual empty paragraph
            if not valid or not raw or len(raw) > 128 * 1024 or len(raw) % 2:
                texts.append(None)
                continue
            parts, start = [], 0
            for left, right in sorted(hidden):
                if not 0 <= left < right <= len(raw):
                    valid = False
                    break
                if left > start:
                    parts.append(raw[start:left])
                start = max(start, right)
            parts.append(raw[start:])
            text = b"".join(parts)
            texts.append(text if valid and text.endswith(b"\r\0") else None)
        unique = {}
        for i in range(1, len(texts) - 1):
            window = tuple(texts[i - 1:i + 2])
            if None not in window and len(window[1]) > 2:
                unique[window] = paragraphs[i][0] if window not in unique else None
        return unique
    source, final = windows(view, True), windows(body, False)
    return {vp: final[window] for window, vp in source.items() if vp is not None and final.get(window) is not None}


def text_records(frames, start, level, expected_runs=1):
    if start is None or start >= len(frames) or frames[start][:2] != (66, level):
        raise ValueError("This decision requires an unambiguous plain paragraph")
    header = frames[start][2]
    run_count = int.from_bytes(header[12:14], "little")
    if (len(header) != 24 or int.from_bytes(header[4:8], "little") or not run_count
            or (expected_runs is not None and run_count != expected_runs)):
        raise ValueError("The target has complex paragraph controls or multiple character runs")
    children = {}
    for i in range(start + 1, len(frames)):
        tag, depth, raw, _ = frames[i]
        if depth <= level:
            break
        if depth != level + 1 or tag not in (67, 68, 69, 70) or tag in children:
            raise ValueError("Unsupported nested HWP5 paragraph records")
        children[tag] = (i, raw)
    if 67 not in children or 68 not in children:
        raise ValueError("This decision requires a plain HWP5 paragraph")
    text = children[67][1]
    value = text.decode("utf-16-le")
    if (not value.endswith("\r") or any(ord(c) < 32 for c in value[:-1]) or
            int.from_bytes(header[:4], "little") & 0x7fffffff != len(text) // 2 or
            len(text) > 128 * 1024 or len(children[68][1]) != run_count*8 or children[68][1][:4] != bytes(4)):
        raise ValueError("Unsupported text, size or character offsets in the target paragraph")
    line = children.get(69, (None, b""))[1]
    if (int.from_bytes(header[16:18], "little") != bool(line) or
            line and (len(line) != 36 or line[:4] != bytes(4))):
        raise ValueError("This decision requires a single line with no internal line positions")
    return children

def character_style_units(fields):
    text = fields[67][1]
    runs = list(struct.iter_unpack("<II",fields[68][1]))
    result = []
    for i,(start,style) in enumerate(runs):
        end = runs[i+1][0] if i+1<len(runs) else len(text)//2
        if (not start < end <= len(text)//2 or (i and runs[i-1][1] == style)
                or 0xdc00 <= int.from_bytes(text[start*2:start*2+2],"little") <= 0xdfff):
            raise ValueError("The native character-style timeline is not canonical")
        result.extend([style]*(end-start))
    return result


def style_record(styles):
    return b''.join(struct.pack("<II",offset,style) for offset,style in enumerate(styles)
                    if offset == 0 or styles[offset-1] != style)


def set_text_and_styles(edits, header_id, header, fields, text, styles):
    shaped = style_record(styles)
    size = resize(header,len(text)//2)
    edits[header_id] = size[:12]+struct.pack("<H",len(shaped)//8)+size[14:]
    edits[fields[67][0]] = text
    if shaped != fields[68][1]:
        edits[fields[68][0]] = shaped


def resize(header, units):
    return struct.pack("<I", (int.from_bytes(header[:4], "little") & 0x80000000) | units) + header[4:]


def assemble(records, replaced, additions=None):
    result = bytearray()
    for i, (tag, level, original, header) in enumerate(records):
        if i not in replaced:
            result.extend(header + original)
        elif replaced[i] is not None:
            new = replaced[i]
            extended = len(header) == 8 or len(new) >= 4095
            result.extend(struct.pack("<I", tag | level << 10 | (4095 if extended else len(new)) << 20))
            if extended:
                result.extend(struct.pack("<I", len(new)))
            result.extend(new)
        if additions and i in additions:
            for tag, level, payload in additions[i]:
                if len(payload) >= 4095:
                    raise ValueError("The new HWP5 record exceeds the short-header limit")
                result.extend(struct.pack("<I", tag | level << 10 | len(payload) << 20) + payload)
    return bytes(result)


def encode_binary_changes(data, flags, before, new):
    changes = {}
    for name, raw in new.items():
        if flags & 1:
            compressor = zlib.compressobj(6, wbits=-15)
            encoded = compressor.compress(raw) + compressor.flush()
        else:
            encoded = raw
        if len(encoded) < 4096:
            raise ValueError("Resolved HWP5 stream would require mini-stream conversion")
        changes[name] = (before[name], encoded)
    return patch_regular_streams(data, changes)


def cell_headers(frames):
    # A single-paragraph cell's complete native LIST_HEADER identifies its
    # row, column, span, size, margins and formatting in both streams.
    cells = {}
    table = False
    for i, (tag, level, raw, _) in enumerate(frames):
        if level <= 1:
            table = tag == 71 and level == 1 and raw[:4] == b" lbt"
        if table and tag == 72 and level == 2 and len(raw) >= 34 and raw[:2] == b"\1\0":
            cells[raw] = i + 1 if raw not in cells else None
    return cells


def resolve_plain_text(view, body, paragraphs, view_edits, records, target, decision, body_anchors):
    """Verify both stored paragraph coordinate axes before editing their texts."""
    kind = int.from_bytes(records[target - 1][:4], "little")
    drop_text = (kind, decision) in ((16, "reject"), (17, "accept"))
    view_cells, body_cells = cell_headers(view), cell_headers(body)
    body_edits = {}
    for vp, paragraph in paragraphs.items():
        if not paragraph["removed"]:
            continue
        level = view[vp][1]
        if level == 0:
            bp = body_anchors().get(vp)
            if bp is None:
                raise ValueError("The body paragraph lacks a unique matching three-paragraph context")
        else:
            cell = view[vp - 1][2]
            if level != 2 or view_cells.get(cell) != vp or body_cells.get(cell) is None:
                raise ValueError("Cannot locate the same unique table cell in ViewText and BodyText")
            bp = body_cells[cell]
        source, final = text_records(view, vp, level, None), text_records(body, bp, level, None)
        if (70 not in source or 70 in final or
                view[vp][2][8:12] != body[bp][2][8:12] or body[bp][2][14:16] != bytes(2)):
            raise ValueError("The source and final paragraphs have different formatting or tracking")
        raw = source[67][1]
        units = len(raw) // 2
        hidden, selected = bytearray(units), bytearray(units)
        for left, right, key in paragraph["ranges"]:
            kind, tc = key >> 24, key & 0xffffff
            if not (0 <= left < right <= units and kind in (16, 17, 18, 19) and 1 <= tc <= len(records)
                    and int.from_bytes(records[tc - 1][:4], "little") == kind):
                raise ValueError("Unsupported independent tracking range in the target paragraph")
            if kind in (16, 17):
                state = int.from_bytes(records[tc - 1][22:26], "little")
                if state not in (0, 1) or right == units:
                    raise ValueError("Unsupported hidden control or paragraph-end edit")
                if state:
                    hidden[left:right] = b"\1" * (right - left)
                if tc == target:
                    if any(selected[left:right]):
                        raise ValueError("Overlapping ranges in target revision")
                    selected[left:right] = b"\1" * (right - left)
        styles = character_style_units(source)
        visible_styles, view_styles, body_styles = [], [], []
        projected = bytearray()
        edited_view, edited_body = bytearray(), bytearray()
        mapping = [0]
        for i in range(units):
            unit = raw[i * 2:i * 2 + 2]
            if not (selected[i] and drop_text):
                edited_view.extend(unit)
                view_styles.append(styles[i])
            if not hidden[i]:
                projected.extend(unit)
                visible_styles.append(styles[i])
            if (selected[i] and not drop_text) or (not selected[i] and not hidden[i]):
                edited_body.extend(unit)
                body_styles.append(styles[i])
            mapping.append(len(edited_view) // 2)
        # Rejecting a whole-paragraph insertion while its paired deletion is still
        # hidden leaves the final paragraph empty. Its terminator and character
        # style remain explicit in the independent native BodyText stream.
        if projected != final[67][1] or visible_styles != character_style_units(final) or not edited_body.endswith(b"\r\0"):
            raise ValueError("The independently stored final cell does not verify the source text")
        edited_view.decode("utf-16-le")
        edited_body.decode("utf-16-le")
        ranges = bytearray()
        for left, right, key in paragraph["ranges"]:
            if key & 0xffffff == target:
                continue
            if mapping[left] == mapping[right]:
                raise ValueError("Resolving this change would erase a separate tracked range")
            ranges.extend(struct.pack("<III", mapping[left], mapping[right], key - int((key & 0xffffff) > target)))
        view_edits[source[70][0]] = ranges or None
        set_text_and_styles(view_edits,vp,view_edits[vp],source,edited_view,view_styles)
        set_text_and_styles(body_edits,bp,body[bp][2],final,edited_body,body_styles)
    return body_edits


def binary_decision(data, flags, source_stream, decode, frames, raw_records, section_count, tc, decision, body_anchors):
    if section_count != 1 or flags & ~(1 | 0x4000):
        raise ValueError("Only a single unrestricted binary section supports this decision")
    if len(raw_records) < 2:
        raise ValueError("Resolving the last remaining HWP5 change requires final-mode conversion")
    count = len(raw_records)
    target = raw_records[tc - 1]
    kind = int.from_bytes(target[:4], "little")
    formatting = kind in (18, 19)
    if formatting:
        if decision != "accept" or len(target) != 30 or target[18:22] != struct.pack("<I", 4) or target[26:] != bytes(4):
            raise ValueError("This HWP5 formatting record cannot be resolved with the requested decision")
    elif len(target) != 26 or (kind, int.from_bytes(target[22:], "little")) not in ((16, 0), (17, 1)):
        raise ValueError("This decision requires a visible insertion or a hidden deletion")
    before = {n: source_stream(n) for n in ("DocInfo", "ViewText/Section0", "BodyText/Section0")}

    docs = frames(decode(before["DocInfo"]))
    if formatting:
        style_tag = 21 if kind == 18 else 25
        if int.from_bytes(target[22:26], "little") >= sum(tag == style_tag for tag, *_ in docs):
            raise ValueError("The tracked HWP5 formatting record names an unknown prior style")
    indexes = [i for i, (tag, *_rest) in enumerate(docs) if tag == 96]
    maps = [i for i, (tag, *_rest) in enumerate(docs) if tag == 17]
    if len(maps) != 1 or len(indexes) != count:
        raise ValueError("Inconsistent HWP5 tracking metadata")
    table = docs[maps[0]][2]
    if len(table) != 72 or struct.unpack_from("<I", table, 64)[0] != count:
        raise ValueError("Missing authoritative tracking count in HWP5 ID_MAPPINGS")
    doc_info = assemble(docs, {indexes[tc - 1]: None, maps[0]: table[:64] + struct.pack("<I", count - 1) + table[68:]})
    # BodyText is already the final projection in this Hancom layout. A second
    # editable source of tracked ranges would require matching both coordinate axes.
    body = frames(decode(before["BodyText/Section0"]))
    if not body or body[0][0] != 66:
        raise ValueError("Missing final-mode HWP5 BodyText")
    for tag, _, payload, _ in body:
        if tag == 70 and (len(payload) % 12 or any(k >> 24 in (16, 17, 18, 19) for _, _, k in struct.iter_unpack("<III", payload))):
            raise ValueError("BodyText carries additional HWP5 tracking ranges")

    view = frames(decode(before["ViewText/Section0"]))
    if not view or view[0][0] != 66:
        raise ValueError("Missing raw HWP5 ViewText")
    paragraphs = {}
    parents = {}
    replacements = {}
    total = 0
    for i, (tag, level, raw, _) in enumerate(view):
        # Closest live paragraph at the direct parent level.
        for old_level in list(parents):
            if old_level >= level:
                del parents[old_level]
        if tag == 66:
            parents[level] = i
            paragraphs[i] = {"text": None, "ranges": [], "removed": 0}
        elif tag in (67, 70):
            if level - 1 not in parents:
                raise ValueError("HWP5 range or text lacks its paragraph header")
            p = paragraphs[parents[level - 1]]
            if tag == 67:
                if p["text"] is not None:
                    raise ValueError("Unsupported split HWP5 paragraph text")
                p["text"] = raw
                continue
            if len(raw) % 12 or len(p["ranges"]) + len(raw) // 12 > 1024:
                raise ValueError("Unsupported HWP5 paragraph range structure")
            keep = bytearray()
            for left, right, key in struct.iter_unpack("<III", raw):
                p["ranges"].append((left, right, key))
                if key >> 24 in (16, 17, 18, 19) and key & 0xffffff == tc:
                    text = p["text"] or b""
                    units = len(text) // 2
                    # Empty HWP5 paragraphs may omit PARA_TEXT while the
                    # header still counts their single paragraph terminator.
                    if kind == 19 and p["text"] is None:
                        header = view[parents[level - 1]][2]
                        if len(header) >= 4 and int.from_bytes(header[:4], "little") & 0x7fffffff == 1:
                            units = 1
                    if key >> 24 != kind or not 0 <= left < right <= units:
                        raise ValueError("Target HWP5 change has a mismatched kind or invalid range")
                    if not formatting:
                        if any(unit[0] < 32 for unit in struct.iter_unpack("<H", text[left * 2:right * 2])):
                            raise ValueError("Target HWP5 text includes a control or paragraph break")
                        text[left * 2:right * 2].decode("utf-16-le")
                        offset = 0
                        while offset < right:
                            unit, = struct.unpack_from("<H", text, offset * 2)
                            width = 8 if 1 <= unit <= 9 or 11 <= unit <= 12 or 14 <= unit <= 23 else 1
                            if offset < right and left < offset + width and unit < 32:
                                raise ValueError("Target HWP5 range intersects an inline control")
                            offset += width
                    p["removed"] += 1
                    total += 1
                else:
                    other_kind, previous = key >> 24, key & 0xffffff
                    if tc < count and other_kind in (16, 17, 18, 19):
                        if not 1 <= previous <= count or int.from_bytes(raw_records[previous - 1][:4], "little") != other_kind:
                            raise ValueError("HWP5 range refers to a missing or mismatched tracking record")
                        if previous > tc:
                            key -= 1
                    keep.extend(struct.pack("<III", left, right, key))
            if keep != raw:
                replacements[i] = bytes(keep) if keep else None
    if not total:
        raise ValueError("The HWP5 change has no text ranges")
    for i, p in paragraphs.items():
        if p["removed"]:
            spans = [(a, b) for a, b, key in p["ranges"] if key == (tc | kind << 24)]
            if not formatting and any(a < y and b > x for a, b in spans for x, y, key in p["ranges"]
                   if key & 0xffffff != tc and key >> 24 in (16, 17)):
                raise ValueError("Target HWP5 text overlaps an independent insertion or deletion")
            raw = view[i][2]
            if len(raw) < 18 or struct.unpack_from("<H", raw, 14)[0] != len(p["ranges"]):
                raise ValueError("Inconsistent HWP5 paragraph range count")
            replacements[i] = raw[:14] + struct.pack("<H", len(p["ranges"]) - p["removed"]) + raw[16:]
    new = {"DocInfo": doc_info}
    if decision == "reject" or kind == 17:
        body_edits = resolve_plain_text(view, body, paragraphs, replacements, raw_records, tc, decision, body_anchors)
        projected = assemble(body, body_edits)
        if projected != decode(before["BodyText/Section0"]):
            new["BodyText/Section0"] = projected
    new["ViewText/Section0"] = assemble(view, replacements)
    return encode_binary_changes(data, flags, before, new)


def editable_binary_body(view, body, anchors, paragraph, expected_runs=1):
    body_paragraphs = [i for i, (tag, level, *_) in enumerate(body) if (tag, level) == (66, 0)]
    if paragraph >= len(body_paragraphs):
        raise ValueError("Missing HWP5 body paragraph")
    bp = body_paragraphs[paragraph]
    vp = next((v for v, b in anchors.items() if b == bp), None)
    if vp is None:
        raise ValueError("No unique tracked source matches the selected paragraph and its neighbors")
    return editable_binary_pair(view, body, vp, bp, 0, expected_runs)


def editable_binary_cell(view, body, paragraph, cell):
    if (not isinstance(cell, dict) or set(cell) != {"table", "row", "column", "paragraph"}
            or any(type(v) is not int or v < 0 for v in cell.values()) or cell["paragraph"] != 0):
        raise ValueError("A HWP5 proposal needs a directly addressed single-paragraph cell")
    owners = [i for i, frame in enumerate(body) if frame[:2] == (66, 0)]
    if paragraph >= len(owners):
        raise ValueError("Missing HWP5 table owner")
    current_table = -1
    inside = False
    matches = []
    for i in range(owners[paragraph]+1, owners[paragraph+1] if paragraph+1<len(owners) else len(body)):
        tag, depth, raw, _ = body[i]
        if depth <= 1:
            inside = (tag,depth) == (71,1) and raw[:4] == b" lbt"
            if inside:
                current_table += 1
        if (inside and current_table == cell["table"] and (tag,depth) == (72,2) and len(raw) >= 34
                and struct.unpack_from("<HH",raw,8) == (cell["column"],cell["row"])):
            matches.append((raw,i+1))
    if len(matches) != 1:
        raise ValueError("No unique cell at the requested HWP5 table position")
    header, bp = matches[0]
    if int.from_bytes(header[6:8],"little") & 2:
        raise ValueError("Cannot edit a protected HWP5 table cell")
    vp = cell_headers(view).get(header)
    if vp is None or cell_headers(body).get(header) != bp:
        raise ValueError("No unique matching single-paragraph cell in both HWP5 streams")
    return editable_binary_pair(view,body,vp,bp,2,None)


def editable_binary_pair(view, body, vp, bp, level, expected_runs):
    src, final = text_records(view, vp, level, expected_runs), text_records(body, bp, level, expected_runs)
    if (70 in src or 70 in final or view[vp][2][14:16] != bytes(2) or body[bp][2][14:16] != bytes(2)
            or src[67][1] != final[67][1] or src[68][1] != final[68][1] or view[vp][2][8:12] != body[bp][2][8:12]):
        raise ValueError("The target needs identical untracked source and final text and styles")
    return vp, bp, src, final


def preserve_binary_text(data,flags,section_count,stream,decode,frames,records,changes):
    if not records or section_count != 1 or flags & ~(1 | 0x4000):
        raise ValueError("Ordinary edits need a single-section binary revision document")
    names = ("ViewText/Section0","BodyText/Section0")
    before = {name:stream(name) for name in names}
    view, body = [frames(decode(before[name])) for name in names]
    anchors = body_review_anchors(view,body,records)
    view_edits, body_edits = {}, {}
    for section,paragraph,old,new,runs,cell in changes:
        if section != 0 or not old or len(new.encode("utf-16-le"))>128*1024 or any(ord(c)<32 for c in new):
            raise ValueError("The binary editing target needs plain body text")
        if cell:
            address=dict(zip(("table","row","column","paragraph"),cell))
            vp,bp,src,final=editable_binary_cell(view,body,paragraph,address)
            if len(src[68][1]) != len(runs) * 8:
                raise ValueError("Projected cell run count differs from native styles")
        else:
            vp,bp,src,final = editable_binary_body(view,body,anchors,paragraph,len(runs))
        if src[67][1] != (old+"\r").encode("utf-16-le"):
            raise ValueError("The original binary paragraph does not match the editor projection")
        shapes = None
        if len(runs) > 1:
            original_shapes, updated_shapes = bytearray(), bytearray()
            old_offset = new_offset = 0
            for index,(style,previous,updated) in enumerate(runs):
                trailing_style = index == len(runs)-1 and previous == updated == ""
                if (not style or not re.fullmatch(r'[0-9]{1,6}',style)
                        or ((not previous or not updated) and not trailing_style)):
                    raise ValueError("The formatted HWP5 run cannot be matched")
                original_shapes.extend(struct.pack("<II",old_offset,int(style)))
                updated_shapes.extend(struct.pack("<II",new_offset,int(style)))
                old_offset += len(previous.encode("utf-16-le"))//2
                new_offset += len(updated.encode("utf-16-le"))//2
            if original_shapes != src[68][1]:
                raise ValueError("Native character styles or their positions differ from the editor")
            if original_shapes != updated_shapes:
                shapes = bytes(updated_shapes)
        replacement = (new+"\r").encode("utf-16-le")
        for original,target,fields,edits in ((view,vp,src,view_edits),(body,bp,final,body_edits)):
            # Text edits invalidate stored line positions in both views.
            # The empty paragraph still counts its terminator in the header,
            # but Hancom rejects a PARA_TEXT that contains only that terminator.
            header = resize(original[target][2],len(replacement)//2)
            edits[target] = header[:16] + b"\0\0" + header[18:]
            if 69 in fields:
                edits[fields[69][0]] = None
            edits[fields[67][0]] = replacement if new else None
            if shapes is not None:
                edits[fields[68][0]] = shapes
    target = {names[0]:assemble(view,view_edits), names[1]:assemble(body,body_edits)}
    return encode_binary_changes(data,flags,before,target)


def propose_binary(data, flags, section_count, stream, decode, frames, records, authors, args):
    if not records or len(records) > 65533 or section_count != 1 or flags & ~(1 | 0x4000):
        raise ValueError("This HWP5 proposal needs an existing single-section revision document")
    section, paragraph = args["section"], args["paragraph"]
    if type(section) is not int or section != 0 or type(paragraph) is not int or paragraph < 0:
        raise ValueError("This HWP5 proposal requires a top-level body paragraph")
    original, replacement, author = args["original"], args["replacement"], args["author"]
    if (not original or original == replacement or not author.strip() or len(author) > 100
            or any(ord(ch) < 32 for ch in original + replacement + author)):
        raise ValueError("Provide two distinct single-line strings and a reviewer")
    before = {n: stream(n) for n in ("DocInfo", "ViewText/Section0", "BodyText/Section0")}
    docs, view, body = (frames(decode(before[n])) for n in before)
    cell = args.get("cell")
    if cell is None:
        vp,bp,src,final = editable_binary_body(view,body,body_review_anchors(view,body,records),paragraph,None)
    else:
        vp,bp,src,final = editable_binary_cell(view,body,paragraph,cell)
    text = src[67][1].decode("utf-16-le")
    match = text.find(original)
    if match < 0 or text.find(original, match + 1) >= 0:
        raise ValueError("Original text must match a unique substring of the selected HWP5 paragraph")
    prefix, suffix = change_window(original, replacement)
    removed = original[prefix:len(original) - suffix].encode("utf-16-le")
    added = replacement[prefix:len(replacement) - suffix].encode("utf-16-le")
    left = len(text[:match + prefix].encode("utf-16-le"))
    right = left + len(removed)
    raw = src[67][1]
    new_view, new_body = raw[:right] + added + raw[right:], raw[:left] + added + raw[right:]
    original_styles = character_style_units(src)
    start_unit, end_unit = left//2, right//2
    style = original_styles[start_unit]
    if not added:
        added_styles = []
    elif not removed and start_unit and original_styles[start_unit-1] != style:
        raise ValueError("A new HWP5 insertion is ambiguous at this character-style boundary")
    elif all(other == style for other in original_styles[start_unit:end_unit]):
        added_styles = [style]*(len(added)//2)
    else:
        old_chars, new_chars = removed.decode("utf-16-le"), added.decode("utf-16-le")
        if len(old_chars) != len(new_chars):
            raise ValueError("A cross-style HWP5 replacement needs one replacement character per original")
        added_styles = []
        offset = start_unit
        for previous,current in zip(old_chars,new_chars):
            added_styles.extend([original_styles[offset]]*(len(current.encode("utf-16-le"))//2))
            offset += len(previous.encode("utf-16-le"))//2
    view_styles = original_styles[:end_unit]+added_styles+original_styles[end_unit:]
    body_styles = original_styles[:start_unit]+added_styles+original_styles[end_unit:]
    maps = [i for i, (tag, *_) in enumerate(docs) if tag == 17]
    changes = [i for i, (tag, *_) in enumerate(docs) if tag == 96]
    names = [i for i, (tag, *_) in enumerate(docs) if tag == 97]
    if len(maps) != 1 or not names:
        raise ValueError("Missing HWP5 reviewer metadata or ID mappings")
    table = docs[maps[0]][2]
    if len(table) != 72 or struct.unpack_from("<II", table, 64) != (len(changes), len(names)):
        raise ValueError("Inconsistent HWP5 change or author count")
    additions = {}
    if author in authors:
        author_id = authors.index(author)
    else:
        author_id = len(authors)
        if author_id > 65535 or len(names) + 1 != author_id:
            raise ValueError("Invalid HWP5 author table")
        name = author.encode("utf-16-le")
        # Name length in UTF-16 units, visible mark, automatic color.
        additions[names[-1]] = [(97, docs[names[-1]][1], struct.pack("<I", len(name) // 2) + name + struct.pack("<II", 1, 0))]
    now = datetime.now(timezone.utc)
    added_records = []
    tags = bytearray()
    ids = {}
    for kind, label, start, end in ((17, "deleteId", left, right), (16, "insertId", right, right + len(added))):
        if start == end:
            ids[label] = None
            continue
        ident = len(changes) + 1 + len(added_records)
        ids[label] = str(ident)
        payload = struct.pack("<I6HHII", kind, now.year, now.month, now.day, now.hour, now.minute, author_id, 0, 0, int(kind == 17))
        added_records.append((96, docs[changes[-1]][1], payload))
        tags.extend(struct.pack("<III", start // 2, end // 2, kind << 24 | ident))
    additions[changes[-1]] = added_records
    count = len(changes) + len(added_records)
    doc_changes = {maps[0]: table[:64] + struct.pack("<II", count, max(len(names), author_id))}
    header = view[vp][2]
    header = header[:14]+struct.pack("<H",len(added_records))+header[16:]
    view_edits, body_edits = {}, {}
    set_text_and_styles(view_edits,vp,header,src,new_view,view_styles)
    set_text_and_styles(body_edits,bp,body[bp][2],final,new_body,body_styles)
    end_child = max(i for i, _ in src.values())
    new = {"DocInfo": assemble(docs, doc_changes, additions),
           "ViewText/Section0": assemble(view, view_edits, {end_child: [(70, view[vp][1]+1, tags)]}),
           "BodyText/Section0": assemble(body, body_edits)}
    edited = encode_binary_changes(data, flags, before, new)
    inventory = binary_inventory(edited, len(changes))
    if (inventory["total"] != count or len(inventory["revisions"]) != len(added_records) or
            not all(r["author"] == author and r["canAccept"] and r["canReject"] for r in inventory["revisions"])):
        raise ValueError("The HWP5 proposal did not reopen with independently resolvable changes")
    publish(edited, args["output"], ".hwp")
    return {"written": True, "sha256": inventory["sha256"], "sourceSha256": hashlib.sha256(data).hexdigest(),
            "section": section, "paragraph": paragraph, **({"cell":cell} if cell is not None else {}), "remaining": count, **ids}


def binary_inventory(data, offset, decision_output=None, decision=None, include_capabilities=True, proposal=None, ordinary=None):
    # 7-Zip supplies the CFB envelope only. The record axes and stored ranges
    # follow src/parser/tracked_viewtext.rs, before its visibility projection.
    executable = shutil.which("7zz") or shutil.which("7z")
    if not executable:
        raise ValueError("Reading binary HWP5 tracked changes requires 7z or 7zz")
    sha = hashlib.sha256(data).hexdigest()
    with tempfile.TemporaryDirectory() as directory:
        source = Path(directory) / "source.hwp"
        source.write_bytes(data)

        @lru_cache(maxsize=4)
        def stream(name):
            with tempfile.TemporaryFile() as output:
                code = subprocess.run([executable, "x", "-so", "-tCompound", "--", str(source), name],
                                      stdout=output, stderr=subprocess.DEVNULL, timeout=15).returncode
                if code != 0 or output.tell() > MAX_FILE:
                    raise ValueError("Could not read HWP5 compound stream " + name)
                output.seek(0)
                return output.read()

        header = stream("FileHeader")
        if len(header) < 40 or not header.startswith(b"HWP Document File") or header[35] != 5:
            raise ValueError("Expected HWP5 FileHeader")
        flags, = struct.unpack_from("<I", header, 36)
        if flags & 6:
            raise ValueError("Protected HWP5 review streams require an authorized decoded document")
        budget = MAX_EXPANDED

        @lru_cache(maxsize=4)
        def decode(raw):
            nonlocal budget
            if not raw:
                return b""
            if flags & 1:
                decoder = zlib.decompressobj(-15)
                raw = decoder.decompress(raw, min(budget, 40 * 1024 * 1024) + 1)
                if not decoder.eof or decoder.unconsumed_tail:
                    raise ValueError("HWP5 record stream is incomplete or too large")
            budget -= len(raw)
            if budget < 0:
                raise ValueError("HWP5 decoded document exceeds size limit")
            return raw

        @lru_cache(maxsize=3)
        def frames(raw):
            result = []
            start = 0
            for tag, level, content in hwp_records(raw):
                if len(result) >= 250_000:
                    raise ValueError("Too many HWP5 records for a binary decision")
                size = 8 if int.from_bytes(raw[start:start + 4], "little") >> 20 == 4095 else 4
                result.append((tag, level, content, raw[start:start + size]))
                start += size + len(content)
            return result

        records = []
        authors = [""]
        section_count = 0
        for tag, _, raw in hwp_records(decode(stream("DocInfo"))):
            if tag == 16 and len(raw) >= 2:
                section_count, = struct.unpack_from("<H", raw)
            if tag == 97 and len(raw) >= 4:
                length, = struct.unpack_from("<I", raw)
                if length * 2 > len(raw) - 4:
                    raise ValueError("Invalid HWP5 reviewer name")
                authors.append(raw[4:4 + length * 2].decode("utf-16-le")[:240])
            if tag == 96:
                if len(raw) < 26 or len(records) >= 65536:
                    raise ValueError("Invalid HWP5 tracked change record")
                records.append(raw)
        if ordinary is not None:
            return preserve_binary_text(data,flags,section_count,stream,decode,frames,records,ordinary)
        if proposal is not None:
            return propose_binary(data, flags, section_count, stream, decode, frames, records, authors, proposal)
        if type(offset) is not int or not 0 <= offset <= len(records):
            raise ValueError("Invalid revision offset")
        result = {"sha256": sha, "total": len(records), "revisions": []}
        if not records:
            return result
        if not 1 <= section_count <= 256:
            raise ValueError("Invalid HWP5 section count")
        items = {}
        kinds = {16: "Insert", 17: "Delete", 18: "CharShape", 19: "ParaShape"}
        for index, raw in enumerate(records[offset:offset + 20], start=offset + 1):
            kind, year, month, day, hour, minute, author = struct.unpack_from("<I6H", raw)
            items[index] = {"id": str(index), "kind": kinds.get(kind, "Unknown"), "author": authors[author] if author < len(authors) else "",
                            "date": f"{year:04}-{month:02}-{day:02}T{hour:02}:{minute:02}", "hidden": int.from_bytes(raw[-4:], "little") == 1,
                            "spanCount": 0, "locations": [], "preview": "", "canAccept": False, "canReject": False,
                            "acceptReason": "This text change needs verifiable HWP5 source and final projections", "rejectReason": "This decision needs matching plain body paragraphs or table cells"}
        for section in range(section_count):
            part = f"ViewText/Section{section}"
            try:
                decoded = decode(stream(part))
            except zlib.error:
                decoded = b""
            if len(decoded) < 4 or int.from_bytes(decoded[:4], "little") & 1023 != 66:
                part = f"BodyText/Section{section}"
                decoded = decode(stream(part))
            paragraphs = {}
            ordinal = -1
            for tag, level, raw in hwp_records(decoded):
                if tag == 66:
                    ordinal += 1
                    paragraphs[level] = [ordinal, b""]
                elif level - 1 in paragraphs:
                    paragraph = paragraphs[level - 1]
                    if tag == 67:
                        paragraph[1] = raw
                    elif tag == 70:
                        if len(raw) % 12:
                            raise ValueError("Invalid HWP5 range tag record")
                        for left, right, key in struct.iter_unpack("<III", raw):
                            tc = key & 0xffffff
                            item = items.get(tc)
                            if not item or kinds.get(key >> 24) != item["kind"]:
                                continue
                            item["spanCount"] += 1
                            if len(item["locations"]) < 8:
                                item["locations"].append({"part": part, "paragraph": paragraph[0], "startUtf16": left, "endUtf16": right})
                            if not item["preview"] and right >= left and right * 2 <= len(paragraph[1]):
                                units = [v[0] for v in struct.iter_unpack("<H", paragraph[1][left * 2:min(right, left + 150) * 2])]
                                chars = bytearray()
                                i = 0
                                while i < len(units):
                                    unit = units[i]
                                    if unit >= 32:
                                        chars.extend(struct.pack("<H", unit))
                                    elif unit in (9, 10, 13):
                                        chars.extend(b" \0")
                                    i += 8 if (1 <= unit <= 9 or 11 <= unit <= 12 or 14 <= unit <= 23) else 1
                                item["preview"] = chars.decode("utf-16-le", "replace")[:150]
        @lru_cache(maxsize=1)
        def body_anchors():
            return body_review_anchors(frames(decode(stream("ViewText/Section0"))),
                                       frames(decode(stream("BodyText/Section0"))), records)

        for tc, item in items.items():
            if (not include_capabilities or (item["kind"], item["hidden"]) not in (("Insert", False), ("Delete", True), ("CharShape", False), ("ParaShape", False))
                    or (decision and tc != offset + 1)):
                continue
            for which, capability, reason in [("accept", "canAccept", "acceptReason"), ("reject", "canReject", "rejectReason")]:
                if decision is not None and which != decision:
                    continue
                if which == "reject" and item["kind"] in ("CharShape", "ParaShape"):
                    item[reason] = "Restoring the prior HWP5 character or paragraph style is unsupported"
                    continue
                try:
                    candidate = binary_decision(data, flags, stream, decode, frames, records, section_count, tc, which, body_anchors)
                    item[capability] = True
                    del item[reason]
                    if decision_output is not None:
                        decision_output.append(candidate)
                except (ValueError, zlib.error) as exc:
                    item[reason] = str(exc)
        result["revisions"] = list(items.values())
        if offset + len(items) < len(records):
            result["nextOffset"] = offset + len(items)
        return result


def schema(name, description, props, required):
    return {"name": name, "description": description, "inputSchema": {
        "type": "object", "properties": props, "required": required, "additionalProperties": False}}


TEXT = {"type": "string", "minLength": 1}
TOOLS = [
    schema("hwp_preserve_revision_text_edits", "Apply ordinary text edits to untracked body or table cell paragraphs while preserving HWPX or eligible HWP5 revisions and character styles. Binary edits verify both BodyText and ViewText using neighboring body paragraphs or a unique matching single-paragraph cell. Supply the same editor's complete before and after HWPX projections.",
           {"path":TEXT,"before":TEXT,"after":TEXT,"expectedSha256":TEXT,"output":TEXT},
           ["path","before","after","expectedSha256","output"]),
    schema("hwp_list_revisions", "List original HWPX or HWP5 tracked changes, authors, source locations, previews and supported decisions.",
           {"path": TEXT, "offset": {"type": "integer", "minimum": 0}}, ["path"]),
    schema("hwp_track_text_replacement", "Record tracked text in an HWPX paragraph or cell, or an untracked single-line body paragraph or uniquely matching single-paragraph table cell in an existing HWP5 revision document. Cell table ordinal, anchor row, anchor column and inner paragraph are zero-based. Original must be unique in contiguous untracked text, including adjacent formatting runs. An empty replacement deletes the text. To split or join paragraphs, add or remove one newline between matching adjacent text anchors.",
           {"path": TEXT, "section": {"type": "integer", "minimum": 0}, "paragraph": {"type": "integer", "minimum": 0},
            "cell": {"type": "object", "properties": {k: {"type": "integer", "minimum": 0}
                     for k in ("table", "row", "column", "paragraph")}, "additionalProperties": False,
                     "required": ["table", "row", "column", "paragraph"]},
            "original": TEXT, "replacement": {"type": "string"}, "author": TEXT, "expectedSha256": TEXT, "output": TEXT},
           ["path", "section", "paragraph", "original", "replacement", "author", "expectedSha256", "output"]),
    schema("hwp_decide_revision", "Resolve one supported HWPX or HWP5 revision in a new file of the same format. Supply the exact source digest from the list.",
           {"path": TEXT, "id": TEXT, "expectedSha256": TEXT, "decision": {"enum": ["accept", "reject"], "type": "string"}, "output": TEXT},
           ["path", "id", "expectedSha256", "decision", "output"]),
]


def reply(request):
    method = request.get("method")
    params = request.get("params", {})
    if method == "initialize":
        supported = {"2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25"}
        version = params.get("protocolVersion")
        return {"protocolVersion": version if version in supported else "2025-06-18",
                "capabilities": {"tools": {}}, "serverInfo": {"name": "rhwp-revision-review", "version": "1.1.0"}}
    if method == "tools/list":
        return {"tools": TOOLS}
    if method == "ping":
        return {}
    if method != "tools/call":
        raise LookupError("Unknown MCP method")
    try:
        name = params.get("name")
        args = params.get("arguments", {})
        definition = next((t["inputSchema"] for t in TOOLS if t["name"] == name), None)
        if not definition or not isinstance(args, dict) or not set(definition["required"]) <= args.keys() <= definition["properties"].keys():
            raise ValueError("Unknown revision tool or invalid arguments")
        if any(not isinstance(v, str) or (not v and k != "replacement") or len(v) > 4096 for k, v in args.items() if k not in ("offset", "section", "paragraph", "cell")):
            raise ValueError("Invalid revision tool argument")
        data = load_file(args["path"])
        if data.startswith(bytes.fromhex("d0cf11e0a1b11ae1")):
            if name == "hwp_preserve_revision_text_edits":
                if hashlib.sha256(data).hexdigest() != args["expectedSha256"]:
                    raise ValueError("The original revision-bearing HWP5 source changed")
                before = load_file(args["before"])
                _, changes = Review(before).projected_text_changes(before,load_file(args["after"]))
                edited = binary_inventory(data,0,ordinary=changes) if changes else data
                remaining = binary_inventory(edited,0,include_capabilities=False)["total"]
                if not remaining:
                    raise ValueError("Expected the original pending revision source")
                publish(edited,args["output"],".hwp")
                result = {"written":True,"sourceSha256":args["expectedSha256"],"sha256":hashlib.sha256(edited).hexdigest(),
                          "remaining":remaining,"count":len(changes)}
            elif name == "hwp_list_revisions":
                result = binary_inventory(data, args.get("offset", 0))
            elif name == "hwp_decide_revision":
                if hashlib.sha256(data).hexdigest() != args["expectedSha256"]:
                    raise ValueError("Source changed; list revisions again")
                if args["decision"] not in ("accept", "reject") or not re.fullmatch(r"[1-9][0-9]{0,5}", args["id"]):
                    raise ValueError("Unsupported HWP5 revision or decision")
                tc = int(args["id"])
                proposed = []
                listed = binary_inventory(data, tc - 1, proposed, args["decision"])
                if not proposed:
                    raise ValueError(listed["revisions"][0].get(args["decision"] + "Reason") if listed["revisions"] else "Unsupported HWP5 revision")
                remaining = binary_inventory(proposed[0], 0, include_capabilities=False)["total"]
                if remaining != listed["total"] - 1:
                    raise ValueError("Reopened HWP5 tracking count failed verification")
                publish(proposed[0], args["output"], ".hwp")
                result = {"sha256": hashlib.sha256(proposed[0]).hexdigest(), "sourceSha256": listed["sha256"], "id": args["id"],
                          "decision": args["decision"], "remaining": remaining, "written": True}
            else:
                if args["expectedSha256"] != hashlib.sha256(data).hexdigest():
                    raise ValueError("Source changed; read the current revision inventory")
                result = binary_inventory(data, 0, proposal=args)
        else:
            review = Review(data)
            if name == "hwp_preserve_revision_text_edits":
                result = review.preserve_edits(load_file(args["before"]),load_file(args["after"]),args["expectedSha256"],args["output"])
            elif name == "hwp_list_revisions":
                result = review.list(args.get("offset", 0))
            elif name == "hwp_track_text_replacement":
                result = review.track_replacement(args["section"], args["paragraph"], args["original"], args["replacement"],
                                                  args["author"], args["expectedSha256"], args["output"], args.get("cell"))
            else:
                result = review.decide(args["id"], args["decision"], args["expectedSha256"], args["output"])
        return {"content": [{"type": "text", "text": json.dumps(result, ensure_ascii=False)}]}
    except (ValueError, OSError, KeyError, expat.ExpatError, zipfile.BadZipFile, RuntimeError, subprocess.TimeoutExpired, zlib.error) as e:
        return {"isError": True, "content": [{"type": "text", "text": str(e)}]}


def serve(handler=reply):
    for line in sys.stdin:
        request = {}
        try:
            request = json.loads(line)
            if not isinstance(request, dict):
                raise ValueError("Expected JSON-RPC object")
            if "id" not in request:
                continue
            response = {"result": handler(request)}
        except (ValueError, LookupError, TypeError, AttributeError) as e:
            response = {"error": {"code": -32601 if isinstance(e, LookupError) else -32600, "message": str(e)}}
        identifier = request.get("id") if isinstance(request, dict) else None
        print(json.dumps({"jsonrpc": "2.0", "id": identifier, **response}, ensure_ascii=False), flush=True)


if __name__ == "__main__":
    serve()
