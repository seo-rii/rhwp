"""Edit a reversible HWP5 projection and verify the saved native document."""
import io
import os
import re
import shutil
import struct
import tempfile
import zipfile
import zlib
import subprocess
from hwpx_revision_mcp import MAX_FILE, MAX_EXPANDED, PARA, XmlPart, hwp_records, load_file


def edit_binary_projection(data, work, edit, signature, recover_ids=None):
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
    baseline = work / "baseline.hwp"
    match = convert("convert", projected, baseline) == data
    if not match and recover_ids:
        restored = recover_ids(source, original, baseline)
        if restored is not None:
            source = restored
            projected.write_bytes(source)
            match = convert("convert", projected, work/"restored.hwp") == data
    if not match:
        raise ValueError("The HWP5 source cannot be reproduced byte for byte for this edit")
    candidate, report = edit(source)
    if not report["changedCount"]:
        if signature(source, projected) != signature(source, original):
            raise ValueError("The cached field values differ from the native document")
        return original, report
    output = work / "edited.hwp"
    convert("convert", candidate, output)
    reopened = convert("export-hwpx", output, work / "reopened.hwpx")
    if signature(load_file(candidate), candidate) != signature(reopened, output):
        raise ValueError("The requested document structure or displayed values changed during HWP5 save")
    return output, report


def replace_part(data, path, value):
    out = io.BytesIO()
    with zipfile.ZipFile(io.BytesIO(data)) as src, zipfile.ZipFile(out,'w') as dst:
        dst.comment = src.comment
        for info in src.infolist():
            dst.writestr(info,value if info.filename == path else src.read(info))
    if out.tell() > MAX_FILE: raise ValueError("The result exceeds 40 MiB.")
    return out.getvalue()


def recover_paragraph_ids(source, original, baseline, section_count):
    # HWPX export allocates fresh sequential paragraph IDs. Recover the stored
    # IDs of an existing managed object, then require exact input reproduction.
    executable = shutil.which('7zz') or shutil.which('7z')
    if not executable:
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
    for section in range(section_count):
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
