# HWPX table of contents

Run `python3 scripts/hwpx_toc_mcp.pyz` as an MCP stdio server with Python 3.10+
and rhwp 0.9.1. Set `RHWP_BIN` to the native executable when it is outside PATH.
Rebuild the portable runtime with `python3 scripts/build_hwpx_watermark_mcp.py --tool toc`.

`hwp_set_toc` writes a new HWPX at `output`. Pass the source `path` and
`action: "insert"` to create the native TABLEOFCONTENTS field after the first
paragraph. Optional zero-based `section` and `afterParagraph` select a different
insertion point. `maxLevel` selects outline levels 1 to 7. The tool remembers
this choice for updates.

Use `action: "update"` after heading or layout changes. The server reads actual
body outline levels, paginates the document including the TOC, and writes each
heading's logical numeric page reference. It repeats pagination until those
numbers match the current layout. An existing unmodified result is a no-op.
Generated entries are plain field display paragraphs. Turning a heading into an
outline heading, adding hyperlinks, or refreshing the field in an external editor
are separate operations.

The updater only owns its managed TOC. Additional fields, cells, section
definitions or adjacent user text in that field cause a refusal. Running directly
on a binary HWP5 source is outside this version's support. The Hancom field type
and its cached entries survive HWPX to HWP5 export.
