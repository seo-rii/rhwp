"""Build the portable Python 3.10+ MCP runtime from the two adjacent sources."""
from pathlib import Path
from zipfile import ZipFile, ZipInfo, ZIP_DEFLATED

root = Path(__file__).parent
with ZipFile(root / 'hwpx_watermark_mcp.pyz', 'w') as archive:
    for name, source in [('__main__.py', 'hwpx_watermark_mcp.py'), ('hwpx_revision_mcp.py', 'hwpx_revision_mcp.py')]:
        info = ZipInfo(name, (1980, 1, 1, 0, 0, 0))
        info.external_attr = 0o100644 << 16
        info.compress_type = ZIP_DEFLATED
        archive.writestr(info, (root / source).read_bytes())
