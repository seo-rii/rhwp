# Printed page watermarks for HWPX

Start the stdio MCP server with `python3 scripts/hwpx_watermark_mcp.pyz` (Python 3.10+).
The runtime contains both Python sources and uses the standard library.
To regenerate it, run `python3 scripts/build_hwpx_watermark_mcp.py`.

`hwp_set_watermark` writes a new HWPX at `output`. Supply `path`, `output`,
`action: "set"`, and one of the following inputs.

- For a text watermark, supply `text`. The default `pointSize` is 28 and
  the default `color` is `#C4C4C4`.
- For a picture watermark, supply a PNG or JPEG file path in `image`.
  `widthMm` defaults to 75 mm and accepts 10–160 mm. The picture keeps
  its aspect ratio, colors and transparency. Images are limited to 5 MiB
  and 24 million pixels.

Repeating the operation updates the same watermark. Use `action: "clear"` to
remove it. The output path must be new.

The watermark is a native text box or picture centered on the paper behind
the document text. It lives on a double-sided background master page and
preserves the other objects on that master. Clear removes a generated master
when it is otherwise empty. A text watermark's character style may remain
available after clearing. An embedded picture stays in the document if
other objects still reference it. `hwp_get_watermark` returns the master ID
and the managed text or embedded image ID.

The tool supports HWPX and byte-reproducible HWP5 documents with visible double-sided background masters and
explicit section references. Hidden, odd/even, foreground and optional masters
require a different editing path.

For HWP5 writes, the companion verifies the managed print objects and compares every rendered SVG page before and after native serialization. A visually unchanged operation preserves the original HWP5 bytes. Reading uses the installed rhwp exporter.
