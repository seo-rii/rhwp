# Printed page watermarks for HWPX

Start the stdio MCP server with `python3 scripts/hwpx_watermark_mcp.pyz` (Python 3.10+).
The runtime contains both Python sources and uses the standard library.
To regenerate it, run `python3 scripts/build_hwpx_watermark_mcp.py`.

`hwp_set_watermark` writes a new HWPX at `output`. Supply `path`, `output`,
`action: "set"`, and `text`. The optional `pointSize` defaults to 28 and `color`
to `#C4C4C4`. Repeating the operation updates the existing watermark. Use
`action: "clear"` to remove the managed watermark. The output path must be new.

The watermark is a borderless text box centered on the paper behind the document
text. It lives on a native double-sided background master page. If a master is
already present, its original objects stay in place. Clear removes the generated
master when it is otherwise empty. A character style may remain available after
clearing. `hwp_get_watermark` returns managed text and master IDs.

This version supports HWPX with visible double-sided background masters and
explicit section references. Resolve a hidden, odd/even, foreground, or optional
master configuration separately. HWP5 editing and picture watermarks are outside
this version's supported inputs.
