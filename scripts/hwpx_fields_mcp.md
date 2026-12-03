# Native bookmark references and dates

Run `python3 scripts/hwpx_fields_mcp.pyz` as an MCP stdio process with Python
3.10+ and rhwp 0.9.1. Set `RHWP_BIN` to the executable when needed. Build the
bundle with `python3 scripts/build_hwpx_watermark_mcp.py --tool fields`.

`hwp_document_fields` accepts a current HWPX `path` and a new HWPX `output`.

| Operation | Arguments |
| --- | --- |
| Insert a DATE | `action: "insert", kind: "date"`. The Korean date format is `YYYY년 M월 D일`. |
| Reference bookmarked text | `action: "insert", kind: "ref", bookmark: "매출", display: "text"`. Select a single-paragraph block bookmark. |
| Reference a bookmarked page | Use `display: "page"` for a point or block bookmark whose anchor paragraph is on one page. |
| Refresh supported fields | `action: "refresh"`. Optional `kind` restricts the update to dates or references. |

For insertion, zero-based `section` and `paragraph` select a body paragraph.
The field is appended by default. `offset` selects a Unicode character boundary
in a plain-text paragraph. `asOf` selects an explicit ISO calendar date for DATE
fields, otherwise the server uses its local date. Refresh updates field display
text and preserves the existing native field ID and parameters. Page references
use the logical printed number after repagination.

The DATE wire parameters match `tests/fixtures/date_path_codes/hancom-date-path-codes.hwpx`.
The bookmark PAGE wire matches `samples/issue6284/child_policy_top_caption_charts.hwpx`.
For bookmark body text the Hancom cross-reference content code is 1 with
`OBJECT_TYPE_NUMBER`. See the [HwpForge reference type documentation](https://docs.rs/hwpforge-foundation/0.16.11/hwpforge_foundation/enums/enum.RefContentType.html).

The HWPX field type enumeration has no arbitrary named SEQ field. The native
renderer displays picture/table/equation numbering according to caption context.
Standalone document-order sequences and HWP5 source editing are outside this
tool's supported operations.
