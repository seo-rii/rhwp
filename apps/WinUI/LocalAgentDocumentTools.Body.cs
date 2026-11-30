using System.Text;
using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed record AgentWritingOperation(string Title, TextSelection At, string Text, string Before) : LocalAgentOperation(Title)
{
    internal override TextSelection PreviewRange(TextSelection target) => At;
    internal override string DisplayBefore(string original) => Before;
    internal override string DisplayAfter(string replacement) => Title == "문단 나누기" ? "(새 문단)" : base.DisplayAfter(replacement);
    internal override Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page,
        LocalAgentContext context, TextSelection range, CancellationToken token) => worker.WriteAgentTextAsync(page, At, Text, token);
}

internal sealed record AgentBodyParagraphs(string Position, TextPosition Anchor, string[] Paragraphs, string? Style, bool ScalarPreview)
    : LocalAgentOperation(Style is null ? "새 본문 문단 추가" : $"새 본문 문단 추가 · {Style}")
{
    internal override string DisplayBefore(string original) => "";
    internal override string DisplayAfter(string replacement) => string.Join('\n', Paragraphs.Select(p => p.Length == 0 ? "(빈 문단)" : p));
    internal override string? EmptyPreviewHint => Position switch { "start" => "승인하면 문서 처음에 새 본문 문단이 생깁니다.",
        "end" => "승인하면 문서 끝에 새 본문 문단이 생깁니다.", _ => "승인하면 지정한 문단 다음에 새 본문 문단이 생깁니다." };
    internal override string? DisplayLocation => Position switch { "start" => "문서 처음 · 새 본문 문단",
        "end" => "문서 끝 · 새 본문 문단", _ => null };
    internal override IReadOnlyList<TextSelection> PreviewRanges(TextSelection target) => ScalarPreview ? [new(Anchor, Anchor)] : [];
    internal override TextSelection PreviewRange(TextSelection target) => new(Anchor, Anchor);
    internal override Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context,
        TextSelection range, CancellationToken token) =>
        worker.InsertAgentBodyParagraphsAsync(page, context, Position, Anchor, Paragraphs, Style, token);
}

internal sealed record AgentCellParagraphs(TextPosition Anchor, string[] Paragraphs, string? Style, string? SelectedLocation)
    : LocalAgentOperation(Style is null ? "이 셀 문단 뒤에 새 문단 추가" : $"이 셀 문단 뒤에 새 문단 추가 · {Style}")
{
    internal override string DisplayBefore(string original) => "";
    internal override string DisplayAfter(string replacement) => string.Join('\n', Paragraphs.Select(p => p.Length == 0 ? "(빈 문단)" : p));
    internal override string? DisplayLocation => SelectedLocation;
    internal override string EmptyPreviewHint => $"승인하면 이 셀의 {Anchor.CellPath[^1].Paragraph + 1}번째 문단 바로 뒤에 새 문단이 생깁니다.";
    internal override TextSelection PreviewRange(TextSelection target) => new(Anchor, Anchor);
    internal override Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context,
        TextSelection range, CancellationToken token) => worker.InsertAgentCellParagraphsAsync(page, Anchor, Paragraphs, Style, token);
}

internal sealed record AgentDeleteParagraph : LocalAgentOperation
{
    internal AgentDeleteParagraph() : base("문단 삭제 · 문서 개체 보존") { }
    internal override string DisplayAfter(string replacement) => "(문단 삭제)";
    internal override Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context,
        TextSelection range, CancellationToken token) => worker.DeleteAgentParagraphAsync(page, range, token);
}

internal sealed record AgentReplaceAll(string Find, string Replacement, bool CaseSensitive, DocumentSearchResult? Search)
    : LocalAgentOperation(Search is null ? "모두 바꾸기" : $"문서 전체에서 {Search.Matches.Length}곳 바꾸기")
{
    internal override string? DisplayLocation => "문서 전체";
    internal override string DisplayBefore(string original) => Find;
    internal override IReadOnlyList<TextSelection> PreviewRanges(TextSelection target) =>
        Search?.Matches.Select(m => m.Selection).ToArray() ?? [];
    internal override Func<NativeWorkerDispatcher, PageInfo, LocalAgentContext, JsonElement, CancellationToken, Task<object>>? Prepare =>
        Search is null ? PlanAsync : null;

    private async Task<object> PlanAsync(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context,
        JsonElement args, CancellationToken token)
    {
        var found = await worker.SearchAsync(page.Target, Find, CaseSensitive, token);
        if (found.Truncated || found.OmittedContent || found.Matches.Length == 0 || found.Matches.Any(m => !m.Editable))
            throw new InvalidDataException("The native editor must be able to verify every match. Narrow the query or use replace_text on one place.");
        return new LocalAgentProposal(context.ComputeHash(), Replacement, LocalAgentContext.StartTarget)
            { Operation = new AgentReplaceAll(Find, Replacement, CaseSensitive, found) };
    }

    internal override async Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context,
        TextSelection range, CancellationToken token)
    {
        if (Search?.Target != page.Target) throw new InvalidOperationException("다시 검색해 주세요.");
        await worker.EnsureAgentEditorAsync(page, Search.Matches[0].Selection, token);
        var result = await worker.ReplaceAllMatchesAsync(page.Target, Find, CaseSensitive, Replacement, token);
        return result.Edit;
    }
}

internal static partial class LocalAgentDocumentTools
{
    static partial void AddBodyTools(List<LocalAgentMcpTool> tools)
    {
        var id = new { type = "string", description = "Editable id from read_context; omit to use the observed caret or selection." };
        var offset = new { type = "integer", minimum = 0, description = "Unicode scalar offset within that target." };
        var text = new { type = "string", maxLength = LocalAgentCli.MaxSelectionLength };
        var occurrence = new { type = "integer", minimum = 1 };
        var at = new { type = "string", @enum = new[] { "start", "end", "after" } };
        bool Writable(LocalAgentContext c) => c.CanPropose;
        tools.Add(new("insert_text", "Type text at the active caret (including a blank document), replace the selected text, or insert at an explicit target and scalar offset. Newlines create paragraphs in body text and supported table cells. If a form has no active caret or target, propose new body paragraphs at the document end.",
            WriteSchema(new { text, targetId = id, offset }, "text"), Writable, (c, a) => Insert(c, a, split: false)));
        tools.Add(new("split_paragraph", "Split the current body or table-cell paragraph at the observed caret or target offset. One approval and one undo.",
            WriteSchema(new { targetId = id, offset }), Writable, (c, a) => Insert(c, a, split: true)));
        tools.Add(new("replace_text", "Replace an exact observed match in body or cell text, preserving surrounding content. Supply occurrence when several matches exist. Empty replacement deletes the match.",
            WriteSchema(new { find = text, replace = text, occurrence, targetId = id }, "find", "replace"), Writable, (c, a) =>
            {
                string find = String(a, "find"), next = BodyText(String(a, "replace"), multiline: false);
                if (next == find) throw new InvalidDataException("The replacement is identical.");
                var target = ResolveTextTarget(c, a, find, a.TryGetProperty("occurrence", out var n) ? n.GetInt32() : null);
                return Proposal(c, target.Id, "텍스트 바꾸기", target.Match, next, find);
            }));
        tools.Add(new("delete_paragraph", "Delete a plain body paragraph. Section and column definitions are preserved when clearing text. Paragraphs holding protected objects and the last paragraph of a section are protected.",
            WriteSchema(new { find = text, occurrence, targetId = id }, "find"), c => c.Scope == "page" && c.CanDeleteBodyParagraph,
            (c, a) =>
            {
                var target = ResolveTextTarget(c, a, String(a, "find"), a.TryGetProperty("occurrence", out var n) ? n.GetInt32() : null);
                if (target.Range.Anchor.CellPath.Length != 0) throw new InvalidDataException("Choose a body paragraph.");
                return new(c.ComputeHash(), "", target.Id) { Operation = new AgentDeleteParagraph() };
            }));
        tools.Add(new("replace_all", "Find every editable occurrence in the document, including table text; show the verified match count before approving a single undoable edit.",
            WriteSchema(new { find = text, replace = text, caseSensitive = new { type = "boolean" } }, "find", "replace"),
            c => c.Scope == "page" && c.FirstBody is not null && c.CanReplaceAll, (c, a) =>
            {
                string find = BodyText(String(a, "find"), false), replacement = BodyText(String(a, "replace"), false);
                if (find.Length == 0 || find == replacement || Encoding.UTF8.GetByteCount(find) > NativeWorkerDispatcher.MaxSearchQueryBytes)
                    throw new InvalidDataException("Supply a distinct searchable term and replacement.");
                bool exact = !a.TryGetProperty("caseSensitive", out var flag) || flag.GetBoolean();
                if (!exact && string.Equals(find, replacement, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Use a case-sensitive search to change only letter case.");
                return new(c.ComputeHash(), replacement, LocalAgentContext.StartTarget) { Operation = new AgentReplaceAll(find, replacement, exact, null) };
            }));
        tools.Add(new("insert_paragraphs", "Write consecutive paragraphs in one edit. Use start or end for the document boundary, or after with exact text and an optional one-based occurrence or targetId. In a table or nested table, after adds paragraphs directly after the addressed cell paragraph. With a single selected cell paragraph, after can use the selection itself. Omit style to inherit adjacent formatting, or supply a named paragraph style for body text and for cells when read_context.supportsStyledCellParagraphs is true. An empty item creates a blank paragraph.",
            WriteSchema(new { position = at, after = text, occurrence, targetId = id, style = new { type = "string", minLength = 1, maxLength = 100 }, paragraphs = new { type = "array", minItems = 1,
                maxItems = 128, items = text } }, "position", "paragraphs"), c => c.CanPropose && (c.Scope == "page" ||
                    c.CanInsertCellParagraphs && c.SelectedRange is { Anchor.CellPath.Length: > 0 } selected && SameTextLeaf(selected.Anchor, selected.Focus)), InsertParagraphs));
    }

    private static LocalAgentProposal Insert(LocalAgentContext context, JsonElement args, bool split)
    {
        string text = split ? "\n" : BodyText(String(args, "text"), multiline: true);
        if (context.Scope == "page" && context.Caret is null && !args.TryGetProperty("targetId", out _) &&
            !args.TryGetProperty("offset", out _) && context.Targets?.Where(t => t.Range is not null).ToArray() is { } editable &&
            editable is not [{ Range.Anchor.CellPath.Length: 0 }])
        {
            if (split || !context.CanInsertBodyParagraphs || context.LastBody is not { } end)
                throw new InvalidDataException("The document has no active text caret. Choose an editable targetId or insert paragraphs at the end.");
            if (text.Length == 0) throw new InvalidDataException("Supply text to insert.");
            return NewBody(context, LocalAgentContext.EndTarget, "end", end, text.Split('\n'), null);
        }
        var target = ResolveTextTarget(context, args);
        TextSelection range;
        string before = "";
        if (args.TryGetProperty("offset", out var relative))
        {
            if (!SameTextLeaf(target.Range.Anchor, target.Range.Focus)) throw new InvalidDataException("Offset requires a single paragraph.");
            uint offset = relative.GetUInt32();
            if (offset > target.Text.EnumerateRunes().Count()) throw new InvalidDataException("Offset exceeds the observed paragraph.");
            var p = AtRangeScalar(target.Range, checked(Math.Min(target.Range.Anchor.ScalarOffset, target.Range.Focus.ScalarOffset) + offset));
            range = new(p, p);
        }
        else if (context.Scope == "selection")
        {
            range = target.Range;
            before = target.Text;
        }
        else
        {
            var p = context.Caret is { } caret && ContainsCaret(target.Range, caret) ? caret : target.Range.Focus;
            range = new(p, p);
        }
        if (text.Length == 0 || text == before)
            throw new InvalidDataException("Supply text that changes the observed content.");
        return Proposal(context, target.Id, split ? "문단 나누기" : "글 입력", range, text, before);
    }

    private static LocalAgentProposal InsertParagraphs(LocalAgentContext context, JsonElement args)
    {
        if (args.GetProperty("paragraphs") is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() is < 1 or > 128)
            throw new InvalidDataException("Supply 1 to 128 paragraphs.");
        string[] paragraphs = list.EnumerateArray().Select(item =>
            BodyText(item.GetString() ?? throw new InvalidDataException("Each paragraph must be text."), multiline: false)).ToArray();
        string content = string.Join('\n', paragraphs);
        if (content.Length > LocalAgentCli.MaxSelectionLength) throw new InvalidDataException("The added paragraphs exceed the document tool limit.");
        string? style = args.TryGetProperty("style", out var named) ? named.GetString() : null;
        if (style is not null && (string.IsNullOrWhiteSpace(style) || style.Length > 100 || style.Any(char.IsControl)))
            throw new InvalidDataException("Supply a paragraph style name of at most 100 characters.");
        string placement = String(args, "position");
        string? id;
        TextPosition point;
        if (placement == "after")
        {
            string? find = args.TryGetProperty("after", out var after) ? after.GetString() : null;
            if (find is null && ((!args.TryGetProperty("targetId", out _) && context.Scope != "selection") || args.TryGetProperty("occurrence", out _)))
                throw new InvalidDataException("Supply after text or a targetId. An occurrence requires after text.");
            var target = ResolveTextTarget(context, args, find, args.TryGetProperty("occurrence", out var n) ? n.GetInt32() : null);
            id = target.Id;
            point = target.Range.Focus;
            if (point.CellPath.Length != 0 && context.CanInsertCellParagraphs)
            {
                if (!SameTextLeaf(target.Range.Anchor, point)) throw new InvalidDataException("Choose a single table-cell paragraph.");
                string? where = context.Scope == "selection" ? DescribeCellParagraph(point) : null;
                return new(context.ComputeHash(), content, id) { Operation = new AgentCellParagraphs(point, paragraphs, style, where) };
            }
            if (point.CellPath.Length == 0 && context.CanInsertBodyParagraphs)
                return NewBody(context, id, placement, point, paragraphs, style);
            content = "\n" + content;
        }
        else
        {
            if (context.Scope != "page") throw new InvalidDataException("A selected cell paragraph supports position after only.");
            if (args.TryGetProperty("after", out _) || args.TryGetProperty("targetId", out _) || args.TryGetProperty("occurrence", out _))
                throw new InvalidDataException("after, occurrence and targetId apply only to position after.");
            (id, point) = placement switch
            {
                "start" when context.FirstBody is { } first => (LocalAgentContext.StartTarget, first),
                "end" when context.LastBody is { } last => (LocalAgentContext.EndTarget, last),
                "start" or "end" => throw new NotSupportedException("This library could not verify the document boundary. Use a visible paragraph or update the native library."),
                _ => throw new InvalidDataException("Use position start, end or after."),
            };
            if (context.CanInsertBodyParagraphs)
                return NewBody(context, id, placement, point, paragraphs, style);
            bool soleEmpty = context.FirstBody is { } begin && context.LastBody is { } end && SameTextLeaf(begin, end) && end.ScalarOffset == 0 && end.InlineAffinity == 0;
            // At the end an already empty trailing paragraph can be filled directly.
            if (placement == "start" && !soleEmpty) content += "\n";
            if (placement == "end" && (point.ScalarOffset > 0 || point.InlineAffinity > 0)) content = "\n" + content;
            if (content.Length == 0) content = "\n";
        }
        if (style is not null) throw new NotSupportedException(point.CellPath.Length == 0
            ? "Update the native library to assign a style to new body paragraphs."
            : "Update the native library to assign a style to new table-cell paragraphs. Omit style to inherit adjacent formatting.");
        return Proposal(context, id, "새 문단 추가", new(point, point), content, "");
    }

    private static LocalAgentProposal NewBody(LocalAgentContext context, string? id, string position, TextPosition at, string[] paragraphs, string? style)
    {
        string content = string.Join('\n', paragraphs);
        if (paragraphs.Length is < 1 or > 128 || content.Length > LocalAgentCli.MaxSelectionLength)
            throw new InvalidDataException("The added paragraphs exceed the document tool limit.");
        bool visibleCaret = context.Targets?.Any(t => t.Range is { } r && ContainsCaret(r, at)) == true;
        return new(context.ComputeHash(), content, id) { Operation = new AgentBodyParagraphs(position, at, paragraphs, style, visibleCaret) };
    }

    private static LocalAgentProposal Proposal(LocalAgentContext c, string? id, string title, TextSelection range, string text, string before)
    {
        if (text.Length > LocalAgentCli.MaxSelectionLength || text.Count(ch => ch == '\n') >= 256)
            throw new InvalidDataException("The proposed text exceeds the document tool limit.");
        if (text.Contains('\n') && (range.Anchor.CellPath.Length != 0 || range.Focus.CellPath.Length != 0) &&
            (!c.CanWriteCellParagraphs || !SameTextLeaf(range.Anchor, range.Focus)))
            throw new InvalidDataException("Multiple paragraphs in a table require a supported native library and a single editable cell paragraph.");
        return new(c.ComputeHash(), text, id) { Operation = new AgentWritingOperation(title, range, text, before) };
    }

    private static string BodyText(string value, bool multiline)
    {
        string text = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (text.Length > LocalAgentCli.MaxSelectionLength || text.Any(ch => char.IsControl(ch) && !(multiline && ch == '\n')))
            throw new InvalidDataException("Text contains unsupported control characters or exceeds the length limit.");
        return text;
    }

    private static string String(JsonElement args, string name) => args.GetProperty(name).GetString()
        ?? throw new InvalidDataException($"Supply {name} as text.");
}
