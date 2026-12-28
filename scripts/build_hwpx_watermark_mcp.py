"""Build the portable Python 3.10+ MCP runtime from the two adjacent sources."""
import argparse
from pathlib import Path
from zipfile import ZipFile, ZipInfo, ZIP_DEFLATED

parser = argparse.ArgumentParser()
parser.add_argument('--tool', choices=('watermark', 'toc', 'fields', 'cell_appearance'), default='watermark')
tool = parser.parse_args().tool
entry = 'hwpx_' + tool + '_mcp'
root = Path(__file__).parent
with ZipFile(root / (entry + '.pyz'), 'w') as archive:
    sources = [('__main__.py', entry + '.py'), ('hwpx_revision_mcp.py', 'hwpx_revision_mcp.py')]
    if tool in ('watermark', 'toc', 'fields', 'cell_appearance'):
        sources.append(('hwp5_projection.py', 'hwp5_projection.py'))
    if tool == 'fields':
        sources.append(('hwpx_toc_mcp.py', 'hwpx_toc_mcp.py'))
    for name, source in sources:
        info = ZipInfo(name, (1980, 1, 1, 0, 0, 0))
        info.external_attr = 0o100644 << 16
        info.compress_type = ZIP_DEFLATED
        archive.writestr(info, (root / source).read_bytes())
