using System.Text;
using System.Text.Json;

namespace Rhwp.WinUI;

// Issued only by the live native search. The model cannot submit a document address,
// a different page or an editable range in JSON.
internal sealed record LocalAgentDocumentTarget(string Id, PageInfo Page, LocalAgentContext Context,
    string Location, string Text, TextSelection Range);

internal static partial class LocalAgentDocumentTools
{
    internal static string DescribeCellParagraph(TextPosition position) =>
        $"{position.Section + 1}구역 · {position.Paragraph + 1}번째 본문 문단 · " +
        string.Join(" → ", position.CellPath.Select(c => $"{c.Control + 1}번째 개체의 {c.Cell + 1}번째 셀 · {c.Paragraph + 1}번째 셀 문단"));

    internal static LocalAgentProposal PrepareAtDocumentMatch(LocalAgentMcpTool tool, LocalAgentContext source, JsonElement args)
    {
        if (source.Scope != "page" || !source.CanSearchDocumentLeaf || tool.Name == "replace_all" ||
            args.TryGetProperty("targetId", out _)) return tool.Propose!(source, args);
        string? addressKey = tool.DocumentMatch ?? (args.TryGetProperty("find", out _) ? "find" :
            args.TryGetProperty("after", out _) ? "after" : null);
        if (addressKey is null || !args.TryGetProperty(addressKey, out var text)) return tool.Propose!(source, args);
        string query = text.GetString() ?? throw new InvalidDataException("Supply exact text from the document.");
        if (Encoding.UTF8.GetByteCount(query) is 0 or > NativeWorkerDispatcher.MaxSearchQueryBytes || query.Any(char.IsControl))
            throw new InvalidDataException("An exact document search needs 1–256 UTF-8 bytes within one paragraph. Use a visible targetId for a longer anchor.");
        int? occurrence = args.TryGetProperty("occurrence", out var n) ? n.GetInt32() : null;
        if (occurrence <= 0) throw new InvalidDataException("occurrence is one-based.");
        return new(source.ComputeHash(), "", LocalAgentContext.StartTarget)
            { Operation = new LocateAgentOperation(tool, query, occurrence) };
    }

    private sealed record LocateAgentOperation(LocalAgentMcpTool Tool, string Query, int? Occurrence)
        : LocalAgentOperation("문서 위치 확인")
    {
        internal override Func<NativeWorkerDispatcher, PageInfo, LocalAgentContext, JsonElement, CancellationToken, Task<object>>? Prepare => Locate;
        internal override Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context,
            TextSelection range, CancellationToken token) => throw new InvalidOperationException("The native document target has not been located.");

        private async Task<object> Locate(NativeWorkerDispatcher worker, PageInfo active, LocalAgentContext source,
            JsonElement args, CancellationToken token)
        {
            if (active.Target != source.Source || active.FontGeneration != source.FontGeneration)
                throw new InvalidOperationException("The document has changed.");
            var result = await worker.SearchAsync(active.Target, Query, caseSensitive: true, token);
            if (result.OmittedContent || result.Truncated && (Occurrence is null || Occurrence > result.Matches.Length))
                throw new InvalidDataException("The document search is incomplete. Narrow the text or specify an observed targetId.");
            if (Occurrence is null && result.Matches.Length > 1)
                throw new InvalidDataException("The text appears more than once in the document. Specify occurrence or an observed targetId.");
            int index = (Occurrence ?? 1) - 1;
            if (index < 0 || index >= result.Matches.Length || !result.Matches[index].Editable)
                throw new InvalidDataException("The requested occurrence is missing or read-only.");
            var match = result.Matches[index].Selection;
            var anchor = match.Anchor;
            var leaf = await worker.AgentInspectAsync(active.Target, new { kind = "textLeaf", position = anchor }, token);
            string value = leaf.GetProperty("text").GetString() ?? throw new InvalidDataException("Missing native paragraph.");
            if (!leaf.GetProperty("editable").GetBoolean() || value.Length > LocalAgentCli.MaxSelectionLength ||
                leaf.GetProperty("length").GetUInt32() != value.EnumerateRunes().Count())
                throw new InvalidDataException("The complete editable paragraph could not be verified.");
            int utf16 = 0;
            uint scalar = 0;
            foreach (var rune in value.EnumerateRunes())
            {
                if (scalar == anchor.ScalarOffset) break;
                scalar++;
                utf16 += rune.Utf16SequenceLength;
            }
            if (scalar != anchor.ScalarOffset || !value.AsSpan(utf16).StartsWith(Query.AsSpan(), StringComparison.Ordinal) ||
                !SameTextLeaf(anchor, match.Focus) || match.Focus.ScalarOffset != anchor.ScalarOffset + Query.EnumerateRunes().Count())
                throw new InvalidDataException("The search and paragraph text differ. Read the document again.");
            var caret = await worker.CaretAsync(active.Target, anchor, token);
            if (caret is null || caret.Page >= active.PageCount) throw new InvalidDataException("Could not locate the page of the observed paragraph.");
            var page = caret.Page == active.Page ? active : await worker.GetPageAsync(active, caret.Page, token);
            uint length = leaf.GetProperty("length").GetUInt32();
            var range = new TextSelection(anchor with { ScalarOffset = 0, InlineAffinity = 0 }, anchor with { ScalarOffset = length, InlineAffinity = 0 });
            string id = AddressId(anchor);
            string where = Location(page, anchor);
            var scoped = source with { Text = value, Truncated = false, PageNumber = page.Page + 1,
                Targets = [new(id, where, 0, value.Length, range)], Caret = null };
            var localArgs = args.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
            var visible = source.Targets?.FirstOrDefault(t => t.Range is { } r && SameTextLeaf(r.Anchor, anchor) && source.TextAt(t) == value);
            bool usesId = JsonSerializer.SerializeToElement(Tool.InputSchema).GetProperty("properties").TryGetProperty("targetId", out _);
            if (visible is not null && page.Page + 1 == source.PageNumber && usesId)
            {
                scoped = source;
                localArgs["targetId"] = JsonSerializer.SerializeToElement(visible.Id);
            }
            localArgs["expectedSha256"] = JsonSerializer.SerializeToElement(scoped.ComputeHash());
            if (Occurrence is not null)
            {
                int localNumber = 1;
                for (int at = 0; at < utf16;)
                {
                    at = value.IndexOf(Query, at, StringComparison.Ordinal);
                    if (at < 0 || at >= utf16) break;
                    at += Query.Length;
                    localNumber++;
                }
                localArgs["occurrence"] = JsonSerializer.SerializeToElement(localNumber);
            }
            var matchedArguments = JsonSerializer.SerializeToElement(localArgs);
            if (!Tool.Available(scoped)) throw new InvalidDataException("This tool is unavailable at the observed document target.");
            var proposal = Tool.Propose!(scoped, matchedArguments);
            if (proposal.Operation?.Prepare is { } prepare)
                proposal = (LocalAgentProposal)await prepare(worker, page, scoped, matchedArguments, token);
            if (proposal.Operation is null || proposal.Operation.Prepare is not null || !scoped.Accepts(proposal) ||
                scoped.RangeFor(proposal) is not { } applicable)
                throw new InvalidDataException("The typed operation did not accept the native paragraph.");
            if (ReferenceEquals(scoped, source)) return proposal;

            // A table action can address a cell other than the matching heading. Distinct
            // independently reviewed cells receive distinct ids and the native preview locates them.
            TextPosition destination = proposal.Operation.PreviewRange(applicable).Anchor;
            id = AddressId(destination);
            PageInfo destinationPage = page;
            if (!SameTextLeaf(destination, anchor) && await worker.CaretAsync(active.Target, destination, token) is { } actual && actual.Page != page.Page)
                destinationPage = await worker.GetPageAsync(active, actual.Page, token);
            return proposal with { ContextSha256 = source.ComputeHash(), TargetId = id,
                Remote = new(id, destinationPage, scoped, Location(destinationPage, destination), value, applicable) };
        }

        private static string AddressId(TextPosition p)
        {
            string cells = string.Join("/", p.CellPath.Select(c => $"{c.Control}.{c.Cell}.{c.Paragraph}"));
            return $"$document/match/{p.Section}/{p.Paragraph}/{cells}/{p.ScalarOffset}";
        }

        private static string Location(PageInfo page, TextPosition position)
        {
            string text = $"{page.Page + 1}쪽 · {position.Section + 1}구역 · {position.Paragraph + 1}번째 문단";
            return position.CellPath.Length == 0 ? text : $"{page.Page + 1}쪽 · {DescribeCellParagraph(position)}";
        }
    }
}
