namespace Rhwp.WinUI;

internal sealed record AgentPreviewGeometry(SelectionRectangle[] Marks, SelectionRectangle? Cell = null)
{
    internal static readonly AgentPreviewGeometry Empty = new([]);
}

internal sealed partial class NativeWorkerDispatcher
{
    // These are geometry queries. Reading a proposed change must never start an
    // edit session, move the current selection, or add an item to undo history.
    internal async Task<AgentPreviewGeometry> ReadAgentPreviewAsync(PageInfo page, LocalAgentReview review,
        LocalAgentEdit edit, CancellationToken token)
    {
        var context = review.Context;
        if (edit.Status != LocalAgentEditStatus.Pending || context.Source != page.Target ||
            context.FontGeneration != page.FontGeneration ||
            (context.PageNumber is uint sheet && sheet != page.Page + 1 && edit.Proposal.Remote is null &&
                edit.Proposal.TargetId is not (LocalAgentContext.StartTarget or LocalAgentContext.EndTarget)) ||
            !LocalAgentReview.TryResolve(edit, context, out var proposal))
            return AgentPreviewGeometry.Empty;
        if (context.RangeFor(proposal) is not { } captured) return AgentPreviewGeometry.Empty;
        page = proposal.Remote?.Page ?? page;
        IReadOnlyList<TextSelection> ranges = proposal.Operation?.PreviewRanges(captured) ?? [captured];
        if (ranges.Count == 1) return await Locate(ranges[0]);
        var all = new List<SelectionRectangle>();
        foreach (var item in ranges)
        {
            token.ThrowIfCancellationRequested();
            all.AddRange((await Locate(item)).Marks);
        }
        return new(all.ToArray());

        async Task<AgentPreviewGeometry> Locate(TextSelection range)
        {
            var a = range.Anchor;
            var b = range.Focus;
            bool sameParagraph = a.Section == b.Section && a.Paragraph == b.Paragraph && a.CellPath.SequenceEqual(b.CellPath);
            bool empty = sameParagraph && a.ScalarOffset == b.ScalarOffset && a.InlineAffinity == b.InlineAffinity;
            SelectionRectangle[] marks = [];
            if (!empty)
            {
                try { marks = await GetSelectionRectanglesAsync(page, range, token).ConfigureAwait(false); }
                catch (NativeRequestException ex) when (ex.Code is "invalidArgument" or "unsupported" or "featureDisabled") { }
            }
            SelectionRectangle? cell = null;
            if (sameParagraph && a.CellPath.Length > 0)
            {
                try
                {
                    var selected = await SelectTableCellsAsync(page, token, anchor: a, focus: a).ConfigureAwait(false);
                    if (selected is { SelectedCellCount: 1, Bounds.Length: > 0 })
                        cell = new(page.Page, selected.Bounds[0]);
                }
                catch (NativeRequestException ex) when (ex.Code is "invalidArgument" or "unsupported" or "featureDisabled") { }
            }
            if (empty && proposal.Operation is AgentCellParagraphs)
            {
                // A selection may end halfway through a cell paragraph. Mark its real insertion
                // edge in the editor without disclosing the rest of the paragraph to the agent.
                try
                {
                    var edge = a;
                    if (context.Scope == "selection")
                    {
                        var leaf = await AgentInspectAsync(page.Target, new { kind = "textLeaf", position = a }, token).ConfigureAwait(false);
                        edge = a with { ScalarOffset = leaf.GetProperty("length").GetUInt32(), InlineAffinity = 0 };
                    }
                    if (await CaretAsync(page.Target, edge, token).ConfigureAwait(false) is { } at && at.Page < page.PageCount)
                    {
                        marks = [new(at.Page, new(at.X, at.Y, 2, at.Height))];
                        if (at.CellBounds is { } bounds) cell = new(at.Page, bounds);
                    }
                }
                catch (NativeRequestException ex) when (ex.Code is "invalidArgument" or "unsupported" or "featureDisabled") { }
            }
            else if (empty && cell is null)
            {
                var caret = await CaretAsync(page.Target, a, token).ConfigureAwait(false);
                if (caret is not null && caret.Page < page.PageCount)
                {
                    if (a.CellPath.Length > 0 && caret.CellBounds is { } bounds)
                        cell = new(caret.Page, bounds);
                    else
                        marks = [new(caret.Page, new(caret.X, caret.Y, 2, caret.Height))];
                }
            }
            if (marks.Length == 0 && cell is not null) marks = [cell];
            return new(marks, cell);
        }
    }
}
