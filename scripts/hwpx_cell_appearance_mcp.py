"""Copy cell BorderFill references into native nested tables over stdio MCP."""
import hashlib
import io
import json
import os
import re
import subprocess
import tempfile
import zipfile
from pathlib import Path
from xml.parsers.expat import ExpatError

from hwp5_projection import edit_binary_projection, replace_part
from hwpx_revision_mcp import HEAD, PARA, MAX_EXPANDED, XmlPart, load_file, schema, serve

INDEX = {"type": "integer", "minimum": 0}
SIZE = {"type": "integer", "minimum": 1}
COORDS = {side + key: SIZE if key in ("Table", "Rows", "Columns") else INDEX
          for side in ("source", "target") for key in ("Table", "Row", "Column", "Rows", "Columns")}
TOOL = schema("hwp_copy_nested_cell_appearance",
              "Copy a rectangular region's cell borders and fills to a nested table in the same HWPX or reversibly convertible HWP5. "
              "Use one-based table numbers from list_document_tables and zero-based row and column coordinates. "
              "Repeat or crop the source to fill the target; include entire merged destination cells.",
              {"path": {"type": "string"}, "output": {"type": "string"}, **COORDS}, ["path", "output", *COORDS])


def children(element, name):
    return [child for child in element.children if child.name == PARA + name]


def only(values):
    if len(values) != 1:
        raise ValueError("Missing or ambiguous table component")
    return values[0]


def native_tables(path):
    with tempfile.TemporaryFile() as output:
        subprocess.run([os.environ.get("RHWP_BIN", "rhwp"), "export-tables", path, "--json"],
                       stdout=output, stderr=subprocess.DEVNULL, check=True, timeout=35)
        if output.tell() > 8 * 1024 * 1024:
            raise ValueError("Table inventory exceeds 8 MiB")
        output.seek(0)
        return json.load(output)["tables"]


def table_inventory(archive, trees):
    # Pair actual native tables with direct HWPX table controls by their section,
    # body paragraph, parent physical cell and cell paragraph, retaining control order.
    def direct_tables(paragraph):
        return [t for run in children(paragraph, "run") for t in children(run, "tbl")]
    def pair(node, tree):
        cells = [c for row in children(node, "tr") for c in children(row, "tc")]
        if len(cells) != len(tree["cells"]) or (int(node.attrs["rowCnt"]), int(node.attrs["colCnt"])) != (tree["rows"], tree["cols"]):
            raise ValueError("Native and stored tables differ")
        for cell, value in zip(cells, tree["cells"]):
            pos, span = only(children(cell, "cellAddr")), only(children(cell, "cellSpan"))
            if [int(pos.attrs["rowAddr"]), int(pos.attrs["colAddr"]), int(span.attrs["rowSpan"]), int(span.attrs["colSpan"])] != [
                    value[k] for k in ("row", "col", "rowSpan", "colSpan")]:
                raise ValueError("Native and stored cell anchors differ")
        result.append((name, part, node, tree, cells))
        for i, (cell, value) in enumerate(zip(cells, tree["cells"])):
            paragraphs = children(only(children(cell, "subList")), "p")
            nested = value.get("nested", [])
            seen = 0
            for pi, paragraph in enumerate(paragraphs):
                actual = direct_tables(paragraph)
                expected = [g for g in nested if g.get("containerPath") == [*tree.get("containerPath", []),
                            {"kind": "tableCell", "control": tree["control"], "cell": i, "paragraph": pi}]]
                if len(expected) != len(actual) or expected != sorted(expected, key=lambda g: g["control"]):
                    raise ValueError("Unsupported nested table container")
                for child, child_tree in zip(actual, expected):
                    pair(child, child_tree)
                    seen += 1
            if seen != len(nested):
                raise ValueError("Unresolved nested table")
    result = []
    sections = sorted((int(m[1]), n) for n in archive.namelist() if (m := re.fullmatch(r"Contents/section(\d+)\.xml", n)))
    if [i for i,_ in sections] != list(range(len(sections))) or any(t.get("containerPath") for t in trees):
        raise ValueError("Requires body and cell tables in ordinary document sections")
    seen = []
    for si, name in sections:
        part = XmlPart(archive.read(name))
        for pi, paragraph in enumerate(children(part.elements[0], "p")):
            actual = direct_tables(paragraph)
            expected = [t for t in trees if t["section"] == si and t["paragraph"] == pi]
            if len(actual) != len(expected) or expected != sorted(expected, key=lambda t: t["control"]):
                raise ValueError("Unresolved body table")
            for node, table in zip(actual, expected):
                pair(node, table)
                seen.append(table)
    if seen != trees:
        raise ValueError("Table order differs from the native table inventory")
    return result


def process(data, path, args):
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        infos = archive.infolist()
        names = archive.namelist()
        if (len(infos) > 4096 or len(set(names)) != len(names) or sum(i.file_size for i in infos) > MAX_EXPANDED
                or any(i.flag_bits & 1 or "signature" in i.filename.lower() for i in infos)
                or archive.read("mimetype").strip() != b"application/hwp+zip"):
            raise ValueError("Unsupported package, signature or encryption")
        entries = table_inventory(archive, native_tables(path))
        styles = {n.attrs["id"] for n in XmlPart(archive.read("Contents/header.xml")).elements if n.name == HEAD + "borderFill"}
        def window(side):
            ti, r,c,h,w = [args[side+k] for k in ("Table","Row","Column","Rows","Columns")]
            if not 1 <= ti <= len(entries): raise ValueError("Unknown table number")
            name, part, node, table, cells = entries[ti-1]
            if r+h > table["rows"] or c+w > table["cols"] or h*w > 100000:
                raise ValueError("Invalid or oversized cell range")
            if children(node,"cellzoneList") or children(node,"cellZoneList"):
                raise ValueError("Table zone appearance requires native effective-style resolution")
            if side == "target":
                if not table.get("containerPath"):
                    raise ValueError("Select a nested destination table")
                parent = node
                while parent:
                    if parent.attrs.get("protect","0") not in ("0","false") or parent.attrs.get("lock","0") not in ("0","false"):
                        raise ValueError("Nested target is protected")
                    parent = parent.parent
            grid = {}
            selected = []
            for cell, native in zip(cells, table["cells"]):
                y,x,dh,dw = (native[k] for k in ("row","col","rowSpan","colSpan"))
                if y>=r+h or x>=c+w or y+dh<=r or x+dw<=c: continue
                style = cell.attrs["borderFillIDRef"]
                if style not in styles: raise ValueError("Missing BorderFill definition")
                if side == "target" and (cell.attrs.get("protect","0") not in ("0","false") or y<r or x<c or y+dh>r+h or x+dw>c+w):
                    raise ValueError("Target includes protected or partial merged cells")
                selected.append((cell,y-r,x-c,style))
                for row in range(max(r,y),min(r+h,y+dh)):
                    for col in range(max(c,x),min(c+w,x+dw)):
                        key = row-r,col-c
                        if key in grid: raise ValueError("Overlapping table cells")
                        grid[key] = style
            if len(grid) != h*w: raise ValueError("Incomplete table rectangle")
            return name,part,grid,selected,h,w
        _,_,source,_,height,width = window("source")
        name,part,_,targets,_,_ = window("target")
        edits = []
        for cell,row,col,current in targets:
            wanted = source[row%height,col%width]
            if current != wanted: edits.append(part.attribute_edit(cell,"borderFillIDRef",wanted))
        return replace_part(data,name,part.patch(edits)) if edits else data, {"changedCount":len(edits)}


def run(args):
    for k, spec in COORDS.items():
        if type(args[k]) is not int or not spec["minimum"] <= args[k] <= 0xffffffff:
            raise ValueError("Invalid coordinate " + k)
    src, dest = Path(args["path"]), Path(args["output"])
    data = load_file(src)
    binary = data.startswith(bytes.fromhex("d0cf11e0a1b11ae1"))
    ext = ".hwp" if binary else ".hwpx"
    if src.resolve() == dest.resolve() or dest.exists() or dest.suffix.lower() != ext:
        raise ValueError("Choose a new output file of the same format")
    if binary:
        with tempfile.TemporaryDirectory() as tmp:
            work = Path(tmp)
            def edit(projection):
                candidate, report = process(projection, work/"source.hwpx", args)
                out = work/"edited.hwpx"
                out.write_bytes(candidate)
                return out, report
            def signature(projection, _):
                # Validate all projected paragraph, header, asset and metadata parts.
                # HWPX preview images/text are derived and can differ after native save.
                with zipfile.ZipFile(io.BytesIO(projection)) as archive:
                    return sorted((n,hashlib.sha256(archive.read(n)).digest()) for n in archive.namelist()
                                  if not n.startswith("Preview/"))
            out, report = edit_binary_projection(data,work,edit,signature)
            saved = load_file(out)
    else:
        saved, report = process(data,src,args)
    with tempfile.NamedTemporaryFile(dir=dest.parent, suffix=ext, delete=False) as temporary:
        staged = Path(temporary.name)
    try:
        staged.write_bytes(saved)
        if native_tables(staged) != native_tables(src):
            raise ValueError("Saved table contents or layout do not match the source")
        os.link(staged, dest)
    finally:
        staged.unlink()
    return {**report,"output":str(dest),"outputFormat":"hwp5" if binary else "hwpx"}


def reply(request):
    if request["method"] == "initialize":
        from hwpx_revision_mcp import reply as handshake
        result = handshake(request)
        result["serverInfo"] = {"name":"rhwp-cell-appearance","version":"1.0.0"}
        return result
    if request["method"] == "tools/list": return {"tools":[TOOL]}
    if request["method"] == "ping": return {}
    if request["method"] != "tools/call": raise LookupError("Unknown MCP method")
    try:
        params = request["params"]
        args = params["arguments"]
        if params["name"] != TOOL["name"] or not isinstance(args,dict) or set(args) != set(TOOL["inputSchema"]["required"]):
            raise ValueError("Invalid table appearance arguments")
        result = run(args)
        return {"structuredContent":result,"content":[{"type":"text","text":json.dumps(result)}]}
    except (ValueError, TypeError, KeyError, OSError, RuntimeError, subprocess.SubprocessError, zipfile.BadZipFile, ExpatError) as error:
        return {"isError":True,"content":[{"type":"text","text":str(error)}]}


if __name__ == "__main__":
    serve(reply)
