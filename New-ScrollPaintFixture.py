"""Generate four pages of distinct colored paint markers."""

import argparse
from pathlib import Path
from xml.dom import Node, minidom
from zipfile import ZipFile

COLORS = ("#DD1F24", "#159E25", "#2353C4", "#9D30A5")
LINES = 18
parser = argparse.ArgumentParser()
parser.add_argument("--source", type=Path, required=True)
parser.add_argument("--output", type=Path, required=True)
args = parser.parse_args()

with ZipFile(args.source) as source:
    header = minidom.parseString(source.read("Contents/header.xml"))
    section = minidom.parseString(source.read("Contents/section0.xml"))
    styles, = header.getElementsByTagNameNS("*", "charProperties")
    original = [node for node in styles.childNodes if node.nodeType == Node.ELEMENT_NODE]
    template, = [node for node in original if node.getAttribute("id") == "0"]
    first_style = max(int(node.getAttribute("id")) for node in original) + 1
    for offset, color in enumerate(COLORS):
        style = template.cloneNode(True)
        style.setAttribute("id", str(first_style + offset))
        style.setAttribute("height", "1280")
        style.setAttribute("textColor", color)
        styles.appendChild(style)
    styles.setAttribute("itemCnt", str(len(original) + len(COLORS)))

    root = section.documentElement
    first, = [node for node in root.childNodes if node.nodeType == Node.ELEMENT_NODE]
    namespace = first.namespaceURI
    definition, = first.getElementsByTagNameNS(namespace, "pagePr")
    definition.setAttribute("width", "55000")
    definition.setAttribute("height", "60000")
    margin, = definition.getElementsByTagNameNS(namespace, "margin")
    margin.setAttribute("top", "4800")
    margin.setAttribute("bottom", "4400")
    for node in list(first.getElementsByTagNameNS(namespace, "linesegarray")):
        node.parentNode.removeChild(node)

    text, = first.getElementsByTagNameNS(namespace, "t")
    run = text.parentNode
    run.setAttribute("charPrIDRef", str(first_style))
    text.firstChild.nodeValue = "█" * 21 + " P1-01"
    base_id = int(first.getAttribute("id"))
    for page in range(len(COLORS)):
        for line in range(LINES):
            if page == 0 and line == 0:
                continue
            paragraph = first.cloneNode(False)
            paragraph.setAttribute("id", str(base_id + page * LINES + line))
            paragraph.setAttribute("pageBreak", "1" if line == 0 else "0")
            marker = section.createElementNS(namespace, run.tagName)
            marker.setAttribute("charPrIDRef", str(first_style + page))
            glyphs = section.createElementNS(namespace, text.tagName)
            glyphs.appendChild(section.createTextNode("█" * 21 + f" P{page + 1}-{line + 1:02d}"))
            marker.appendChild(glyphs)
            paragraph.appendChild(marker)
            root.appendChild(paragraph)

    replacements = {
        "Contents/header.xml": header.toxml(encoding="utf-8"),
        "Contents/section0.xml": section.toxml(encoding="utf-8"),
    }
    with ZipFile(args.output, "w") as output:
        for entry in source.infolist():
            output.writestr(entry, replacements.get(entry.filename, source.read(entry)))
