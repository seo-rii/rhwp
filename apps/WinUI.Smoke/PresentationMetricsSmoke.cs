using System.Diagnostics.Tracing;
using Rhwp.WinUI;

internal static class PresentationMetricsSmoke
{
    internal static void Run()
    {
        CheckInput();
        CheckPendingPaint();
        CheckCancellation();
        CheckScrolling();
        CheckEvents();
        Console.WriteLine("Preedit and commit presentation timing, stale frames and scroll intervals passed.");
    }

    private static void CheckInput()
    {
        var metrics = new PresentationMetrics();
        const long start = 5_000_000_000;
        long preedit = metrics.Begin(false, start);
        Check(preedit > 0 && metrics.BoundToken == 0 && metrics.Publish(1, 3, start + 10) is null,
            "a frame before the worker reply cannot complete preedit");
        metrics.Bind(preedit, 1, 3);
        metrics.Bind(preedit, 1, 4);
        Check(metrics.Publish(2, 3, start + 20) is null && metrics.Publish(1, 4, start + 30) is null &&
            metrics.BoundToken == preedit,
            "only the first bound document and revision qualify");
        Check(metrics.Publish(1, 3, start + 6_789) is { Commit: false, Microseconds: 6_789 },
            "preedit includes the wait for the worker");
        Check(metrics.BoundToken == 0 && metrics.Publish(1, 3, start + 7_000) is null,
            "later tiles cannot count the same input twice");

        long pending = metrics.Begin(false, start + 8_000);
        metrics.Bind(pending, 1, 5);
        long commit = metrics.Begin(true, start + 9_000);
        Check(commit > pending && metrics.Publish(1, 5, start + 9_100) is null,
            "commit supersedes an already bound preedit");
        metrics.Bind(pending, 1, 5);
        Check(metrics.Publish(1, 5, start + 9_200) is null, "a late preedit reply cannot bind the commit");
        metrics.Bind(commit, 1, 6);
        Check(metrics.Publish(1, 5, start + 9_300) is null &&
            metrics.Publish(1, 6, start + 48_200) is { Commit: true, Microseconds: 39_200 },
            "commit measures only the new revision from its own start time");
    }

    private static void CheckPendingPaint()
    {
        var metrics = new PresentationMetrics();
        var target = new DocumentTarget(5, 42);
        var page = new PageInfo(target, 2, 0, 1, 800, 1100);
        var placement = new PagePlacement(0, 0, 0, 800, 1100);
        var oldTile = new PageTile(0, 0);
        var newTile = new PageTile(0, 1);
        ViewportTilePlan.TileWork Work(PageTile tile) =>
            new(placement, tile, tile.Viewport(800, 1100, 1, 1), true, 0);
        metrics.BindEdit(metrics.Begin(true, 100), target, target, null);
        Check(metrics.BoundToken == 0, "a commit already on screen has no new tile");
        long token = metrics.Begin(true, 200);
        metrics.BindEdit(token, target, target, target);
        metrics.Observe(token, page, Work(oldTile), 205);
        metrics.Observe(token, page, Work(newTile), 215);
        metrics.Observe(token, page, Work(newTile), 245);
        Check(metrics.Confirm(page with { FontGeneration = 3 }, placement, newTile, 1) is null &&
            metrics.Confirm(page, placement with { Top = 4 }, newTile, 1) is null &&
            metrics.Confirm(page, placement, newTile, 2) is null, "stale raster identity");
        Check(metrics.Confirm(page, placement, newTile, 1) is { Commit: true, Microseconds: 15 },
            "unchanged revision uses the first publication of the wrapped caret tile");
        metrics.BindEdit(metrics.Begin(false, 300), target with { Revision = 41 }, target, null);
        metrics.Observe(token, page, Work(newTile), 301);
        Check(metrics.Confirm(page, placement, newTile, 1) is null, "old paint cannot satisfy a new edit");
    }

    private static void CheckCancellation()
    {
        var metrics = new PresentationMetrics();
        long token = metrics.Begin(true, 100);
        metrics.CancelInput();
        metrics.Bind(token, 1, 2);
        Check(metrics.Publish(1, 2, 150) is null, "a cancelled input cannot be rebound");
        metrics.Bind(metrics.Begin(false, 200), 1, 3);
        Check(metrics.Publish(1, 3, 199) is null && metrics.Publish(1, 3, 205) is null,
            "a backwards clock discards the input sample");
        metrics.Scroll(true, 300);
        Check(metrics.Frame(310) is null, "a first frame seeds the scroll interval");
        metrics.Bind(metrics.Begin(false, 320), 1, 4);
        metrics.Reset();
        Check(metrics.BoundToken == 0 && !metrics.Scrolling &&
            metrics.Publish(1, 4, 330) is null && metrics.Frame(340) is null,
            "reset clears both the bound input and the scroll interval");
    }

    private static void CheckScrolling()
    {
        var metrics = new PresentationMetrics();
        const long idle = PresentationMetrics.ScrollIdleUs;
        Check(metrics.Frame(50) is null, "idle frames do not seed a sample");
        metrics.Scroll(true, 100);
        Check(metrics.Scrolling && metrics.Frame(200) is null && metrics.Frame(16_867) == 16_667,
            "active intervals start at the first presented frame");
        metrics.Scroll(true, idle);
        Check(metrics.Frame(idle + 200) == idle + 200 - 16_867,
            "continued scrolling keeps the previous frame and extends the active window");
        Check(metrics.Frame(idle + 200) is null && metrics.Frame(idle + 100) is null,
            "duplicate and backwards timestamps yield no interval");
        metrics.Scroll(false, idle + 300);
        Check(metrics.Frame(idle + 400) is null, "an explicit end stops sampling immediately");

        metrics.Scroll(true, 2 * idle);
        Check(metrics.Frame(2 * idle + 100) is null && metrics.Frame(3 * idle - 1) == idle - 101,
            "a fresh gesture starts its own sequence");
        Check(metrics.Frame(3 * idle) is null && !metrics.Scrolling,
            "idle expiry is measured from scroll activity");
        metrics.Scroll(true, 4 * idle);
        Check(metrics.Frame(4 * idle + 100) is null, "the next gesture starts without an interval");
        metrics.Scroll(true, 5 * idle + 1);
        Check(metrics.Frame(5 * idle + 100) is null && metrics.Frame(5 * idle + 900) == 800,
            "a gap with no frame between gestures cannot produce a jank sample");
    }

    private sealed class Listener : EventListener
    {
        internal readonly List<(int Id, string? Name, string? Field, object? Value)> Samples = [];

        protected override void OnEventWritten(EventWrittenEventArgs args)
        {
            Samples.Add((args.EventId, args.EventName, args.PayloadNames?.Single(), args.Payload?.Single()));
        }
    }

    private static void CheckEvents()
    {
        using var listener = new Listener();
        PresentationEvents source = PresentationEvents.Log;
        Check(source.Name == "Rhwp-WinUI-Presentation", "trace provider name");
        listener.EnableEvents(source, EventLevel.Informational);
        source.PreeditTile(500);
        source.CommitTile(5_000_000_000);
        source.ScrollFrame(16_667);
        Check(listener.Samples is
            [(1, "PreeditTile", "microseconds", 500L),
             (2, "CommitTile", "microseconds", 5_000_000_000L),
             (3, "ScrollFrame", "microseconds", 16_667L)],
            "events carry only one 64-bit duration each");
    }

    private static void Check(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException(scenario);
    }
}
