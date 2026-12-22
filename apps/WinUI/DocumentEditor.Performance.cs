using System.Diagnostics;
using Microsoft.UI.Xaml.Media;
using TileWork = Rhwp.WinUI.ViewportTilePlan.TileWork;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private enum ImePhase { Preedit, Commit }

    private readonly PresentationMetrics? presentationMetrics =
        Environment.GetEnvironmentVariable("RHWP_WINUI_PRESENTATION_METRICS") == "1" ? new() : null;

    private static long NowUs => Stopwatch.GetElapsedTime(0).Ticks / TimeSpan.TicksPerMicrosecond;
    private bool MeasuringActiveView => editorWindowActive && !closing && suspendedView is null &&
        Root.IsLoaded && page is not null && !PinchOwnsViewport;

    // Start at enqueue so a slow preceding edit contributes to latency. A later
    // input supersedes the sample immediately, even before its worker call.
    private Func<Task> TrackDirectEdit(PresentationMetrics metrics, Func<Task> action, ImePhase? phase)
    {
        if (phase is null || !MeasuringActiveView)
        {
            metrics.CancelInput();
            return action;
        }

        bool commit = phase == ImePhase.Commit;
        long token = metrics.Begin(commit, NowUs);
        return async () =>
        {
            DocumentTarget? before = page?.Target;
            await action();
            if (before is not null && page is { Target: var target } && editorInfo is { } info &&
                (info.CompositionId is null) == commit && info.Target == target)
                metrics.BindEdit(token, before, target, pendingEditPaint?.Target);
        };
    }

    private void ObserveTile(long token, PageInfo measured, TileWork tile)
    {
        long atUs = NowUs;
        if (presentationMetrics is { } metrics && token == metrics.BoundToken &&
            MeasuringActiveView && TileIntersectsViewport(tile, 0))
        {
            metrics.Observe(token, measured, tile, atUs);
            ConfirmCaretTile();
        }
    }

    // A regular render may paint the new caret tile while geometry is in flight.
    // Use the original publication time even if the viewport was queued again.
    private void ConfirmCaretTile()
    {
        if (presentationMetrics is not { BoundToken: > 0 } metrics ||
            directGeometry is not { Caret: { } caret } geometry || !MeasuringActiveView ||
            page is not { } current || geometry.Range != editorInfo?.Selection ||
            geometry.Target != current.Target || geometry.FontGeneration != current.FontGeneration ||
            continuousPages is not { } layout || !layout.TryGet(caret.Page, out var placement) ||
            GetPageRegion(placement, 0) is not { } visible ||
            !pageSurfaces.TryGetValue(caret.Page, out var surface))
            return;

        double scale = CurrentTileScale(layout, Root.XamlRoot?.RasterizationScale ?? 1);
        PageTile tile = PageTile.AtCaret(caret, scale, placement.Width, placement.Height);
        if (!surface.Covers(current, tile, scale) ||
            !PageTile.Overlaps(visible, tile.Viewport(placement.Width, placement.Height, scale, ViewZoom).Region) ||
            metrics.Confirm(current, placement, tile, scale) is not { } sample)
            return;
        if (sample.Commit)
            PresentationEvents.Log.CommitTile(sample.Microseconds);
        else
            PresentationEvents.Log.PreeditTile(sample.Microseconds);
    }

    private void TrackScrollFrames(bool moving)
    {
        if (presentationMetrics is not { } metrics)
            return;
        bool subscribed = metrics.Scrolling;
        metrics.Scroll(moving && MeasuringActiveView, NowUs);
        if (subscribed == metrics.Scrolling)
            return;
        if (metrics.Scrolling)
            CompositionTarget.Rendering += OnScrollFrame;
        else
            CompositionTarget.Rendering -= OnScrollFrame;
    }

    private void OnScrollFrame(object? sender, object args)
    {
        if (presentationMetrics is not { Scrolling: true } metrics)
            return;
        if (!MeasuringActiveView)
        {
            TrackScrollFrames(false);
            return;
        }
        if (metrics.Frame(NowUs) is long elapsed)
            PresentationEvents.Log.ScrollFrame(elapsed);
        if (!metrics.Scrolling)
            CompositionTarget.Rendering -= OnScrollFrame;
    }

    private void ResetPresentationMetrics()
    {
        if (presentationMetrics is not { } metrics)
            return;
        if (metrics.Scrolling)
            CompositionTarget.Rendering -= OnScrollFrame;
        metrics.Reset();
    }
}
