"""Edit a reversible HWP5 projection and verify the saved native document."""
import os
import subprocess
from hwpx_revision_mcp import load_file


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
