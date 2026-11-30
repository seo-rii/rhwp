using System.Globalization;
using System.Text.Json;

namespace Rhwp.WinUI;

internal static partial class LocalAgentDocumentTools
{
    private static readonly string[] TableScopes = ["cell", "row", "column", "table"];
    private static readonly string[] TableGridActions =
        ["insert_row_above", "insert_row_below", "insert_column_left", "insert_column_right",
         "delete_row", "delete_column", "merge_right", "merge_down"];
    private static readonly double[] BorderWidthsMm = [0.1, 0.12, 0.15, 0.2, 0.25, 0.3, 0.4, 0.5, 0.6, 0.7, 1, 1.5, 2, 3, 4, 5];

    static partial void AddTableTools(List<LocalAgentMcpTool> tools)
    {
        var find = new { type = "string", minLength = 1, maxLength = 500, description = "Exact text in a cell of the reference table." };
        var targetId = new { type = "string", description = "Optional editable id from read_context to disambiguate a match." };
        var occurrence = new { type = "integer", minimum = 1 };
        var scope = new { type = "string", @enum = TableScopes, description = "Reference cell (default), row, column or entire table." };
        var text = new { type = "string", maxLength = 2000, description = "One line of cell text. An empty string clears the paragraph." };
        var coordinate = new { type = "integer", minimum = 1, maximum = ushort.MaxValue, description = "One-based grid coordinate." };
        bool Available(LocalAgentContext c) => c.Scope == "page" && c.AddressedTableEdits;
        bool OtherTargets(LocalAgentContext c) => c.CanSearchDocumentLeaf && (c.DocumentPageCount > 1 || c.Truncated);
        bool InTable(LocalAgentContext c) => Available(c) && (OtherTargets(c) || c.Targets?.Any(t => t.Range?.Anchor.CellPath.Length > 0) == true);
        tools.Add(new("insert_table", "Create a populated table at the document start, end, or after an observed paragraph. When read_context.supportsInsertTableAtCell is true, position after can insert inside a table cell at any supported depth. Pass its targetId alone for an empty cell. Supply cell text row by row. One approval creates the entire table.",
            WriteSchema(new { position = new { type = "string", @enum = new[] { "start", "end", "after" } },
                after = new { type = "string", minLength = 1, maxLength = 500, description = "Exact text from the anchor paragraph. Optional with its targetId." }, targetId, occurrence,
                columns = new { type = "integer", minimum = 1, maximum = 20 },
                cells = new { type = "array", minItems = 1, maxItems = 400, items = text } }, "position", "columns", "cells"), Available, ProposeTableInsertion));
        tools.Add(new("edit_table", "Insert or delete a row or column, or merge cells rightward or downward in the observed table. Use find or an editable cell targetId. For nested tables check read_context.supportsNestedTableGrid. Span includes the reference cell.",
            WriteSchema(new { find, targetId, occurrence, action = new { type = "string", @enum = TableGridActions },
                span = new { type = "integer", minimum = 2, maximum = 20 } }, "action"),
            c => Available(c) && (OtherTargets(c) || c.Targets?.Any(t => t.Range?.Anchor.CellPath.Length is int depth && (depth == 1 || depth > 1 && c.CanEditNestedTableGrid)) == true), ProposeGridEdit));
        tools.Add(new("set_cell_text", "Replace the whole first paragraph at a one-based row and column in the table containing find. For a merged cell, use its top-left grid coordinate.",
            WriteSchema(new { find, targetId, occurrence, row = coordinate, column = coordinate, text }, "find", "row", "column", "text"), InTable, ProposeCellText));
        tools.Add(new("format_cell", "Set the fill and vertical text alignment of the reference cell, its row or column, or the table. Use 'none' to clear the fill.",
            WriteSchema(new { find, targetId, occurrence, scope, backgroundColor = new { type = "string", pattern = "^(#[0-9a-fA-F]{6}|none)$" },
                verticalAlign = new { type = "string", @enum = new[] { "top", "middle", "bottom" } } }, "find"), InTable, ProposeCellFormat));
        tools.Add(new("set_table_border", "Set all four border lines of each cell in the scope. Width snaps to the nearest HWP border thickness.",
            WriteSchema(new { find, targetId, occurrence, scope, style = new { type = "string", @enum = new[] { "solid", "dashed", "dotted", "double", "none" } },
                thicknessMm = new { type = "number", minimum = 0.1, maximum = 5 }, color = new { type = "string", pattern = "^#[0-9a-fA-F]{6}$" } }, "find", "style"), InTable, ProposeTableBorder));
        tools.Add(new("set_cell_size", "Set the absolute width of single-column cells in the reference column and/or height of single-row cells in its row.",
            WriteSchema(new { find, targetId, occurrence, columnWidthMm = new { type = "number", minimum = 5, maximum = 400 },
                rowHeightMm = new { type = "number", minimum = 3, maximum = 400 } }, "find"), InTable, ProposeCellSize));
    }

    private sealed record TableOperation(string Title, object Command, TextSelection At, string Before, TextPosition? EditorStart) : LocalAgentOperation(Title)
    {
        internal override TextSelection PreviewRange(TextSelection target) => At;
        internal override string DisplayBefore(string original) => Before;
        internal override Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context,
            TextSelection range, CancellationToken token) => worker.ApplyAddressedTableCommandAsync(page,
                EditorStart is { } start ? new(start, start) : range, Command, token);
    }

    private static LocalAgentProposal TableProposal(LocalAgentContext ctx, string? id, string label, object command,
        TextSelection at, string before, string after)
    {
        if (after.Length > LocalAgentCli.MaxSelectionLength)
            throw new InvalidDataException("The complete table preview exceeds the review limit. Use fewer cells per proposal.");
        // A document boundary may sit on an inline table. The structural command places the
        // table there directly. Start a new editing session at an actual editable text caret.
        TextPosition? editorStart = id is LocalAgentContext.StartTarget or LocalAgentContext.EndTarget
            ? ctx.Targets?.FirstOrDefault(t => t.Range is not null)?.Range?.Anchor : null;
        return new(ctx.ComputeHash(), after, id) { Operation = new TableOperation(label, command, at, before, editorStart) };
    }

    private static string TableString(JsonElement args, string key) => args.GetProperty(key).GetString()
        ?? throw new InvalidDataException($"Supply {key} as text.");
    private static string? OptionalTableString(JsonElement args, string key) => args.TryGetProperty(key, out _) ? TableString(args, key) : null;
    private static string TableLine(string value)
    {
        if (value.Length > 2000 || value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw new InvalidDataException("Use a single line of up to 2000 characters per cell.");
        return value;
    }
    private static LocalAgentTextTarget TableReference(LocalAgentContext c, JsonElement args)
    {
        var find = TableString(args, "find");
        if (find.Length is < 1 or > 500) throw new InvalidDataException("Use 1..500 characters for find.");
        var reference = ResolveTextTarget(c, args, find, args.TryGetProperty("occurrence", out var n) ? n.GetInt32() : null);
        if (reference.Match.Anchor.CellPath.Length == 0)
            throw new InvalidDataException("The match is in the document body. Name text inside the reference table.");
        return reference;
    }
    private static string TableScope(JsonElement args)
    {
        string scope = OptionalTableString(args, "scope") ?? "cell";
        return TableScopes.Contains(scope) ? scope : throw new InvalidDataException("Invalid cell scope.");
    }
    private static string ScopeLabel(string scope) => scope switch { "row" => "기준 행", "column" => "기준 열", "table" => "표 전체", _ => "기준 셀" };
    private static string HexColor(string value) => value.Length == 7 && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit)
        ? value.ToLowerInvariant() : throw new InvalidDataException("Use a color in #RRGGBB format.");
    private static double? TableNumber(JsonElement args, string key, double min, double max)
    {
        if (!args.TryGetProperty(key, out var value)) return null;
        double n = value.GetDouble();
        if (!double.IsFinite(n) || n < min || n > max) throw new InvalidDataException($"{key} must be between {min} and {max} mm.");
        return n;
    }
    private static string MmLabel(double value) => value.ToString("0.##", CultureInfo.InvariantCulture) + " mm";

    private static LocalAgentProposal ProposeTableInsertion(LocalAgentContext c, JsonElement args)
    {
        string placement = TableString(args, "position");
        int columns = args.GetProperty("columns").GetInt32();
        var data = args.GetProperty("cells");
        if (columns is < 1 or > 20 || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() is < 1 or > 400 || data.GetArrayLength() % columns != 0)
            throw new InvalidDataException("Use 1..20 columns and 1..400 cells in complete rows.");
        string[] cells = data.EnumerateArray().Select(e => TableLine(e.GetString() ?? throw new InvalidDataException("Each cell needs a string."))).ToArray();
        string? id; TextPosition point; string where;
        string? after = OptionalTableString(args, "after");
        if (placement == "after")
        {
            int? match = args.TryGetProperty("occurrence", out var n) ? n.GetInt32() : null;
            if (after is { Length: 0 or > 500 } || after is null &&
                (string.IsNullOrWhiteSpace(OptionalTableString(args, "targetId")) || match is not null))
                throw new InvalidDataException("Supply the observed targetId or 1..500 characters from its paragraph. An occurrence needs after text.");
            var target = ResolveTextTarget(c, args, after, match);
            (id, point) = (target.Id, target.Range.Focus);
            if (!SameTextLeaf(target.Range.Anchor, point)) throw new InvalidDataException("Choose one observed paragraph.");
            if (point.CellPath.Length > 0)
            {
                if (!c.CanInsertTableAtCell) throw new NotSupportedException("This native library cannot insert a table after a cell paragraph. Update the library.");
                placement = "afterCell";
                where = DescribeCellParagraph(point) + " 다음";
            }
            else where = after is null ? $"{point.Section + 1}구역 · {point.Paragraph + 1}번째 본문 문단 다음" : $"「{after}」 문단 다음";
        }
        else
        {
            if (after is not null || args.TryGetProperty("targetId", out _) || args.TryGetProperty("occurrence", out _))
                throw new InvalidDataException("after, targetId and occurrence only apply to placement after.");
            (id, point, where) = placement switch {
                "start" when c.FirstBody is { } first => (LocalAgentContext.StartTarget, first, "문서 처음"),
                "end" when c.LastBody is { } last => (LocalAgentContext.EndTarget, last, "문서 끝"),
                _ => throw new InvalidDataException("Supply a verified document start, end, or an observed paragraph."),
            };
        }
        string preview = string.Join("\n", cells.Chunk(columns).Select(row => string.Join(" | ", row)));
        var command = new { command = "createPopulatedTable", placement, anchor = placement is "after" or "afterCell" ? point : null, columns, cells };
        return TableProposal(c, id, $"표 만들기 · {cells.Length / columns}행 {columns}열", command, new(point, point), where, preview);
    }

    private static LocalAgentProposal ProposeGridEdit(LocalAgentContext c, JsonElement args)
    {
        string? find = OptionalTableString(args, "find");
        if (find is null && (string.IsNullOrWhiteSpace(OptionalTableString(args, "targetId")) || args.TryGetProperty("occurrence", out _)))
            throw new InvalidDataException("Supply text in a cell or an observed editable cell targetId.");
        var r = find is null ? ResolveTextTarget(c, args) : TableReference(c, args);
        int depth = r.Match.Anchor.CellPath.Length;
        if (depth == 0 || depth > 1 && !c.CanEditNestedTableGrid)
            throw new InvalidDataException("Choose a cell supported by this version of the native table editor.");
        string action = TableString(args, "action");
        string label = action switch {
            "insert_row_above" => "위에 행 삽입", "insert_row_below" => "아래에 행 삽입", "insert_column_left" => "왼쪽에 열 삽입",
            "insert_column_right" => "오른쪽에 열 삽입", "delete_row" => "행 삭제", "delete_column" => "열 삭제",
            "merge_right" => "오른쪽 셀 병합", "merge_down" => "아래쪽 셀 병합", _ => throw new InvalidDataException("Unknown table action."),
        };
        object cmd;
        if (action is "merge_right" or "merge_down")
        {
            int span = args.TryGetProperty("span", out var value) ? value.GetInt32() : 2;
            if (span is < 2 or > 20) throw new InvalidDataException("Merge span must be 2..20 cells.");
            cmd = new { command = "editAddressedTable", position = r.Match.Anchor,
                action = new { kind = "merge", direction = action == "merge_right" ? "right" : "down", span } };
            label += $" · {span}칸";
        }
        else
        {
            if (args.TryGetProperty("span", out _)) throw new InvalidDataException("span only applies to a merge.");
            string kind = action switch { "insert_row_above" => "insertRowAbove", "insert_row_below" => "insertRowBelow",
                "insert_column_left" => "insertColumnLeft", "insert_column_right" => "insertColumnRight", "delete_row" => "deleteRow", _ => "deleteColumn" };
            cmd = new { command = "editTableGrid", selection = new TextSelection(r.Match.Anchor,r.Match.Anchor), all = false, action = new { kind } };
        }
        return TableProposal(c, r.Id, label, cmd, r.Match, find ?? r.Text, label);
    }

    private sealed record CellTextOperation(string? ReferenceId, TextPosition Reference, int Row, int Column, string Text,
        TextSelection? Actual = null, string? Original = null, bool Visible = false) : LocalAgentOperation($"{Row + 1}행 {Column + 1}열 셀 내용")
    {
        internal override Func<NativeWorkerDispatcher, PageInfo, LocalAgentContext, JsonElement, CancellationToken, Task<object>>? Prepare =>
            Actual is null ? PrepareCell : null;
        internal override bool CanRebase => Visible;
        internal override bool RechecksRemoteTarget => Actual is not null;
        internal override TextSelection PreviewRange(TextSelection target) => Actual ?? target;
        internal override string DisplayBefore(string original) => Original ?? original;

        // An agent can identify several different cells by the same heading. Give each review
        // the real destination id so pending edits and later approvals remain independent.
        private async Task<object> PrepareCell(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext c, JsonElement args, CancellationToken token)
        {
            (TextSelection range, string before) = await ReadCell(worker, page, token);
            if (before == Text) throw new InvalidDataException("The cell already has this text.");
            if (before.Length > LocalAgentCli.MaxSelectionLength) throw new InvalidDataException("The full original cell text exceeds the review limit.");
            var visible = c.Targets?.FirstOrDefault(t => t.Range is { } other && SameRange(other, range) && c.TextAt(t) == before);
            return new LocalAgentProposal(c.ComputeHash(), Text, visible?.Id ?? ReferenceId)
                { Operation = this with { Actual = range, Original = before, Visible = visible is not null } };
        }

        private static bool SameRange(TextSelection a, TextSelection b) =>
            SameTextLeaf(a.Anchor, b.Anchor) && SameTextLeaf(a.Focus, b.Focus) &&
            a.Anchor.ScalarOffset == b.Anchor.ScalarOffset && a.Focus.ScalarOffset == b.Focus.ScalarOffset &&
            a.Anchor.InlineAffinity == b.Anchor.InlineAffinity && a.Focus.InlineAffinity == b.Focus.InlineAffinity;

        private async Task<(TextSelection Range, string Text)> ReadCell(NativeWorkerDispatcher worker, PageInfo page, CancellationToken token)
        {
            var data = await worker.AgentInspectAsync(page.Target, new { kind = "tableCell", position = Reference, row = Row, column = Column }, token);
            var range = data.GetProperty("selection").Deserialize<TextSelection>(JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("Missing table cell address.");
            return (range, data.GetProperty("text").GetString() ?? throw new InvalidDataException("Missing original cell text."));
        }

        internal override async Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context,
            TextSelection range, CancellationToken token)
        {
            var current = await ReadCell(worker, page, token);
            if (Actual is null || Original != current.Text || !SameRange(Actual, current.Range))
                throw new InvalidOperationException("대상 셀 위치나 내용이 바뀌었습니다. 문서를 다시 읽어 주세요.");
            return await worker.ApplyAddressedTableCommandAsync(page, current.Range, new { command = "editAddressedTable",
                position = Reference, action = new { kind = "setText", row = Row, column = Column, text = Text } }, token);
        }
    }

    private static LocalAgentProposal ProposeCellText(LocalAgentContext c, JsonElement args)
    {
        var r = TableReference(c, args);
        int row = args.GetProperty("row").GetInt32(), column = args.GetProperty("column").GetInt32();
        if (row is < 1 or > ushort.MaxValue || column is < 1 or > ushort.MaxValue) throw new InvalidDataException("Use positive one-based grid coordinates.");
        string text = TableLine(TableString(args, "text"));
        return new(c.ComputeHash(), text, r.Id) { Operation = new CellTextOperation(r.Id, r.Match.Anchor, row - 1, column - 1, text) };
    }

    private static LocalAgentProposal ProposeCellFormat(LocalAgentContext c, JsonElement args)
    {
        var r = TableReference(c, args); var scope = TableScope(args);
        var values = new Dictionary<string,object>(); var labels = new List<string>();
        if (OptionalTableString(args, "backgroundColor") is { } background)
        {
            values["fillType"] = background == "none" ? "none" : "solid";
            if (background != "none") values["fillColor"] = HexColor(background);
            labels.Add(background == "none" ? "배경 없음" : $"배경 {background}");
        }
        if (OptionalTableString(args, "verticalAlign") is { } align)
        {
            (int id, string name) = align switch { "top" => (0, "위"), "middle" => (1, "가운데"), "bottom" => (2, "아래"), _ => throw new InvalidDataException("Unknown vertical alignment.") };
            labels.Add($"세로 정렬 {name}"); values["verticalAlign"] = id;
        }
        if (labels.Count == 0) throw new InvalidDataException("Supply backgroundColor or verticalAlign.");
        return TableProposal(c, r.Id, $"{ScopeLabel(scope)} 서식", new { command = "editAddressedTable", position = r.Match.Anchor,
            action = new { kind = "format", scope, properties = values } }, r.Match, TableString(args, "find"), string.Join(" · ", labels));
    }

    private static LocalAgentProposal ProposeTableBorder(LocalAgentContext c, JsonElement args)
    {
        var r = TableReference(c, args); string scope = TableScope(args), style = TableString(args, "style");
        (int type,string name) = style switch { "none" => (0, "없음"), "solid" => (1, "실선"), "dashed" => (2, "긴 점선"),
            "dotted" => (3, "점선"), "double" => (8, "이중선"), _ => throw new InvalidDataException("Unknown border style.") };
        double thickness = TableNumber(args, "thicknessMm", 0.1, 5) ?? 0.12;
        int width = Enumerable.Range(0, BorderWidthsMm.Length).MinBy(i => Math.Abs(BorderWidthsMm[i] - thickness));
        var color = HexColor(OptionalTableString(args, "color") ?? "#000000");
        var line = new { type, width, color };
        var properties = new { borderLeft = line, borderRight = line, borderTop = line, borderBottom = line };
        return TableProposal(c, r.Id, $"{ScopeLabel(scope)} 테두리", new { command = "editAddressedTable", position = r.Match.Anchor,
            action = new { kind = "format", scope, properties } }, r.Match, TableString(args, "find"),
            type == 0 ? name : $"{name} · {MmLabel(BorderWidthsMm[width])} · {color}");
    }

    private static LocalAgentProposal ProposeCellSize(LocalAgentContext c, JsonElement args)
    {
        var r = TableReference(c, args);
        double? width = TableNumber(args, "columnWidthMm", 5, 400), height = TableNumber(args, "rowHeightMm", 3, 400);
        if (width is null && height is null) throw new InvalidDataException("Supply columnWidthMm or rowHeightMm.");
        int? Units(double? mm) => mm is double value ? checked((int)Math.Round(value * 7200 / 25.4, MidpointRounding.AwayFromZero)) : null;
        var summary = new List<string>();
        if (width is double w) summary.Add($"열 너비 {MmLabel(w)}");
        if (height is double h) summary.Add($"행 높이 {MmLabel(h)}");
        return TableProposal(c, r.Id, "셀 크기", new { command = "editAddressedTable", position = r.Match.Anchor,
            action = new { kind = "setSize", columnWidth = Units(width), rowHeight = Units(height) } }, r.Match, TableString(args, "find"), string.Join(" · ", summary));
    }
}

internal sealed partial class NativeWorkerDispatcher
{
    internal async Task<EditResult> ApplyAddressedTableCommandAsync(PageInfo page, TextSelection observed, object command, CancellationToken token)
    {
        await EnsureAgentEditorAsync(page, observed, token);
        return await Dispatch(ct => AdoptEditOutcome(page.Target, SubmitEditCommand(page.Target, command, ct)), token);
    }
}
