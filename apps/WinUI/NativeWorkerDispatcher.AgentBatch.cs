namespace Rhwp.WinUI;

internal sealed record LocalAgentBatchStep(LocalAgentEdit Edit, LocalAgentContext Context,
    LocalAgentProposal Proposal, TextSelection Range);

internal sealed class LocalAgentBatchPlan
{
    internal LocalAgentBatchStep[] Steps { get; }
    internal TextSelection Seed { get; }
    private LocalAgentBatchPlan(LocalAgentBatchStep[] steps, TextSelection seed) { Steps = steps; Seed = seed; }

    // Structural edits remain individually reviewable; independent text and
    // formatting/cell appearance edits can share one atomic approval.
    internal static bool CanCombine(LocalAgentEdit edit) => edit.Proposal.Operation is not
        (LocalAgentNewTab or LocalAgentPictureChoice or LocalAgentSelectEdit) &&
        (edit.Proposal.Operation is null or AgentWritingOperation || edit.ToolCall?.Name is
            "set_cell_text" or "format_cell" or "set_table_border" or "set_cell_size" or "format_text" or
            "format_paragraph" or "apply_style" or "set_list" or "page_setup" or "set_page_border" or
            "set_columns" or "fill_field" or "set_header_footer");

    internal static LocalAgentBatchPlan Create(LocalAgentContext context, IReadOnlyList<LocalAgentEdit> edits)
    {
        if (context.Source is null || edits.Count is < 1 or > LocalAgentContext.MaxTargets ||
            edits.Distinct(ReferenceEqualityComparer.Instance).Count() != edits.Count ||
            edits.Any(e => e.Proposal.Operation is LocalAgentNewTab or LocalAgentPictureChoice or LocalAgentSelectEdit) ||
            edits.Count > 1 && edits.Any(e => !CanCombine(e)))
            throw new InvalidOperationException("이 변경은 개별 승인으로 처리하세요. 본문·서식·셀 변경은 함께 승인할 수 있습니다.");
        var steps = new List<LocalAgentBatchStep>();
        foreach (var edit in edits)
        {
            if (edit.Status is not (LocalAgentEditStatus.Pending or LocalAgentEditStatus.Applying) ||
                !LocalAgentReview.TryResolve(edit, context, out var proposal) || context.RangeFor(proposal) is not { } range)
                throw new InvalidOperationException("문서 또는 수정안의 대상이 바뀌었습니다. 다시 요청하세요.");
            steps.Add(new(edit, proposal.Remote?.Context ?? context, proposal, range));
        }
        // Later text addresses run first, so changes in paragraph length cannot
        // move the untouched earlier addresses. Non-text formatting runs first.
        var ordered = steps.OrderBy(s => s.Proposal.Operation is null or AgentWritingOperation ? 1 : 0)
            .ThenByDescending(s => (s.Proposal.Operation?.PreviewRange(s.Range) ?? s.Range).Anchor, PositionOrder.Instance).ToArray();
        return new(ordered, steps[0].Range);
    }

    private sealed class PositionOrder : IComparer<TextPosition>
    {
        internal static readonly PositionOrder Instance = new();
        public int Compare(TextPosition? a, TextPosition? b)
        {
            if (a is null || b is null) return a is null ? b is null ? 0 : -1 : 1;
            int value = a.Section.CompareTo(b.Section);
            if (value == 0) value = a.Paragraph.CompareTo(b.Paragraph);
            if (value != 0) return value;
            for (int n = 0; n < Math.Min(a.CellPath.Length, b.CellPath.Length); n++)
            {
                var x = a.CellPath[n]; var y = b.CellPath[n];
                value = x.Control.CompareTo(y.Control);
                if (value == 0) value = x.Cell.CompareTo(y.Cell);
                if (value == 0) value = x.Paragraph.CompareTo(y.Paragraph);
                if (value != 0) return value;
            }
            value = a.CellPath.Length.CompareTo(b.CellPath.Length);
            if (value == 0) value = a.ScalarOffset.CompareTo(b.ScalarOffset);
            return value == 0 ? a.InlineAffinity.CompareTo(b.InlineAffinity) : value;
        }
    }
}

internal sealed class PreparedAgentBatch(NativeWorkerDispatcher worker, PageInfo before, PageInfo after,
    NativeDocumentSnapshotHandle snapshot, TextSelection sourceSelection, LocalAgentEdit[] edits, uint[] affectedPages) : IAsyncDisposable
{
    internal NativeWorkerDispatcher Worker { get; } = worker;
    internal PageInfo Before { get; } = before;
    internal PageInfo After { get; } = after;
    internal uint[] AffectedPages { get; } = affectedPages;
    internal NativeDocumentSnapshotHandle Snapshot { get; } = snapshot;
    internal TextSelection SourceSelection { get; } = sourceSelection;
    internal LocalAgentEdit[] Edits { get; } = edits;
    public async ValueTask DisposeAsync() { Snapshot.Dispose(); await Worker.CloseAsync(); }
}

internal sealed partial class NativeWorkerDispatcher
{
    internal async Task<PageFrame> RenderAgentPageAsync(PageInfo document, uint number, CancellationToken token,
        int maxEdge = 960, RenderRegion? normalizedRegion = null)
    {
        var sheet = await GetPageAsync(document, number, token).ConfigureAwait(false);
        var region = normalizedRegion is { } box
            ? new RenderRegion(box.X * sheet.Width, box.Y * sheet.Height, box.Width * sheet.Width, box.Height * sheet.Height)
            : new RenderRegion(0, 0, sheet.Width, sheet.Height);
        // Render small details at up to the editor's 400% zoom. Leave a pixel
        // for the outward rounding of a crop with a fractional origin.
        double edge = Math.Max(region.Width, region.Height);
        double scale = normalizedRegion is null ? Math.Min(1, maxEdge / edge) : Math.Min(4, (maxEdge - 1) / edge);
        return await RenderAsync(sheet, new(region, scale, scale), token).ConfigureAwait(false);
    }

    internal async Task<PreparedAgentBatch> PrepareAgentBatchAsync(PageInfo source, LocalAgentContext context,
        IReadOnlyList<LocalAgentEdit> edits, CancellationToken token)
    {
        if (context.Source != source.Target || context.FontGeneration != source.FontGeneration)
            throw new InvalidOperationException("문서 또는 글꼴 환경이 바뀌었습니다. 수정안을 다시 요청하세요.");
        var plan = LocalAgentBatchPlan.Create(context, edits);
        using var initial = await CaptureDocumentSnapshotAsync(source, token).ConfigureAwait(false);
        var scratch = new NativeWorkerDispatcher();
        NativeDocumentSnapshotHandle? completed = null;
        try
        {
            PageInfo current = await scratch.OpenDocumentSnapshotAsync(initial, token).ConfigureAwait(false);
            var affectedPages = new SortedSet<uint>();
            foreach (var step in plan.Steps)
            {
                token.ThrowIfCancellationRequested();
                var sourcePage = step.Proposal.Remote?.Page.Page ?? source.Page;
                var range = step.Proposal.Operation?.PreviewRange(step.Range) ?? step.Range;
                sourcePage = await LocateAsync(current.Target, range.Anchor).ConfigureAwait(false) ?? sourcePage;
                sourcePage = Math.Min(sourcePage, current.PageCount - 1);
                affectedPages.Add(sourcePage);
                if (range.Focus != range.Anchor && await LocateAsync(current.Target, range.Focus).ConfigureAwait(false) is { } end)
                    affectedPages.Add(end);
                current = await scratch.GetPageAsync(current, sourcePage, token).ConfigureAwait(false);
                var remapped = step.Context with { Source = current.Target, FontGeneration = current.FontGeneration,
                    DocumentPageCount = current.PageCount,
                    PageNumber = step.Context.Scope == "page" ? current.Page + 1 : step.Context.PageNumber };
                await scratch.RecheckAgentBatchLeafAsync(current, step, token).ConfigureAwait(false);
                EditResult result = step.Proposal.Operation is { } operation
                    ? await operation.ApplyAsync(scratch, current, remapped, step.Range, token).ConfigureAwait(false)
                    : await scratch.WriteAgentTextAsync(current, step.Range, step.Proposal.Replacement, token).ConfigureAwait(false);
                if (await LocateAsync(result.Target, result.Outcome.Selection.Focus).ConfigureAwait(false) is { } changed)
                    affectedPages.Add(changed);
                var info = await scratch.GetDocumentInfoAsync(result.Target, token).ConfigureAwait(false);
                current = await scratch.GetPageAsync(current with { Target = info.Target, FontGeneration = info.FontGeneration,
                    PageCount = info.PageCount }, Math.Min(sourcePage, info.PageCount - 1), token).ConfigureAwait(false);
            }
            async Task<uint?> LocateAsync(DocumentTarget target, TextPosition position)
            {
                try { return (await scratch.CaretAsync(target, position, token).ConfigureAwait(false))?.Page; }
                catch (NativeRequestException error) when (error.Code is "invalidArgument" or "unsupported") { return null; }
            }
            completed = await scratch.CaptureDocumentSnapshotAsync(current, token).ConfigureAwait(false);
            return new(scratch, source, current, completed, plan.Seed, edits.ToArray(), affectedPages.ToArray());
        }
        catch
        {
            completed?.Dispose();
            await scratch.CloseAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task RecheckAgentBatchLeafAsync(PageInfo page, LocalAgentBatchStep step, CancellationToken token)
    {
        // A targeted table operation checks its actual physical cell itself.
        // For ordinary observed leaves, compare their exact original text again
        // inside the fork before a later command can change any content.
        if (step.Proposal.Remote is not null || step.Proposal.TargetId is LocalAgentContext.StartTarget or LocalAgentContext.EndTarget ||
            !LocalAgentDocumentTools.SameTextLeaf(step.Range.Anchor, step.Range.Focus)) return;
        var leaf = await AgentInspectAsync(page.Target, new { kind = "textLeaf", position = step.Range.Anchor }, token).ConfigureAwait(false);
        string text = leaf.GetProperty("text").GetString() ?? throw new InvalidDataException("대상 문단을 다시 읽을 수 없습니다.");
        uint start = Math.Min(step.Range.Anchor.ScalarOffset, step.Range.Focus.ScalarOffset);
        uint end = Math.Max(step.Range.Anchor.ScalarOffset, step.Range.Focus.ScalarOffset);
        string actual = string.Concat(text.EnumerateRunes().Skip(checked((int)start)).Take(checked((int)(end - start))).Select(r => r.ToString()));
        if (actual != step.Edit.Before) throw new InvalidOperationException("앞선 변경으로 대상 내용이 달라져 작업 전체를 적용하지 않았습니다.");
    }
}
