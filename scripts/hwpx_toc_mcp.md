# HWPX table of contents

Run `python3 scripts/hwpx_toc_mcp.pyz` as an MCP stdio server with Python 3.10+
and rhwp 0.9.1. Set `RHWP_BIN` to the native executable when it is outside PATH.
Rebuild the portable runtime with `python3 scripts/build_hwpx_watermark_mcp.py --tool toc`.

`hwp_set_toc` writes a new HWPX or HWP5 file at `output`. Pass the source `path` and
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
definitions or adjacent user text in that field cause a refusal. HWP5 editing requires exact native source reproduction and verifies the written field, cached labels and native page numbers. A named point bookmark records the HWP5 TOC depth. Refresh can use 7z/7zz to recover original paragraph identifiers when HWPX export renumbers them. An unchanged refresh preserves the binary file byte for byte.

Use `refreshEntry` for a manually typeset contents row in an existing document. Supply zero-based `entryParagraph` and `headingParagraph`, the exact body `headingText`, and the numeric `originalPage` currently visible. Both section indices (`section` and `headingSection`) default to zero. The row must end with a tab leader and a decimal page number and its label must end with the heading text. The update changes only the digits, preserves formatting, and verifies the new page after pagination. For HWP5 the byte-exact input round-trip and saved native pagination checks also apply.
