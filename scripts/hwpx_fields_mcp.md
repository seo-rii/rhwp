# Native bookmark references and dates

Run `python3 scripts/hwpx_fields_mcp.pyz` as an MCP stdio process with Python
3.10+ and rhwp 0.9.1. Set `RHWP_BIN` to the executable when needed. Build the
bundle with `python3 scripts/build_hwpx_watermark_mcp.py --tool fields`.

`hwp_document_fields` accepts an HWP or HWPX `path` and a new `output` of the same format.

| Operation | Arguments |
| --- | --- |
| Insert a DATE | `action: "insert", kind: "date"`. The Korean date format is `YYYY년 M월 D일`. |
| Reference bookmarked text | `action: "insert", kind: "ref", bookmark: "매출", display: "text"`. Select a single-paragraph block bookmark. |
| Reference a bookmarked page | Use `display: "page"` for a point or block bookmark whose anchor paragraph is on one page. |
| Insert a named number | `action: "insert", kind: "sequence", sequenceName: "사례"`. Each series starts at 1 and follows body order across sections. Inserting earlier also updates later numbers in the same series. |
| Refresh supported fields | `action: "refresh"`. Optional `kind` restricts the update to dates, references, or sequences. Use `kind: "sequence", sequenceName: "사례"` to refresh only that series. |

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

### Named sequences

The companion writes the visible digits inside a standard HWPX block bookmark
with a unique generated name. Its `rhwp.Sequence.v1` string parameter carries
the case-sensitive series name. A normal bookmark can have the same name as
the series. Insert labels such as “그림 ” as ordinary formatted text, then
append a number with `sequenceName: "그림"`. Other readers can display and
print the stored numbers. After moving or deleting paragraphs, explicitly
refresh with this tool to renumber them. This representation does not require
a Word SEQ field or another application's calculation engine.

Sequence numbers belong in the main body. A refresh stops atomically when
managed bookmarks have ambiguous names or IDs, their ranges span paragraphs,
or their displayed digits contain user text or other objects. Renaming a
generated bookmark detaches its number from automatic processing by this tool.
For HWP5 the companion first exports to HWPX and reproduces the original binary byte for byte with the installed rhwp runtime. After saving an edit it reopens the binary and checks field IDs, commands, bookmark anchors and cached text. Unsupported source conversions leave the output path empty. A no-op refresh returns the original bytes.

HWP5 stores a series identifier in the generated block-bookmark name so the name-based counters survive saving and reopening in binary format. The identifier is the SHA-256 digest of the normalized series name.

Use `action=insert, kind=index, term=…` with an optional subterm and body section/paragraph. Use `action=generateIndex, kind=index` to append an index on a new page, sorted by term/subterm with duplicate printed page numbers removed. Each invocation inserts a new index. Marked paragraphs that cross printed pages need a more precise page anchor. Binary HWP5 edits require an exact unedited round trip.
