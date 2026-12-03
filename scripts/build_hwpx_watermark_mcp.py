"""Build the portable Python 3.10+ MCP runtime from the two adjacent sources."""
import argparse
from pathlib import Path
from zipfile import ZipFile, ZipInfo, ZIP_DEFLATED

parser = argparse.ArgumentParser()
parser.add_argument('--tool', choices=('watermark', 'toc'), default='watermark')
entry = 'hwpx_' + parser.parse_args().tool + '_mcp'
root = Path(__file__).parent
with ZipFile(root / (entry + '.pyz'), 'w') as archive:
    for name, source in [('__main__.py', entry + '.py'), ('hwpx_revision_mcp.py', 'hwpx_revision_mcp.py')]:
        info = ZipInfo(name, (1980, 1, 1, 0, 0, 0))
        info.external_attr = 0o100644 << 16
        info.compress_type = ZIP_DEFLATED
        archive.writestr(info, (root / source).read_bytes())
