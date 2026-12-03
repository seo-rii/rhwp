#!/usr/bin/env python3
"""Native HWPX fields and explicitly refreshed, bookmark-backed named sequences."""
from collections import Counter
import datetime
import hashlib
from bisect import bisect_left
import html
import io
import json
import os
from pathlib import Path
import re
import secrets
import subprocess
import tempfile
import unicodedata
from xml.parsers import expat
import zipfile
import zlib

from hwpx_revision_mcp import MAX_EXPANDED, MAX_FILE, PARA, XmlPart, load_file, schema, serve
from hwpx_toc_mcp import text_content

HP = PARA[:-1]
FILE = {"type": "string", "minLength": 1}
INDEX = {"type": "integer", "minimum": 0}
SEQUENCE_PARAM = "rhwp.Sequence.v1"
BINARY_SEQUENCE = re.compile(r"RHWP_SEQ2_([0-9a-f]{64})_[0-9a-f]{24}")
SEQUENCE_BOOKMARK = re.compile(r"RHWP_SEQ_[0-9a-f]{24}")
TOOL = schema(
    "hwp_document_fields",
    "Insert or refresh HWPX or losslessly convertible HWP5 DATE, bookmark CROSSREF and named sequences. A sequence wraps an Arabic number in a regular block bookmark. Set kind=sequence and sequenceName when inserting. Refresh after reordering body paragraphs; each name counts independently in document order. For an index, insert kind=index with term and optional subterm on a body paragraph, then use action=generateIndex to append a printable alphabetical index of the marked terms. Dates use the Korean long date format. Bookmark text needs a block bookmark; page references also accept point bookmarks.",
    {
        "path": FILE,
        "output": FILE,
        "action": {"type": "string", "enum": ["insert", "refresh", "generateIndex"]},
        "kind": {"type": "string", "enum": ["date", "ref", "sequence", "index"]},
        "term": {"type": "string", "minLength": 1, "maxLength": 128},
        "subterm": {"type": "string", "minLength": 1, "maxLength": 128},
        "sequenceName": {"type": "string", "minLength": 1, "maxLength": 64,
                         "description": "Case-sensitive name. Required on sequence insertion; optionally select one series on sequence refresh."},
        "bookmark": {"type": "string", "minLength": 1, "maxLength": 128},
        "display": {"type": "string", "enum": ["text", "page"]},
        "asOf": {
            "type": "string",
            "pattern": "^[0-9]{4}-[0-9]{2}-[0-9]{2}$",
            "description": "Date for DATE fields. Omit to use the server's local date.",
        },
        "section": INDEX,
        "paragraph": INDEX,
        "offset": {
            **INDEX,
            "description": "Character offset in plain body text; omit to append to this paragraph.",
        },
    },
    ["path", "output", "action"],
)


def descendants(node):
    yield node
    for child in node.children:
        yield from descendants(child)


class Package:
    def __init__(self, data):
        self.data = data
        if not data.startswith(b"PK"):
            raise ValueError("Document fields currently require HWPX.")
        self.sections = []
        self.bookmarks = {}
        self.fields = []
        self.ids = set()
        self.bookmark_names = Counter()
        self.sequences = {}
        self.invalid_sequences = set()
        with zipfile.ZipFile(io.BytesIO(data)) as z:
            listing = z.infolist()
            if (
                len(listing) > 4096
                or len(z.namelist()) != len(set(z.namelist()))
                or sum(i.file_size for i in listing) > MAX_EXPANDED
                or any(i.flag_bits & 1 for i in listing)
            ):
                raise ValueError("Unsupported HWPX package size, encryption or duplicate path.")
            opf = "http://www.idpf.org/2007/opf/}"
            manifest = XmlPart(z.read("Contents/content.hpf"))
            paths = {n.attrs["id"]: n.attrs["href"] for n in manifest.elements if n.name == opf + "item"}
            sections = [
                paths.get(n.attrs.get("idref"), "")
                for n in manifest.elements
                if n.name == opf + "itemref"
            ]
            sections = [path for path in sections if re.fullmatch(r"Contents/section\d+\.xml", path)]
            available = {
                path for path in z.namelist() if re.fullmatch(r"Contents/section\d+\.xml", path)
            }
            if not sections or len(sections) != len(available) or set(sections) != available:
                raise ValueError("Unresolved section spine.")
            for s, path in enumerate(sections):
                xml = XmlPart(z.read(path))
                paragraphs = [p for p in xml.elements[0].children if p.name == PARA + "p"]
                self.sections.append((path, xml, paragraphs))
                end_ids = {}
                begins = []
                ids = Counter()
                body_begins = set()
                for n in xml.elements:
                    if n.name == PARA + "fieldBegin":
                        ids[n.attrs.get("id")] += 1
                        self.ids.add(n.attrs.get("id"))
                    if n.name == PARA + "bookmark" or (n.name == PARA + "fieldBegin" and n.attrs.get("type") == "BOOKMARK"):
                        self.bookmark_names[n.attrs.get("name")] += 1
                for p, paragraph in enumerate(paragraphs):
                    for run in paragraph.children:
                        if run.name != PARA + "run":
                            continue
                        for ctrl in run.children:
                            if ctrl.name != PARA + "ctrl":
                                continue
                            for n in ctrl.children:
                                if n.name == PARA + "fieldEnd":
                                    end_ids.setdefault(n.attrs.get("beginIDRef"), []).append((p, n))
                                elif n.name == PARA + "fieldBegin":
                                    begins.append((p, n))
                                    body_begins.add(n.start)
                                elif n.name == PARA + "bookmark":
                                    self.bookmarks.setdefault(n.attrs.get("name"), []).append(
                                        (s, p, n, None)
                                    )
                for p, begin in begins:
                    end = end_ids.get(begin.attrs.get("id"), [])
                    pair = end[0] if len(end) == 1 and end[0][1].start > begin.start else None
                    if begin.attrs.get("type") == "BOOKMARK":
                        self.bookmarks.setdefault(begin.attrs.get("name"), []).append(
                            (s, p, begin, pair)
                        )
                    self.fields.append((s, p, begin, pair))
                for n in xml.elements:
                    name = n.attrs.get("name", "")
                    binary_marker = BINARY_SEQUENCE.fullmatch(name)
                    if (n.name != PARA + "fieldBegin" or n.attrs.get("type") != "BOOKMARK"
                            or not (binary_marker or SEQUENCE_BOOKMARK.fullmatch(name))):
                        continue
                    values = [text_content(xml, v) for g in n.children if g.name == PARA + "parameters"
                              for v in g.children if v.name == PARA + "stringParam" and v.attrs.get("name") == SEQUENCE_PARAM]
                    series = [sequence_key(sequence_name(value)) for value in values]
                    if binary_marker:
                        key = binary_marker[1]
                        if series and series != [key]:
                            self.invalid_sequences.update([*series, key])
                        series = [key]
                    if not series:
                        continue
                    if len(series) != 1 or ids[n.attrs.get("id")] != 1 or n.start not in body_begins:
                        self.invalid_sequences.update(series)
                    self.sequences[(s, n.start)] = (n.attrs["name"], series[0])
        self.invalid_sequences.update(series for name, series in self.sequences.values()
                                      if self.bookmark_names[name] != 1)

    def write(self, patches):
        updates = {}
        for s, changes in patches.items():
            path, xml, _ = self.sections[s]
            result = xml.patch(changes)
            if result != xml.data:
                updates[path] = result
        if not updates:
            return self.data
        output = io.BytesIO()
        with zipfile.ZipFile(io.BytesIO(self.data)) as src, zipfile.ZipFile(output, "w") as dst:
            dst.comment = src.comment
            for info in src.infolist():
                dst.writestr(
                    info, updates[info.filename] if info.filename in updates else src.read(info)
                )
        if output.tell() > MAX_FILE:
            raise ValueError("The result exceeds 40 MiB.")
        return output.getvalue()

    def target(self, name, display):
        matches = self.bookmarks.get(name, [])
        if len(matches) != 1:
            raise ValueError("Bookmark is missing or ambiguous: " + str(name)[:128])
        s, p, begin, pair = matches[0]
        if display == "page":
            return (s, p)
        if not pair or pair[0] != p:
            raise ValueError("Text references need a single-paragraph block bookmark.")
        xml = self.sections[s][1]
        end = pair[1]
        nodes = [
            c
            for run in self.sections[s][2][p].children
            if run.name == PARA + "run"
            for c in run.children
            if c.start >= begin.parent.end and c.end <= end.parent.start
        ]
        if any(
            c.name != PARA + "t"
            or any(n.name not in (PARA + "tab", PARA + "nbSpace", PARA + "fwSpace") for n in c.children)
            for c in nodes
        ):
            raise ValueError("The target bookmark includes nested fields or objects.")
        return "".join(text_content(xml, n) for n in nodes)


def parameters(xml, begin):
    return {
        p.attrs.get("name"): text_content(xml, p)
        for group in begin.children
        if group.name == PARA + "parameters"
        for p in group.children
    }


def sequence_name(name):
    if (not isinstance(name, str) or not 1 <= len(name) <= 64 or name != name.strip()
            or any(unicodedata.category(c).startswith("C") for c in name)):
        raise ValueError("Choose a sequence name of 1–64 printable characters with no outer whitespace.")
    return unicodedata.normalize("NFC", name)


def sequence_key(series):
    return hashlib.sha256(series.encode("utf-8")).hexdigest()


def wrap_field(kind, identifier, bookmark, display, series=None):
    if kind == "sequence":
        return (
            f'<hp:ctrl xmlns:hp="{HP}"><hp:fieldBegin id="{identifier}" type="BOOKMARK" name="{bookmark}" editable="0" dirty="1">'
            f'<hp:parameters cnt="2" name=""><hp:integerParam name="Prop">2</hp:integerParam>'
            f'<hp:stringParam name="{SEQUENCE_PARAM}">{html.escape(series)}</hp:stringParam></hp:parameters></hp:fieldBegin></hp:ctrl>'
            f'<hp:t xmlns:hp="{HP}">0</hp:t><hp:ctrl xmlns:hp="{HP}"><hp:fieldEnd beginIDRef="{identifier}"/></hp:ctrl>'
        ).encode()
    if kind == "date":
        field_type, magic = "DATE", 627340389
        params = [
            ("integer", "Prop", "8"),
            ("string", "Command", r"\:1년 2월 3일;0;"),
            ("string", "DateNation", "KOR"),
            ("string", "DateFormat", "YYYY년 M월 D일"),
        ]
    else:
        field_type, magic = "CROSSREF", 628650598
        target = "?" + bookmark + ";"
        content = "OBJECT_TYPE_PAGE" if display == "page" else "OBJECT_TYPE_NUMBER"
        code = "0" if display == "page" else "1"
        params = [
            ("boolean", "Fiexde", "1"),
            ("integer", "Prop", "0"),
            ("string", "Command", target + "6;" + code + ";0;0;"),
            ("string", "RefPath", target),
            ("string", "RefType", "TARGET_BOOKMARK"),
            ("string", "RefContentType", content),
            ("boolean", "RefHyperLink", "false"),
            ("string", "RefOpenType", "HWPHYPERLINK_JUMP_CURRENTTAB"),
        ]
    props = "".join(
        f'<hp:{k}Param name="{key}">{html.escape(value)}</hp:{k}Param>' for k, key, value in params
    )
    return (
        f'<hp:ctrl xmlns:hp="{HP}"><hp:fieldBegin id="{identifier}" type="{field_type}" name="" editable="0" dirty="0" zorder="-1" fieldid="{magic}">'
        f'<hp:parameters cnt="{len(params)}" name="">{props}</hp:parameters></hp:fieldBegin></hp:ctrl>'
        f'<hp:t xmlns:hp="{HP}">0</hp:t><hp:ctrl xmlns:hp="{HP}"><hp:fieldEnd beginIDRef="{identifier}" fieldid="{magic}"/></hp:ctrl>'
    ).encode()


def insert(package, args, binary=False):
    s, p = args.get("section", 0), args.get("paragraph", 0)
    if (
        type(s) != int
        or type(p) != int
        or not 0 <= s < len(package.sections)
        or not 0 <= p < len(package.sections[s][2])
    ):
        raise ValueError("Invalid section or paragraph.")
    _, xml, paragraphs = package.sections[s]
    paragraph = paragraphs[p]
    if paragraph.empty:
        raise ValueError("The paragraph has no explicit contents.")
    kind = args.get("kind")
    bookmark = args.get("bookmark")
    display = args.get("display", "text")
    series = None
    if "sequenceName" in args and kind != "sequence":
        raise ValueError("Only a sequence takes sequenceName.")
    if kind == "ref":
        if (
            not isinstance(bookmark, str)
            or not 0 < len(bookmark) <= 128
            or re.search(r"[;\\\x00-\x1f]|^#", bookmark)
            or display not in ("text", "page")
        ):
            raise ValueError("Choose a named bookmark and text or page display.")
        package.target(bookmark, display)
    elif kind == "sequence" and not set(args) & {"bookmark", "display", "asOf"}:
        series = sequence_name(args.get("sequenceName"))
        prefix = "RHWP_SEQ2_" + sequence_key(series) + "_" if binary else "RHWP_SEQ_"
        bookmark = prefix + secrets.token_hex(12)
        while bookmark in package.bookmark_names:
            bookmark = prefix + secrets.token_hex(12)
    elif kind == "index":
        for key in ("term", "subterm"):
            if key == "subterm" and key not in args:
                continue
            value = args.get(key)
            if not isinstance(value, str) or not value.strip() or len(value) > 128 or not all(c.isprintable() for c in value):
                raise ValueError("Choose a printable index term of 1–128 characters.")
        if set(args) & {"bookmark", "display", "sequenceName", "asOf"}:
            raise ValueError("Index marks only take a term and optional subterm.")
    elif kind != "date" or "bookmark" in args or "display" in args:
        raise ValueError("Choose date, ref or sequence and its corresponding options.")
    identifier = secrets.randbelow(2**31 - 1) + 1
    while str(identifier) in package.ids:
        identifier = secrets.randbelow(2**31 - 1) + 1
    if kind == "index":
        primary = html.escape(args["term"].strip())
        secondary = html.escape(args.get("subterm", "").strip())
        sub = f"<hp:secondKey>{secondary}</hp:secondKey>" if secondary else ""
        field = (f'<hp:ctrl xmlns:hp="{HP}"><hp:indexmark><hp:firstKey>{primary}</hp:firstKey>'
                 f'{sub}</hp:indexmark></hp:ctrl>').encode()
    else:
        field = wrap_field(kind, identifier, bookmark, display, series)
    runs = [n for n in paragraph.children if n.name == PARA + "run"]
    offset = args.get("offset")
    if offset is None:
        at = runs[-1].end if runs else paragraph.body
        style = runs[-1].attrs.get("charPrIDRef", "0") if runs else "0"
        if not re.fullmatch(r"[0-9]+", style):
            raise ValueError("Invalid character style.")
        patch = (
            at,
            at,
            f'<hp:run xmlns:hp="{HP}" charPrIDRef="{style}">'.encode() + field + b"</hp:run>",
        )
    else:
        if type(offset) != int or offset < 0:
            raise ValueError("Invalid text offset.")
        # An offset is a Unicode scalar count in plain body runs. For paragraphs
        # with controls use append so control-marker offsets cannot be misread.
        if any(n.name != PARA + "t" or n.children or n.attrs for run in runs for n in run.children):
            raise ValueError("Offset insertion needs a plain text paragraph. Omit offset to append.")
        remaining = offset
        for node in (c for run in runs for c in run.children):
            value = text_content(xml, node)
            if remaining > len(value):
                remaining -= len(value)
                continue
            at = node.start

            def text_node(value):
                return f'<hp:t xmlns:hp="{HP}">{html.escape(value)}</hp:t>'.encode() if value else b""

            patch = (
                node.start,
                node.end,
                text_node(value[:remaining]) + field + text_node(value[remaining:]),
            )
            break
        else:
            raise ValueError("Offset outside the text.")
    if any(
        section == s and begin.start < at and (not end or at < end[1].end)
        for section, _, begin, end in package.fields
    ):
        raise ValueError("Insert the new field outside existing field ranges.")
    return package.write({s: [patch]}), identifier


def page_numbers(path, addresses, work):
    if not addresses:
        return {}
    filename = work / "pages.json"
    with filename.open("wb") as out:
        r = subprocess.run(
            [os.environ.get("RHWP_BIN", "rhwp"), "dump-pages", str(path), "--json"],
            stdout=out,
            stderr=subprocess.DEVNULL,
            timeout=40,
        )
    if r.returncode or filename.stat().st_size > 64 * 1024 * 1024:
        raise ValueError("Cannot paginate the field targets.")
    matches = {}
    for page in json.loads(filename.read_bytes())["pages"]:
        for col in page["columns"]:
            for item in col["items"]:
                key = (page["section"], item.get("paraIndex"))
                if key in addresses and not item.get("isEndnote"):
                    matches.setdefault(key, set()).add((page["pageIndex"], page["pageNumber"]))
    if any(len(matches.get(key, set())) != 1 for key in addresses):
        raise ValueError("A bookmark spans multiple pages or its printed page is unavailable.")
    return {key: str(next(iter(values))[1]) for key, values in matches.items()}


def refresh(package, args, path, work, identifier, day):
    targets = []
    positions = set()
    skipped = 0
    counters = Counter()
    selected = sequence_key(sequence_name(args["sequenceName"])) if "sequenceName" in args else None
    if args.get("kind", "sequence") == "sequence" and (
        selected in package.invalid_sequences or (selected is None and package.invalid_sequences)
    ):
        raise ValueError("A sequence has a duplicate bookmark name, ambiguous IDs, or an anchor outside the main body. Restore unique body bookmarks before updating.")
    for s, p, begin, pair in package.fields:
        marker = package.sequences.get((s, begin.start))
        kind = {"CROSSREF": "ref", "DATE": "date"}.get(begin.attrs.get("type"))
        if marker:
            kind = "sequence"
        if (
            not kind
            or (identifier is not None and not marker and begin.attrs.get("id") != str(identifier))
            or args.get("kind", kind) != kind
            or (marker and selected is not None and selected != marker[1])
        ):
            continue
        xml = package.sections[s][1]
        props = parameters(xml, begin)
        # HWP5 preserves the native command string. The projected HWPX may
        # omit the additional presentation parameters written by Hancom.
        command = props.get("Command", "")
        if kind == "date" and command == r"\:1년 2월 3일;0;":
            props.setdefault("DateFormat", "YYYY년 M월 D일")
        elif kind == "ref":
            native = re.fullmatch(r"(\?[^#;][^;]*;)6;([01]);0;0;", command)
            if native:
                props.setdefault("RefPath", native[1])
                props.setdefault("RefType", "TARGET_BOOKMARK")
                props.setdefault("RefContentType", "OBJECT_TYPE_PAGE" if native[2] == "0" else "OBJECT_TYPE_NUMBER")
        if marker:
            counters[marker[1]] += 1
            value = str(counters[marker[1]])
        elif kind == "date" and props.get("DateFormat") == "YYYY년 M월 D일":
            value = f"{day.year}년 {day.month}월 {day.day}일"
        elif (
            kind == "ref"
            and props.get("RefType") == "TARGET_BOOKMARK"
            and re.fullmatch(r"\?[^#;][^;]*;", props.get("RefPath", ""))
            and props.get("RefContentType") in ("OBJECT_TYPE_PAGE", "OBJECT_TYPE_NUMBER")
        ):
            name = props["RefPath"][1:-1]
            value = package.target(
                name, "page" if props["RefContentType"] == "OBJECT_TYPE_PAGE" else "text"
            )
            if isinstance(value, tuple):
                positions.add(value)
        else:
            skipped += 1
            continue
        if not pair or pair[0] != p:
            raise ValueError("A field cache is missing or spans paragraphs.")
        end = pair[1]
        nodes = [
            c
            for run in package.sections[s][2][p].children
            if run.name == PARA + "run"
            for c in run.children
            if c.start >= begin.parent.end and c.end <= end.parent.start
        ]
        if (
            len(begin.parent.children) != 1
            or len(end.parent.children) != 1
            or any(n.name != PARA + "t" or n.children for n in nodes)
        ):
            raise ValueError("A field cache contains nested content or controls.")
        if marker and not re.fullmatch(r"[0-9]+", "".join(text_content(xml, n) for n in nodes)):
            raise ValueError("A sequence bookmark contains edited text. Restore its numeric range before refreshing.")
        targets.append((s, begin, nodes, value, bool(marker)))
    pages = page_numbers(path, positions, work)
    patches = {}
    changed = set()
    for s, begin, nodes, value, sequence in targets:
        xml = package.sections[s][1]
        expected = pages[value] if isinstance(value, tuple) else value
        if "".join(text_content(xml, n) for n in nodes) == expected:
            continue
        value = html.escape(expected).encode()
        changes = patches.setdefault(s, [])
        if not nodes:
            # The normal writer can omit an empty cached text node.
            at = begin.parent.end
            changes.append((at, at, f'<hp:t xmlns:hp="{HP}">'.encode() + value + b"</hp:t>"))
        for i, node in enumerate(nodes):
            if sequence:
                # Retain the character formatting of each existing digit run.
                size = len(text_content(xml, node)) if i < len(nodes) - 1 else len(value)
                content, value = value[:size], value[size:]
            else:
                content = value if i == 0 else b""
            if node.empty:
                if content:
                    tag = xml.data[node.start + 1 : node.body - 2].split(maxsplit=1)[0]
                    changes.append((node.body - 2, node.body, b">" + content + b"</" + tag + b">"))
            else:
                # Keep the original text element, namespace prefix and attributes.
                changes.append((node.body, node.close, content))
        changed.add((s, begin.attrs.get("id")))
    return package.write(patches), changed, skipped, len(targets)


def index_marks(package):
    marks = []
    for section, (_, xml, paragraphs) in enumerate(package.sections):
        for paragraph, element in enumerate(paragraphs):
            for run in element.children:
                if run.name != PARA + "run":
                    continue
                for ctrl in run.children:
                    if ctrl.name != PARA + "ctrl":
                        continue
                    for mark in ctrl.children:
                        if mark.name != PARA + "indexmark":
                            continue
                        keys = {n.name: text_content(xml, n) for n in mark.children}
                        term = keys.get(PARA + "firstKey")
                        if term:
                            marks.append((section, paragraph, term, keys.get(PARA + "secondKey", "")))
    return marks


def document_index(data, args, work, binary):
    package = Package(data)
    marks = index_marks(package)
    candidate = work / "index.hwpx"
    if args["action"] == "insert":
        updated, _ = insert(package, args, binary)
        actual = index_marks(Package(updated))
        expected = (args.get("section", 0), args.get("paragraph", 0), args["term"].strip(), args.get("subterm", "").strip())
        if Counter(actual) != Counter([*marks, expected]):
            raise ValueError("The new index mark could not be verified.")
    elif args["action"] == "generateIndex" and not set(args) & {"term", "subterm", "offset", "section", "paragraph", "bookmark", "display", "sequenceName", "asOf"}:
        if not marks:
            raise ValueError("Mark a body paragraph before generating the index.")
        candidate.write_bytes(data)
        pages = page_numbers(candidate, {(s, p) for s, p, _, _ in marks}, work)
        groups = {}
        for s, p, term, subterm in marks:
            groups.setdefault((term, subterm), set()).add(int(pages[(s, p)]))
        rows = ["찾아보기"]
        for (term, subterm), numbers in sorted(groups.items()):
            label = term + (" — " + subterm if subterm else "")
            rows.append(label + "  " + ", ".join(str(n) for n in sorted(numbers)))
        section = len(package.sections) - 1
        _, xml, paragraphs = package.sections[section]
        if not paragraphs:
            raise ValueError("The last section has no body paragraph.")
        at = paragraphs[-1].end
        fragment = "".join(f'<hp:p xmlns:hp="{HP}" id="0" paraPrIDRef="0" styleIDRef="0" pageBreak="{int(i == 0)}" columnBreak="0" merged="0">'
                           f'<hp:run charPrIDRef="0"><hp:t>{html.escape(row)}</hp:t></hp:run></hp:p>' for i, row in enumerate(rows))
        updated = package.write({section: [(at, at, fragment.encode())]})
    else:
        raise ValueError("Choose insert or generateIndex for index marks.")
    candidate.write_bytes(updated)
    return candidate, {"changedCount": 1, "indexMarkCount": len(index_marks(Package(updated)))}


def edit(data, args, work, binary=False):
    if args.get("kind") == "index":
        return document_index(data, args, work, binary)
    if set(args) & {"term", "subterm"}:
        raise ValueError("Terms require kind=index.")
    try:
        value = args.get("asOf")
        if value is not None and not re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2}", value):
            raise ValueError
        day = datetime.date.fromisoformat(value) if value else datetime.date.today()
    except (TypeError, ValueError):
        raise ValueError("asOf must be a valid YYYY-MM-DD date.") from None
    current = data
    identifier = None
    if args["action"] == "insert":
        current, identifier = insert(Package(data), args, binary)
    elif (
        args["action"] != "refresh"
        or set(args) & {"bookmark", "display", "section", "paragraph", "offset"}
        or args.get("kind", "ref") not in ("ref", "date", "sequence")
        or ("sequenceName" in args and args.get("kind") != "sequence")
        or ("asOf" in args and args.get("kind") == "sequence")
    ):
        raise ValueError("Invalid refresh arguments.")
    candidate = work / "candidate.hwpx"
    os.close(os.open(candidate, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600))
    refreshed = set()
    for _ in range(8):
        candidate.write_bytes(current)
        result, changed, skipped, total = refresh(
            Package(current), args, candidate, work, identifier, day
        )
        refreshed.update(changed)
        if result == current:
            if identifier is not None and (total < 1 or (args.get("kind") != "sequence" and total != 1)):
                raise ValueError("Could not verify the inserted field.")
            return candidate, {
                "changedCount": int(data != result),
                "fieldCount": total,
                "refreshedCount": len(refreshed),
                "skippedCount": skipped,
                **({"fieldId": identifier} if identifier else {}),
            }
        current = result
    raise ValueError("Printed page references did not stabilize.")


def field_projection(data):
    package = Package(data)
    texts = []
    for _, xml, _ in package.sections:
        nodes = [n for n in xml.elements if n.name == PARA + "t"]
        texts.append(([n.start for n in nodes], [text_content(xml, n) for n in nodes]))
    result = []
    for s, p, begin, pair in package.fields:
        starts, values = texts[s]
        cached = None
        if pair:
            first, last = bisect_left(starts, begin.parent.end), bisect_left(starts, pair[1].parent.start)
            cached = (pair[0], "".join(values[first:last]))
        result.append((s, p, begin.attrs.get("id"), begin.attrs.get("type"), begin.attrs.get("name", ""),
                       parameters(package.sections[s][1], begin).get("Command"), cached,
                       package.sequences.get((s, begin.start))))
    return result


def edit_hwp(data, args, work):
    original = work / "original.hwp"
    original.write_bytes(data)
    def convert(command, src, dest):
        run = subprocess.run([os.environ.get("RHWP_BIN", "rhwp"), command, str(src), str(dest)],
                             stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=40)
        if run.returncode or not dest.is_file():
            raise ValueError("Could not reopen the document with the installed rhwp runtime")
        return load_file(dest)
    projected = work / "source.hwpx"
    source = convert("export-hwpx", original, projected)
    if convert("convert", projected, work / "baseline.hwp") != data:
        raise ValueError("The HWP5 source cannot be reproduced byte for byte for this field edit")
    candidate, report = edit(source, args, work, binary=True)
    if not report["changedCount"]:
        return original, report
    output = work / "edited.hwp"
    convert("convert", candidate, output)
    reopened = convert("export-hwpx", output, work / "reopened.hwpx")
    if index_marks(Package(load_file(candidate))) != index_marks(Package(reopened)):
        raise ValueError("Native index marks changed during HWP5 save")
    if field_projection(load_file(candidate)) != field_projection(reopened):
        raise ValueError("The native field commands, anchors or displayed values changed during HWP5 save")
    return output, report


def reply(request):
    method = request["method"]
    if method == "initialize":
        from hwpx_revision_mcp import reply as shared

        result = shared(request)
        result["serverInfo"] = {"name": "rhwp-fields", "version": "1.3.0"}
        return result
    if method == "tools/list":
        return {"tools": [TOOL]}
    if method == "ping":
        return {}
    if method != "tools/call":
        raise LookupError("Unknown method.")
    try:
        params = request["params"]
        args = params["arguments"]
        definition = TOOL["inputSchema"]
        if (
            params["name"] != TOOL["name"]
            or not isinstance(args, dict)
            or not set(definition["required"]) <= args.keys() <= definition["properties"].keys()
        ):
            raise ValueError("Invalid document field arguments.")
        src, output = Path(args["path"]), Path(args["output"])
        if (
            src.suffix.lower() not in (".hwp", ".hwpx")
            or output.suffix.lower() != src.suffix.lower()
            or src.resolve() == output.resolve()
            or output.exists()
        ):
            raise ValueError("Specify a source and new output of the same HWP or HWPX format.")
        with tempfile.TemporaryDirectory(dir=output.parent) as folder:
            binary = src.suffix.lower() == ".hwp"
            candidate, report = (edit_hwp if binary else edit)(load_file(src), args, Path(folder))
            os.link(candidate, output)
        report.update(output=str(output), outputFormat="hwp5" if binary else "hwpx")
        return {"content": [{"type": "text", "text": json.dumps(report)}], "structuredContent": report}
    except (
        KeyError,
        ValueError,
        TypeError,
        RuntimeError,
        OSError,
        expat.ExpatError,
        zlib.error,
        zipfile.BadZipFile,
        subprocess.TimeoutExpired,
    ) as e:
        return {"isError": True, "content": [{"type": "text", "text": str(e)}]}


if __name__ == "__main__":
    serve(reply)
