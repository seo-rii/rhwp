using System.Text;
using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed partial class NativeWorkerDispatcher
{
    private const int MaxAutomationNodes = 512;
    private const int MaxAutomationTextBytes = 512 * 1024;
    private const int MaxAutomationDepth = 8;
    private const int MaxPageBounds = 10_000;
    private bool? accessibilitySnapshots;
    private bool accessibilityCellLayout;
    private bool accessibilityPageSnapshots;

    public Task<DocumentAutomationSnapshot?> GetAutomationDocumentAsync(PageInfo page,
        CancellationToken cancellation) => ReadAutomationAsync(page, pageScoped: false, cancellation);

    public Task<DocumentAutomationSnapshot?> GetAutomationPageAsync(PageInfo page,
        CancellationToken cancellation) => ReadAutomationAsync(page, pageScoped: true, cancellation);

    public async Task<DocumentAutomationSnapshot?> GetAgentPageAsync(PageInfo page, CancellationToken token)
    {
        // The page tree lists painted text runs. Empty cells may have no run at all.
        // A single-page document can use the logical tree directly, including empty cells.
        if (page.PageCount == 1)
            return await ReadAutomationAsync(page, false, token, editRanges: true, geometry: true);

        DocumentAutomationSnapshot? visible = await ReadAutomationAsync(page, true, token, editRanges: true);
        return await ReadAgentPageRangesAsync(page, visible, range =>
            ReadAutomationAsync(page, false, token, editRanges: true, geometry: true, range: range));
    }

    internal sealed record AgentParagraphRange(uint Section, uint StartParagraph, uint EndParagraph);

    internal static async Task<DocumentAutomationSnapshot> ReadAgentPageRangesAsync(PageInfo page,
        DocumentAutomationSnapshot? visible, Func<AgentParagraphRange?, Task<DocumentAutomationSnapshot?>> readLogical)
    {
        var paragraphs = new Dictionary<string, DocumentAutomationParagraph>(StringComparer.Ordinal);
        if (visible is not null)
            foreach (var node in visible.Paragraphs)
                paragraphs[node.Key] = node with { Range = null };

        var sections = visible?.Paragraphs.Select(node => node.Address).OfType<TextPosition>()
            .GroupBy(start => start.Section).ToArray();
        bool truncated = visible?.Truncated ?? false;
        if (sections is { Length: > 0 })
        {
            foreach (var section in sections)
                Include(await readLogical(new(section.Key, section.Min(p => p.Paragraph),
                    checked(section.Max(p => p.Paragraph) + 1))));

            // A trailing empty table has no TextRun. Probe just its possible owner,
            // separately so that its cells do not take the visible runs' geometry budget.
            var last = sections.MaxBy(group => group.Key)!;
            uint next = checked(last.Max(p => p.Paragraph) + 1);
            if (next < uint.MaxValue && paragraphs.Count < LocalAgentContext.MaxTargets)
            {
                var trailing = new AgentParagraphRange(last.Key, next, next + 1);
                try
                {
                    Include(await readLogical(trailing), trailing);
                }
                catch (NativeRequestException error) when (error.IsAccessibilityRangeOutsideSection)
                {
                    // The last painted paragraph already ends its section.
                }
            }
        }
        else
            Include(await readLogical(null));

        return new DocumentAutomationSnapshot(paragraphs.Values.ToArray(), truncated);

        void Include(DocumentAutomationSnapshot? logical, AgentParagraphRange? trailing = null)
        {
            truncated |= logical is null || logical.Truncated;
            if (logical is null)
                return;
            foreach (var node in logical.Paragraphs)
            {
                if (node.StartPage != page.Page || node.EndPage != page.Page)
                    continue;
                if (trailing is not null)
                {
                    if (node.Address is not { } address || address.Section != trailing.Section ||
                        address.Paragraph != trailing.StartParagraph || node.CellPath.Count == 0 ||
                        node.Text.Length != 0 || node.Range is null || paragraphs.ContainsKey(node.Key))
                        continue;
                    if (paragraphs.Count == LocalAgentContext.MaxTargets)
                    {
                        truncated = true;
                        break;
                    }
                }
                paragraphs[node.Key] = node;
            }
        }
    }

    internal async Task<EditResult> ApplyAgentPageEditAsync(PageInfo page, LocalAgentContext context,
        LocalAgentProposal proposal, CancellationToken token)
    {
        if (context.Scope != "page" || page.Target != context.Source || page.Page + 1 != context.PageNumber ||
            page.FontGeneration != context.FontGeneration ||
            !context.Accepts(proposal) ||
            context.Targets?.SingleOrDefault(t => t.Id == proposal.TargetId)?.Range is not { } range)
            throw new InvalidOperationException("문서 또는 쪽이 바뀌어 제안을 적용할 수 없습니다.");

        NativeDocumentInfo info = await GetDocumentInfoAsync(page.Target, token);
        if (info.FontGeneration != context.FontGeneration)
            throw new InvalidOperationException("쪽 배치가 바뀌어 제안을 적용할 수 없습니다.");
        if (info.CompositionId is not null)
            throw new InvalidOperationException("입력 조합이 끝난 후 다시 시도하세요.");
        if (!info.Editing)
            await BeginEditAsync(page.Target, new TextSelection(range.Anchor, range.Anchor), token);
        return await ApplyEdit(page.Target,
            new { op = "replaceRange", target = page.Target, selection = range, text = proposal.Replacement }, token);
    }

    private Task<DocumentAutomationSnapshot?> ReadAutomationAsync(PageInfo page, bool pageScoped,
        CancellationToken cancellation, bool editRanges = false, bool geometry = false, AgentParagraphRange? range = null) =>
        Dispatch<DocumentAutomationSnapshot?>(token =>
    {
        if (accessibilitySnapshots is null)
        {
            using JsonDocument capabilities = ReadSuccess(RhwpNative.SessionCapabilities());
            accessibilitySnapshots = HasCapability(capabilities.RootElement, "accessibilitySnapshots");
            accessibilityCellLayout = HasCapability(capabilities.RootElement, "accessibilityCellLayout");
            accessibilityPageSnapshots = HasCapability(capabilities.RootElement, "accessibilityPageSnapshots");
        }

        if (accessibilitySnapshots != true || (pageScoped && !accessibilityPageSnapshots))
            return null;

        var request = new Dictionary<string, object>
        {
            ["includeCellLayout"] = accessibilityCellLayout,
            ["maxNodes"] = MaxAutomationNodes,
            ["maxTextBytes"] = MaxAutomationTextBytes,
            ["maxDepth"] = MaxAutomationDepth,
        };
        if (pageScoped)
            request["page"] = page.Page;
        if (geometry)
            request["geometry"] = true;
        if (range is not null)
            request["range"] = range;

        JsonElement reply = Submit(EnsureWorker(), new
        {
            op = "accessibility", target = page.Target, request,
        }, token);

        return ReadAutomationDocument(reply, page, pageScoped ? page.Page : null, editRanges);
    }, cancellation);

    private static bool HasCapability(JsonElement report, string name) =>
        report.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;

    internal static DocumentAutomationSnapshot ReadAutomationDocument(JsonElement reply, PageInfo page,
        uint? expectedPage, bool editRanges = false)
    {
        if (reply.GetProperty("kind").GetString() != "accessibility" ||
            Read<DocumentTarget>(reply.GetProperty("target")) != page.Target)
            throw new InvalidDataException("Native 접근성 응답의 문서가 바뀌었습니다.");

        AutomationData snapshot = Read<AutomationData>(reply.GetProperty("snapshot"));
        if (snapshot.Revision != page.Target.Revision || snapshot.FontGeneration != page.FontGeneration ||
            snapshot.Page != expectedPage ||
            snapshot.Scope != "bodyAndTableCellText" || snapshot.Nodes is not { Length: <= MaxAutomationNodes })
            throw new InvalidDataException("Native 접근성 응답의 범위가 올바르지 않습니다.");

        var paragraphs = new List<DocumentAutomationParagraph>(snapshot.Nodes.Length);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        int textBytes = 0;
        int boundsCount = 0;
        foreach (AutomationNode node in snapshot.Nodes)
        {
            if (node.Start?.CellPath is not { Length: <= MaxAutomationDepth } path ||
                node.Text is null || string.IsNullOrEmpty(node.Key) || !keys.Add(node.Key) ||
                node.Role != (path.Length == 0 ? "bodyParagraph" : "tableCellParagraph"))
                throw new InvalidDataException("Native 접근성 문단의 주소가 올바르지 않습니다.");

            textBytes += Encoding.UTF8.GetByteCount(node.Text);
            if (textBytes > MaxAutomationTextBytes)
                throw new InvalidDataException("Native 접근성 텍스트 한도를 초과했습니다.");

            var cells = new DocumentAutomationCell[path.Length];
            string container = FormattableString.Invariant($"s{node.Start.Section}/p{node.Start.Paragraph}");
            for (int depth = 0; depth < cells.Length; depth++)
            {
                CellPathEntry entry = path[depth];
                string tableKey = FormattableString.Invariant($"{container}/t{entry.Control}");
                string cellKey = FormattableString.Invariant($"{tableKey}/c{entry.Cell}");
                GridCellData? grid = depth == cells.Length - 1 && node.CellLayout is { IsValid: true }
                    ? node.CellLayout : null;

                cells[depth] = new DocumentAutomationCell(tableKey, cellKey, grid?.Row, grid?.Column,
                    grid?.RowSpan, grid?.ColumnSpan, grid?.RowCount, grid?.ColumnCount);
                container = FormattableString.Invariant($"{cellKey}/p{entry.Paragraph}");
            }

            CaretBounds[] bounds = node.PageBounds ?? [];
            if (bounds.Length > MaxPageBounds - boundsCount || bounds.Any(bound =>
                !double.IsFinite(bound.X) || !double.IsFinite(bound.Y) || !double.IsFinite(bound.Width) ||
                !double.IsFinite(bound.Height) || bound.Width <= 0 || bound.Height <= 0))
                throw new InvalidDataException("Native 접근성 위치가 올바르지 않습니다.");
            boundsCount += bounds.Length;
            TextPosition? end = editRanges && node.End.ValueKind == JsonValueKind.Object ?
                Read<TextPosition>(node.End) : null;
            // Logical paragraphs can wrap only an inline table. Such an empty text span has
            // valid structural endpoints, but the scalar editor cannot begin an edit there.
            bool editable = expectedPage is null && node.TextComplete && node.Geometry is
                { Status: "complete", StartCaret: { } first, EndCaret: { } last } &&
                ValidPageCaret(first) && ValidPageCaret(last) &&
                end?.CellPath is not null && end.Section == node.Start.Section &&
                end.Paragraph == node.Start.Paragraph && end.CellPath.SequenceEqual(path) &&
                node.Start.ScalarOffset == 0 && end.ScalarOffset == node.Text.EnumerateRunes().Count();
            paragraphs.Add(new DocumentAutomationParagraph(node.Key, node.Text, node.TextComplete, cells, bounds)
            {
                Address = editRanges ? node.Start : null,
                Range = editable ? new TextSelection(node.Start, end!) : null,
                StartPage = node.Geometry?.StartCaret?.Page, EndPage = node.Geometry?.EndCaret?.Page,
            });
        }

        return new DocumentAutomationSnapshot(paragraphs, snapshot.Truncated || !snapshot.Complete);

        bool ValidPageCaret(PageCaret caret) => caret.Page == page.Page && double.IsFinite(caret.X) &&
            double.IsFinite(caret.Y) && double.IsFinite(caret.Height) && caret.Height > 0;
    }

    private sealed record AutomationData(ulong Revision, ulong FontGeneration, string Scope, uint? Page,
        AutomationNode[] Nodes, bool Complete, bool Truncated);

    private sealed record AutomationNode(string Key, string Role, TextPosition Start, string Text,
        bool TextComplete, GridCellData? CellLayout, CaretBounds[]? PageBounds, JsonElement End,
        NodeGeometry? Geometry);

    private sealed record NodeGeometry(string? Status, PageCaret? StartCaret, PageCaret? EndCaret);

    private sealed record GridCellData(int Row, int Column, int RowSpan, int ColumnSpan,
        int RowCount, int ColumnCount)
    {
        public bool IsValid => Row >= 0 && Row < RowCount && RowSpan > 0 && RowSpan <= RowCount - Row &&
                               Column >= 0 && Column < ColumnCount && ColumnSpan > 0 &&
                               ColumnSpan <= ColumnCount - Column;
    }
}
