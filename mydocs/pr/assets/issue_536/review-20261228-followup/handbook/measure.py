"""Run either full handbook comparison from the root of the matching checkout."""
import argparse
import csv
import hashlib
import json
import sys
from pathlib import Path

ROOT = Path.cwd()
sys.path.insert(0, str(ROOT))
from scripts import visual_sweep as sweep
from scripts import visual_sweep_handbook as handbook


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--rhwp-bin', type=Path, required=True)
    parser.add_argument('--wasm-pkg', type=Path)
    parser.add_argument('--workers', type=int, default=1)
    parser.add_argument('--resume', action='store_true')
    args = parser.parse_args()
    backend = 'wasm-canvas2d' if args.wasm_pkg else 'native-skia'
    binary = str(args.rhwp_bin.resolve(strict=True))
    sha = sweep.git_head_identifier(ROOT)
    target = sweep.Target(backend, handbook.DOC, handbook.PDF)
    output = ROOT / 'output' / 'pr-review' / ('handbook-' + sha[:11])
    results = output / backend
    if results.exists() and not args.resume:
        raise FileExistsError('Use a clean output directory or --resume')
    sweep.ensure_tools('webfont' if args.wasm_pkg else 'native-skia')
    sweep.ensure_default_rhwp_binary_is_current(ROOT, binary)
    for path, expected in [(handbook.DOC, handbook.DOC_SHA), (handbook.PDF, handbook.PDF_SHA),
                           (handbook.BASELINE, handbook.BASELINE_SHA)]:
        if digest(path) != expected:
            raise ValueError(f'Unexpected input hash for {path}')
    fonts = list(sweep.default_sweep_font_paths())
    records = handbook.supply_webfonts(
        ROOT, output.parent / 'handbook-8153-webfont-cache', font_paths=fonts)
    fonts.extend(Path(row['native_path']).parent for row in records)
    manifest = sweep.render_target(
        ROOT, target, output, binary, 96, sweep.DEFAULT_PIXEL_DIFF_THRESHOLD, None,
        resume=args.resume, svg_rasterizer='webfont', wasm_pkg=args.wasm_pkg,
        compat='2024', font_paths=fonts, rasterizer='png', page_workers=args.workers,
        silhouette_only=True)
    status = handbook.compare(ROOT, manifest, dpi=96, backend=backend)
    if status.get('reason'):
        raise ValueError(status)
    evidence = manifest['provenance']
    if (evidence['git_head'] != sha or digest(Path(binary)) != evidence['rhwp_binary']['sha256']
            or manifest.get('missing_pages') or manifest.get('excluded_regions')
            or digest(results / 'silhouette.tsv') != manifest['tsv_sha256']
            or manifest['exported_png_source_pages'] != handbook.PAGES
            or manifest['exported_render_tree_pages'] != handbook.PAGES
            or manifest['exported_pdf_pages'] != handbook.PAGES):
        raise ValueError('Incomplete export')
    all_pages = list(range(1, handbook.PAGES + 1))
    for items in (manifest['inputs'], manifest['metrics']):
        if [row['page'] for row in items] != all_pages:
            raise ValueError('Page order or count mismatch')
    if args.wasm_pkg:
        consumed = {f['sha256'] for f in evidence['wasm']['files']}
        if consumed != {digest(args.wasm_pkg / f) for f in ('rhwp.js', 'rhwp_bg.wasm')}:
            raise ValueError('Unexpected WASM artifact')
    baseline = {int(row['page']): row[handbook.METRIC] for row in handbook.baseline_rows(ROOT, backend)}
    with (results / 'pages.tsv').open('w', newline='') as out:
        tab = csv.writer(out, delimiter='\t', lineterminator='\n')
        tab.writerow(['page', 'baseline_percent', 'raw_match_percent', 'display_percent',
                      'unmatched_pixels', 'content_union_pixels', 'output_sha256', 'reference_sha256'])
        for metric, pair in zip(manifest['metrics'], manifest['inputs']):
            for source in ('rhwp', 'pdf'):
                if digest(Path(pair[source + '_png'])) != pair[source + '_sha256']:
                    raise ValueError(f'Invalid PNG digest on page {pair["page"]}')
            page = metric['page']
            tab.writerow([page, baseline[page], metric[handbook.METRIC], f"{metric[handbook.METRIC]:.2f}",
                          metric['silhouette_raw_unmatched_pixels'], metric['silhouette_content_union_pixels'],
                          pair['rhwp_sha256'], pair['pdf_sha256']])
    status.update(git_head=sha, tsv_sha256=manifest['tsv_sha256'],
                  native_sha256=digest(Path(binary)), pages_tsv_sha256=digest(results / 'pages.tsv'),
                  webfonts=[{k: v for k, v in entry.items() if k != 'native_path'} for entry in records])
    if args.wasm_pkg:
        status.update(js_sha256=digest(args.wasm_pkg / 'rhwp.js'), wasm_sha256=digest(args.wasm_pkg / 'rhwp_bg.wasm'))
    sweep.write_json_atomic(results / 'gate.json', status)
    print(sha, backend, status['status'], status['regressions'], flush=True)
    return 0 if status['status'] == 'passed' else 1


if __name__ == '__main__':
    sys.exit(main())
