namespace Rhwp.WinUI;

internal sealed record LocalAgentToolCall(int Id, string Name);
internal readonly record struct LocalAgentTextPart(string Message, int Block, string Text, bool Append);

internal enum LocalAgentEditStatus { Pending, Applying, Applied, Rejected, Stale }

internal sealed record LocalAgentEdit(int Id, LocalAgentContext Original, LocalAgentProposal Proposal)
{
    internal LocalAgentToolCall? ToolCall { get; init; }
    internal LocalAgentEditStatus Status { get; set; }
    internal string? Failure { get; set; }
    internal LocalAgentPageTarget? Address => Original.TargetFor(Proposal.TargetId);
    internal string After => Proposal.Operation?.DisplayAfter(Proposal.Replacement) ?? (Proposal.Replacement.Length == 0 ? "(비우기)" : Proposal.Replacement);
    internal string Before => Proposal.Remote is { } remote ? remote.Text : Address is { } target ? Original.TextAt(target) : Original.Text;
    internal string Location => Proposal.Remote?.Location ?? Proposal.Operation?.DisplayLocation ?? (Proposal.TargetId is LocalAgentContext.StartTarget or LocalAgentContext.EndTarget
        ? Address!.Location : Address is { } target ? $"{Original.PageNumber}쪽 · {target.Location}" : "선택한 텍스트");
}

// One user turn owns the document snapshots it has actually exposed through read_context.
// Only an edit accepted in this turn can advance its expected revision.
internal sealed class LocalAgentReview(LocalAgentContext initial)
{
    private readonly object gate = new();
    private readonly List<LocalAgentEdit> edits = [];
    private readonly Dictionary<string, LocalAgentContext> observed = new(StringComparer.Ordinal);
    private TaskCompletionSource changed = NewSignal();
    private LocalAgentContext current = initial;
    private bool invalid;
    private int replacementBytes;
    private const int MaxReplacementChars = 256 * 1024;

    internal event Action<LocalAgentEdit>? EditChanged;
    private int nextTool;
    internal event Action<LocalAgentToolCall, bool>? ToolActivity;
    internal event Action<LocalAgentTextPart>? TextChanged;
    internal volatile bool Discovered;
    internal LocalAgentContext Initial { get; } = initial;
    internal bool ImageOnly { get; init; }
    internal Func<LocalAgentReview, LocalAgentMcpTool, LocalAgentContext, System.Text.Json.JsonElement,
        CancellationToken, Task<object>>? ReadDocument { get; init; }

    internal bool IsCurrent(LocalAgentContext value) { lock (gate) return !invalid && ReferenceEquals(current, value); }

    internal LocalAgentContext Observed(string digest)
    {
        lock (gate)
            return !invalid && observed.TryGetValue(digest, out var snapshot) ? snapshot :
                throw new InvalidOperationException("Read the current document context and supply its digest.");
    }
    internal LocalAgentContext Context { get { lock (gate) return current; } }
    internal LocalAgentEdit[] Edits { get { lock (gate) return edits.ToArray(); } }
    internal bool HasPendingDocumentTarget
    {
        get { lock (gate) return edits.Any(e => e.Status is LocalAgentEditStatus.Pending or LocalAgentEditStatus.Applying &&
            (e.Proposal.Remote is not null || e.Proposal.TargetId is LocalAgentContext.StartTarget or LocalAgentContext.EndTarget)); }
    }
    internal LocalAgentToolCall StartTool(string name)
    {
        var call = new LocalAgentToolCall(Interlocked.Increment(ref nextTool), name);
        ToolActivity?.Invoke(call, true);
        return call;
    }

    internal void FinishTool(LocalAgentToolCall call) => ToolActivity?.Invoke(call, false);
    internal void NotifyText(LocalAgentTextPart part) => TextChanged?.Invoke(part);

    internal (LocalAgentContext Context, string Digest) Read()
    {
        lock (gate)
        {
            var context = invalid ? LocalAgentContext.NoDocument : current;
            string digest = context.ComputeHash();
            observed[digest] = context;
            return (context, digest);
        }
    }

    internal LocalAgentEdit Propose(LocalAgentProposal proposal, LocalAgentToolCall? toolCall = null)
    {
        LocalAgentEdit entry;
        lock (gate)
        {
            if (invalid || !observed.TryGetValue(proposal.ContextSha256, out var source) || !source.Accepts(proposal))
                throw new InvalidOperationException("Read the current context and use an editable target and its digest.");
            if (edits.Count >= LocalAgentContext.MaxTargets || proposal.Replacement.Length > MaxReplacementChars - replacementBytes)
                throw new InvalidOperationException("This turn has reached its edit limit. Start another turn.");
            entry = new(edits.Count + 1, source, proposal) { ToolCall = toolCall };
            if (!TryResolve(entry, current, out _) || edits.Any(e => e.Proposal.TargetId == proposal.TargetId &&
                (e.Status is LocalAgentEditStatus.Pending or LocalAgentEditStatus.Applying &&
                    (!LocalAgentBatchPlan.CanCombine(e) || !LocalAgentBatchPlan.CanCombine(entry) ||
                     e.ToolCall?.Name == toolCall?.Name) ||
                 e.Status == LocalAgentEditStatus.Rejected && e.Proposal.Replacement == proposal.Replacement && e.ToolCall?.Name == toolCall?.Name)))
                throw new InvalidOperationException("This target has changed, has a pending edit, or the same change was already rejected.");
            edits.Add(entry);
            replacementBytes += proposal.Replacement.Length;
        }
        EditChanged?.Invoke(entry);
        return entry;
    }

    // A page target may survive edits to other cells. Compare its structural caret addresses
    // and text; matching only the displayed text would conflate identical empty cells.
    internal static bool TryResolve(LocalAgentEdit edit, LocalAgentContext latest, out LocalAgentProposal proposal)
    {
        proposal = edit.Proposal;
        if (proposal.Remote is { } remote)
        {
            if (latest.Scope != "page" || latest.Source is not { } document || document.DocumentId != remote.Page.Target.DocumentId ||
                latest.FontGeneration != remote.Page.FontGeneration || latest.Source != edit.Original.Source &&
                proposal.Operation?.RechecksRemoteTarget != true) return false;
            proposal = proposal with { ContextSha256 = latest.ComputeHash(),
                Remote = remote with { Page = remote.Page with { Target = document }, Context = remote.Context with { Source = document } } };
            return latest.Accepts(proposal);
        }
        if (edit.Proposal.Operation is { CanRebase: false } && latest.Source != edit.Original.Source)
            return false;
        if (edit.Original.Scope == "selection")
            return latest == edit.Original && latest.Accepts(proposal);
        if (edit.Address is not { Range: { } oldRange } || latest.Scope != "page" ||
            latest.Source?.DocumentId != edit.Original.Source?.DocumentId ||
            latest.FontGeneration != edit.Original.FontGeneration || latest.PageNumber != edit.Original.PageNumber)
            return false;
        if (edit.Proposal.TargetId is LocalAgentContext.StartTarget or LocalAgentContext.EndTarget)
            return edit.Proposal.Operation is not null && latest.Source == edit.Original.Source && latest.Accepts(proposal);
        var target = latest.Targets?.FirstOrDefault(t => t.Range is { } range &&
            SamePosition(range.Anchor, oldRange.Anchor) && SamePosition(range.Focus, oldRange.Focus));
        if (target is null || latest.TextAt(target) != edit.Before)
            return false;
        proposal = edit.Proposal with { ContextSha256 = latest.ComputeHash(), TargetId = target.Id };
        return latest.Accepts(proposal);
    }

    internal static bool SamePosition(TextPosition a, TextPosition b) => a.Section == b.Section &&
        a.Paragraph == b.Paragraph && a.ScalarOffset == b.ScalarOffset && a.InlineAffinity == b.InlineAffinity && a.CellPath.SequenceEqual(b.CellPath);

    internal bool Begin(LocalAgentEdit edit)
    {
        lock (gate)
        {
            if (invalid || edit.Status != LocalAgentEditStatus.Pending || !edits.Exists(e => ReferenceEquals(e, edit)))
                return false;
            edit.Status = LocalAgentEditStatus.Applying;
        }
        EditChanged?.Invoke(edit);
        return true;
    }

    internal bool BeginBatch(IReadOnlyList<LocalAgentEdit> entries)
    {
        lock (gate)
        {
            if (invalid || entries.Count == 0 || entries.Distinct(ReferenceEqualityComparer.Instance).Count() != entries.Count ||
                entries.Any(edit => edit.Status != LocalAgentEditStatus.Pending || !edits.Exists(e => ReferenceEquals(e, edit)))) return false;
            foreach (var edit in entries) edit.Status = LocalAgentEditStatus.Applying;
        }
        foreach (var edit in entries) EditChanged?.Invoke(edit);
        return true;
    }

    internal void FinishBatch(IReadOnlyList<LocalAgentEdit> entries, LocalAgentEditStatus status, LocalAgentContext? updated = null)
    {
        LocalAgentEdit[] affected;
        lock (gate)
        {
            if (entries.Any(edit => !edits.Exists(e => ReferenceEquals(e, edit)) || edit.Status != LocalAgentEditStatus.Applying)) return;
            foreach (var edit in entries) edit.Status = status;
            affected = entries.ToArray();
            if (updated is not null)
            {
                current = updated;
                var stale = edits.Where(e => e.Status == LocalAgentEditStatus.Pending && !TryResolve(e, current, out _)).ToArray();
                foreach (var edit in stale) edit.Status = LocalAgentEditStatus.Stale;
                affected = affected.Concat(stale).ToArray();
            }
            changed.TrySetResult();
            changed = NewSignal();
        }
        foreach (var edit in affected) EditChanged?.Invoke(edit);
    }

    internal void Finish(LocalAgentEdit edit, LocalAgentEditStatus status, LocalAgentContext? updated = null)
    {
        LocalAgentEdit[] stale = [];
        lock (gate)
        {
            if (!edits.Exists(e => ReferenceEquals(e, edit)) ||
                edit.Status is not (LocalAgentEditStatus.Applying or LocalAgentEditStatus.Pending))
                return;
            edit.Status = status;
            if (updated is not null)
            {
                current = updated;
                stale = edits.Where(e => e.Status == LocalAgentEditStatus.Pending && !TryResolve(e, current, out _)).ToArray();
                foreach (var pending in stale) pending.Status = LocalAgentEditStatus.Stale;
            }
            changed.TrySetResult();
            changed = NewSignal();
        }
        EditChanged?.Invoke(edit);
        foreach (var pending in stale) EditChanged?.Invoke(pending);
    }

    internal void Invalidate()
    {
        LocalAgentEdit[] pending;
        lock (gate)
        {
            invalid = true;
            pending = edits.Where(e => e.Status == LocalAgentEditStatus.Pending).ToArray();
        }
        foreach (var item in pending)
            Finish(item, LocalAgentEditStatus.Stale);
    }

    internal async Task<object> DecisionsAsync(bool wait, CancellationToken token)
    {
        while (true)
        {
            Task signal;
            lock (gate)
            {
                if (!wait || edits.All(e => e.Status is not (LocalAgentEditStatus.Pending or LocalAgentEditStatus.Applying)))
                    return edits.Select(e => new { id = e.Id, targetId = e.Proposal.TargetId,
                        status = e.Status.ToString().ToLowerInvariant() }).ToArray();
                signal = changed.Task;
            }
            await signal.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
