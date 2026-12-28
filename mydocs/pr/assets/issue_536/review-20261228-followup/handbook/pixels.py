"""List pixels outside the silhouette tolerance on selected measured pages."""
import argparse
import csv
import ctypes
import hashlib
import json
import math
from pathlib import Path
import sys

import numpy as np
from PIL import Image, ImageChops, ImageFilter
import pypdfium2 as pdfium
import pypdfium2.raw as pdfraw

sys.path.insert(0, str(Path.cwd()))
from scripts import visual_sweep as sweep, visual_sweep_handbook as handbook


def ink(image):
    red, green, blue = image.split()
    minimum = ImageChops.darker(ImageChops.darker(red, green), blue)
    return minimum.point([255 if value < 232 else 0 for value in range(256)])


def difference(output, reference):
    left, right = ink(output), ink(reference)
    neighborhood = ImageFilter.MaxFilter(5)
    mask = ImageChops.lighter(
        ImageChops.subtract(left, right.filter(neighborhood)),
        ImageChops.subtract(right, left.filter(neighborhood)))
    for iy, ix in np.argwhere(np.array(mask)):
        x, y = int(ix), int(iy)
        yield x, y, 'output' if left.getpixel((x, y)) else 'reference'


def bounds(page, box):
    l, b, r, t = box
    h = page.get_height()
    return tuple(value * 4 / 3 for value in (l, h - t, r, h - b))


def glyphs(page):
    text = page.get_textpage()
    try:
        for i in range(text.count_chars()):
            c = pdfraw.FPDFText_GetUnicode(text, i)
            if c <= 32 or chr(c).isspace():
                continue
            font = ctypes.create_string_buffer(128)
            flags = ctypes.c_int()
            pdfraw.FPDFText_GetFontInfo(text, i, font, len(font), ctypes.byref(flags))
            yield bounds(page, text.get_charbox(i)), c, font.value.decode(errors='replace')
    finally:
        text.close()


def distance(x, y, box):
    l, t, r, b = box
    return math.hypot(max(l - x, 0, x - r), max(t - y, 0, y - b))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('manifest', type=Path)
    parser.add_argument('pages', nargs='+', type=int)
    parser.add_argument('--images', type=Path, help='Directory containing archived PNG pairs')
    parser.add_argument('--image-bounds', action='store_true')
    args = parser.parse_args()
    manifest = json.loads(args.manifest.read_text())
    if handbook.sha(handbook.PDF) != handbook.PDF_SHA:
        raise ValueError('Unexpected reference PDF')
    pdf = pdfium.PdfDocument(handbook.PDF)
    fields = (['pdf_image_size', 'pdf_image_box_px'] if args.image_bounds else
              ['nearest_pdf_codepoint', 'nearest_pdf_font', 'distance_to_pdf_box_px'])
    tab = csv.writer(sys.stdout, delimiter='\t', lineterminator='\n')
    tab.writerow(['page', 'x_px', 'y_px', 'ink_source', *fields, 'output_rgb', 'reference_rgb'])
    for n in args.pages:
        pair, metric = manifest['inputs'][n - 1], manifest['metrics'][n - 1]
        if pair['page'] != n or metric['page'] != n:
            raise ValueError(f'Unexpected page {n}')
        images = []
        for key in ('rhwp', 'pdf'):
            path = Path(pair[key + '_png'])
            if args.images:
                path = args.images / path.name
            if hashlib.sha256(path.read_bytes()).hexdigest() != pair[key + '_sha256']:
                raise ValueError(f'Unexpected PNG digest on page {n}')
            with Image.open(path) as image:
                images.append(image.convert('RGB'))
        output, reference = sweep.padded_pair(*images)
        points = list(difference(output, reference))
        if len(points) != metric['silhouette_raw_unmatched_pixels']:
            raise ValueError(f'Unexpected count on page {n}')
        page = pdf[n - 1]
        if args.image_bounds:
            pictures = [(bounds(page, obj.get_bounds()), obj.get_px_size())
                        for obj in page.get_objects(filter=[pdfraw.FPDF_PAGEOBJ_IMAGE])]
        else:
            boxes = list(glyphs(page))
        for x, y, source in points:
            if args.image_bounds:
                matches = [(box, size) for box, size in pictures if not distance(x + .5, y + .5, box)]
                box, size = min(matches, key=lambda item: ((item[0][2] - item[0][0]) *
                                                           (item[0][3] - item[0][1])))
                details = [f'{size[0]}x{size[1]}', ','.join(f'{v:.2f}' for v in box)]
            else:
                box, code, font = min(boxes, key=lambda item: distance(x + .5, y + .5, item[0]))
                details = [f'U+{code:04X}', font, f'{distance(x + .5, y + .5, box):.2f}']
            colors = [','.join(map(str, image.getpixel((x, y)))) for image in (output, reference)]
            tab.writerow([n, x, y, source, *details, *colors])
        page.close()
    pdf.close()


if __name__ == '__main__':
    main()
