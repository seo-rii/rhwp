using System.Text;
using System.Text.Json;

namespace Rhwp.WinUI;

internal static partial class LocalAgentDocumentTools
{
    private static void AddPageAuthoringTools(List<LocalAgentMcpTool> tools)
    {
        bool Available(LocalAgentContext context) => context.CanAuthorPages;
        var index = new { type = "integer", minimum = 0 };
        var table = new { type = "integer", minimum = 1, description = "Table number from list_tables in this document revision. Includes nested tables." };
        var text = new { type = "string", maxLength = 2000 };
        var coordinate = new { type = "integer", minimum = 1, maximum = ushort.MaxValue };
        var change = new { type = "object", properties = new { row = coordinate, column = coordinate, text }, required = new[] { "row", "column", "text" }, additionalProperties = false };
        var variants = new object[]
        {
            new { type = "object", properties = new { kind = new { type = "string", @enum = new[] { "paragraph" } }, text = new { type = "string" }, style = new { type = "string", minLength = 1, maxLength = 100 } },
                required = new[] { "kind", "text" }, additionalProperties = false },
            new { type = "object", properties = new { kind = new { type = "string", @enum = new[] { "table" } }, columns = new { type = "integer", minimum = 1, maximum = 20 }, cells = new { type = "array", minItems = 1, maxItems = 400, items = text } },
                required = new[] { "kind", "columns", "cells" }, additionalProperties = false },
            new { type = "object", properties = new { kind = new { type = "string", @enum = new[] { "cloneTable" } }, table, changes = new { type = "array", maxItems = 400, items = change } },
                required = new[] { "kind", "table" }, additionalProperties = false },
        };
        int Index(JsonElement args, string key, int min) => args.TryGetProperty(key, out var n)
            && n.TryGetInt32(out int value) && value >= min ? value : throw new InvalidDataException($"Invalid {key}.");
        int From(JsonElement args) => args.TryGetProperty("from", out _) ? Index(args, "from", 0) : 0;
        tools.Add(new("list_tables", "List body and nested tables in document order. Each table has a one-based number, dimensions, physical cell count, nesting depth and text preview. Continue at nextFrom.",
            new { type = "object", properties = new { from = index }, additionalProperties = false }, Available,
            Read: async (worker, page, _, args, token) => await worker.AgentInspectAsync(page.Target, new { kind = "tables", from = From(args) }, token)));
        tools.Add(new("read_table_structure", "Read physical cells of a table from list_tables, including blank cells, one-based grid coordinates, merged spans, sizes in HWP units, and first-paragraph text. Continue at nextFrom. Use this structure when copying a form.",
            new { type = "object", properties = new { table, from = index }, required = new[] { "table" }, additionalProperties = false }, Available,
            Read: async (worker, page, _, args, token) => await worker.AgentInspectAsync(page.Target, new { kind = "tableStructure", table = Index(args, "table", 1), from = From(args) }, token)));
        tools.Add(new("append_page", "Append an explicit page break and ordered, editable paragraphs and tables at the document end, even if the cursor is in a table, text is selected, or the final body paragraph contains only an object. One approval and undo. A paragraph accepts text and an optional document style, including an empty line. A table accepts columns and row-major cells. A cloneTable copies an existing table including its borders, widths, merged/empty cells and nested objects. Optional changes replace the first paragraph at distinct one-based top-left coordinates in the copy. Read the source using list_tables and read_table_structure. Existing pages and the source table are preserved.",
            WriteSchema(new { blocks = new { type = "array", minItems = 1, maxItems = 128, items = new { oneOf = variants } } }, "blocks"),
            c => c.CanAuthorPages && (c.Scope == "page" && c.LastBody is not null || c.Scope == "selection" && c.SelectedRange is not null), PageProposal));
    }

    private static LocalAgentProposal PageProposal(LocalAgentContext context, JsonElement args)
    {
        var blocks = args.GetProperty("blocks");
        if (blocks.ValueKind != JsonValueKind.Array || blocks.GetArrayLength() is < 1 or > 128)
            throw new InvalidDataException("Supply 1–128 page blocks.");
        var preview = new StringBuilder();
        bool hasTemplate = false;
        foreach (var block in blocks.EnumerateArray())
        {
            if (preview.Length != 0) preview.AppendLine();
            string kind = block.GetProperty("kind").GetString() ?? "";
            switch (kind)
            {
                case "paragraph":
                    Keys(block, "kind", "text", "style");
                    string paragraph = block.GetProperty("text").GetString() ?? throw new InvalidDataException("Provide paragraph text.");
                    if (paragraph.Any(char.IsControl)) throw new InvalidDataException("Use a separate block for each paragraph.");
                    if (block.TryGetProperty("style", out var s))
                    {
                        string? name = s.GetString();
                        if (string.IsNullOrWhiteSpace(name) || name.Length > 100) throw new InvalidDataException("Use a document paragraph style name.");
                        preview.Append('[').Append(name).Append("] ");
                    }
                    preview.Append(paragraph.Length == 0 ? "(빈 문단)" : paragraph);
                    break;
                case "table":
                    Keys(block, "kind", "columns", "cells");
                    int columns = block.GetProperty("columns").GetInt32();
                    var cells = block.GetProperty("cells");
                    if (columns is < 1 or > 20 || cells.ValueKind != JsonValueKind.Array || cells.GetArrayLength() is < 1 or > 400 || cells.GetArrayLength() % columns != 0)
                        throw new InvalidDataException("Supply complete table rows with 1–20 columns and up to 400 cells.");
                    preview.Append($"새 표 · {cells.GetArrayLength() / columns}행 {columns}열");
                    int i = 0;
                    foreach (var cell in cells.EnumerateArray())
                    {
                        preview.Append(i++ % columns == 0 ? "\n" : " │ ").Append(TableLine(cell.GetString() ?? throw new InvalidDataException("Supply cell text.")));
                    }
                    break;
                case "cloneTable":
                    Keys(block, "kind", "table", "changes");
                    int table = block.GetProperty("table").GetInt32();
                    if (table < 1) throw new InvalidDataException("Use a table number from list_tables.");
                    hasTemplate = true;
                    preview.Append($"{table}번 표 복사");
                    if (!block.TryGetProperty("changes", out var changes)) break;
                    if (changes.ValueKind != JsonValueKind.Array || changes.GetArrayLength() > 400) throw new InvalidDataException("Supply at most 400 cell changes.");
                    var seen = new HashSet<(int, int)>();
                    foreach (var update in changes.EnumerateArray())
                    {
                        Keys(update, "row", "column", "text");
                        int row = update.GetProperty("row").GetInt32(), col = update.GetProperty("column").GetInt32();
                        if (row is < 1 or > ushort.MaxValue || col is < 1 or > ushort.MaxValue || !seen.Add((row, col))) throw new InvalidDataException("Use distinct one-based row and column coordinates.");
                        var value = TableLine(update.GetProperty("text").GetString() ?? throw new InvalidDataException("Supply cell text."));
                        preview.Append($"\n  {row}행 {col}열 → ").Append(value.Length == 0 ? "(비우기)" : value);
                    }
                    break;
                default: throw new InvalidDataException("Choose paragraph, table or cloneTable for the page block kind.");
            }
            if (preview.Length > LocalAgentCli.MaxSelectionLength) throw new InvalidDataException("The page exceeds the complete edit review limit.");
        }
        return new(context.ComputeHash(), preview.ToString(), context.Scope == "page" ? LocalAgentContext.EndTarget : null)
            { Operation = new AppendPage(blocks.Clone(), hasTemplate) };

        static void Keys(JsonElement value, params string[] allowed)
        {
            if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any(p => !allowed.Contains(p.Name)))
                throw new InvalidDataException("Unexpected page block field.");
        }
    }

    private sealed record AppendPage(JsonElement Blocks, bool NeedsSourceCheck) : LocalAgentOperation("문서 끝에 새 쪽 추가")
    {
        internal override string DisplayBefore(string original) => "";
        internal override string DisplayLocation => "문서 끝 · 새 쪽";
        internal override IReadOnlyList<TextSelection> PreviewRanges(TextSelection range) => [];
        internal override string EmptyPreviewHint => "승인하면 문서 끝에서 쪽을 나누고 새 내용을 입력합니다.";
        internal override Func<NativeWorkerDispatcher, PageInfo, LocalAgentContext, JsonElement, CancellationToken, Task<object>>? Prepare => NeedsSourceCheck ? CheckSource : null;

        private async Task<object> CheckSource(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context, JsonElement args, CancellationToken token)
        {
            foreach (var block in Blocks.EnumerateArray().Where(b => b.GetProperty("kind").GetString() == "cloneTable"))
            {
                int table = block.GetProperty("table").GetInt32(), from = 0;
                var wanted = block.TryGetProperty("changes", out var changes)
                    ? changes.EnumerateArray().Select(c => (c.GetProperty("row").GetInt32(), c.GetProperty("column").GetInt32())).ToHashSet() : [];
                while (true)
                {
                    var report = await worker.AgentInspectAsync(page.Target, new { kind = "tableStructure", table, from }, token);
                    foreach (var cell in report.GetProperty("cells").EnumerateArray())
                        if (wanted.Remove((cell.GetProperty("row").GetInt32(), cell.GetProperty("column").GetInt32())) && cell.GetProperty("protected").GetBoolean())
                            throw new InvalidDataException("The requested table cell is protected.");
                    if (wanted.Count == 0) break;
                    if (report.GetProperty("nextFrom") is not { ValueKind: JsonValueKind.Number } next || !next.TryGetInt32(out from))
                        throw new InvalidDataException("Choose the top-left coordinate of a physical cell from read_table_structure.");
                }
            }
            return PageProposal(context, args) with { Operation = this with { NeedsSourceCheck = false } };
        }

        internal override async Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context, TextSelection range, CancellationToken token)
        {
            var seed = context.Caret ?? context.SelectedRange?.Anchor ?? context.Targets?.FirstOrDefault(t => t.Range is not null)?.Range?.Anchor
                ?? throw new InvalidOperationException("문서에서 편집 가능한 본문이나 셀을 확인할 수 없습니다.");
            return await worker.ApplyAddressedTableCommandAsync(page, context.SelectedRange ?? new(seed, seed), new { command = "appendPage", blocks = Blocks }, token);
        }
    }
}
