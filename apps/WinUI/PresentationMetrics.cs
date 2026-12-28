using System.Diagnostics.Tracing;

namespace Rhwp.WinUI;

// UI thread only. Retain tile times only for the outstanding input, never a
// history of the user's activity. All times are monotonic microseconds.
internal sealed class PresentationMetrics
{
    internal readonly record struct Sample(bool Commit, long Microseconds);
    internal const long ScrollIdleUs = 250_000;

    private readonly Dictionary<(ulong Font, PagePlacement Placement, PageTile Tile, double Scale), long> tiles = [];
    private long sequence;
    private long pending;
    private long startedUs;
    private bool isCommit;
    private (ulong Document, ulong Revision)? target;
    private long? lastMoveUs;
    private long? lastFrameUs;

    internal bool Scrolling => lastMoveUs.HasValue;
    internal long BoundToken => target.HasValue ? pending : 0;

    internal long Begin(bool commit, long nowUs)
    {
        CancelInput();
        isCommit = commit;
        startedUs = nowUs;
        pending = ++sequence;
        return pending;
    }

    internal void Bind(long token, ulong documentId, ulong revision)
    {
        if (token != 0 && token == pending && target is null)
            target = (documentId, revision);
    }

    internal void BindEdit(long token, DocumentTarget before, DocumentTarget current, DocumentTarget? awaitingPaint)
    {
        // The worker may commit the queued preview without advancing the revision.
        // Count that commit only if the preview is still waiting for its first paint.
        if (current.DocumentId == before.DocumentId &&
            (current != before || (isCommit && current == awaitingPaint)))
            Bind(token, current.DocumentId, current.Revision);
    }

    internal void Observe(long token, PageInfo page, ViewportTilePlan.TileWork work, long nowUs)
    {
        if (token != 0 && token == BoundToken && target == (page.Target.DocumentId, page.Target.Revision))
            tiles.TryAdd((page.FontGeneration, work.Placement, work.Tile, work.Viewport.Scale), nowUs);
    }

    internal Sample? Confirm(PageInfo page, PagePlacement placement, PageTile tile, double scale)
    {
        if (!tiles.TryGetValue((page.FontGeneration, placement, tile, scale), out long time))
            return null;
        return Publish(page.Target.DocumentId, page.Target.Revision, time);
    }

    internal Sample? Publish(ulong documentId, ulong revision, long nowUs)
    {
        if (target != (documentId, revision))
            return null;

        CancelInput();
        return startedUs >= 0 && nowUs >= startedUs ? new Sample(isCommit, nowUs - startedUs) : null;
    }

    internal void CancelInput()
    {
        tiles.Clear();
        pending = 0;
        target = null;
    }

    internal void Scroll(bool active, long nowUs)
    {
        if (!active || lastMoveUs is not long last || nowUs < last || nowUs - last >= ScrollIdleUs)
            lastFrameUs = null;
        lastMoveUs = active && nowUs >= 0 ? nowUs : null;
    }

    internal long? Frame(long nowUs)
    {
        if (lastMoveUs is not long last || nowUs < last)
            return null;
        if (nowUs - last >= ScrollIdleUs)
        {
            Scroll(false, nowUs);
            return null;
        }
        long? elapsed = nowUs - lastFrameUs;
        if (elapsed <= 0)
            return null;
        lastFrameUs = nowUs;
        return elapsed;
    }

    internal void Reset()
    {
        CancelInput();
        Scroll(false, 0);
    }
}

// EventPipe/ETW receives durations only. The endpoints are UI publication
// and XAML rendering callbacks, not physical display presentation.
[EventSource(Name = "Rhwp-WinUI-Presentation")]
internal sealed class PresentationEvents : EventSource
{
    internal static readonly PresentationEvents Log = new();
    private PresentationEvents() { }

    [Event(1, Level = EventLevel.Informational)]
    public void PreeditTile(long microseconds) => WriteEvent(1, microseconds);

    [Event(2, Level = EventLevel.Informational)]
    public void CommitTile(long microseconds) => WriteEvent(2, microseconds);

    [Event(3, Level = EventLevel.Informational)]
    public void ScrollFrame(long microseconds) => WriteEvent(3, microseconds);
}
