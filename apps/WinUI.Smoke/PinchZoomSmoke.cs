using Rhwp.WinUI;

internal static class PinchZoomSmoke
{
    internal static void Run()
    {
        var pinch = new PinchZoomState();
        Check(!pinch.ObserveScale(1) && pinch.ViewChanged(1, intermediate: true) == PinchZoomAction.Scroll &&
            !pinch.OwnsViewport, "two-finger scroll stays in the regular viewport path");

        Check(pinch.ObserveScale(1.25f) && !pinch.ObserveScale(1.25f) && pinch.OwnsViewport,
            "only the first native scale update claims the viewport");
        Check(pinch.ViewChanged(1, intermediate: true) == PinchZoomAction.Wait && pinch.OwnsViewport,
            "crossing the starting scale does not hand the viewport back mid-gesture");
        Check(pinch.ViewChanged(1, intermediate: false) == PinchZoomAction.Scroll && !pinch.OwnsViewport,
            "a pinch returning to the starting scale still processes its final scroll");

        Check(pinch.ObserveScale(1.25f) && pinch.ViewChanged(1.25f, intermediate: false) == PinchZoomAction.Reset,
            "a completed pinch queues the native reset");
        ulong superseded = pinch.Settlement;
        Check(pinch.ViewChanged(1.25f, intermediate: true) == PinchZoomAction.Wait &&
            !pinch.BeginReset(superseded), "new pan input supersedes a queued reset");
        Check(pinch.ViewChanged(1.5f, intermediate: false) == PinchZoomAction.Reset &&
            !pinch.BeginReset(superseded) && pinch.BeginReset(pinch.Settlement), "only the latest final view is reset");
        Check(pinch.ViewChanged(1.5f, intermediate: false) == PinchZoomAction.Wait &&
            pinch.ViewChanged(1, intermediate: true) == PinchZoomAction.Wait && pinch.OwnsViewport,
            "deferred reset feedback still owns the viewport");
        Check(pinch.ViewChanged(1, intermediate: false) == PinchZoomAction.Apply &&
            pinch.ViewChanged(1, intermediate: false) == PinchZoomAction.Wait, "only one callback applies the pinch");
        pinch.Release();

        Check(pinch.ObserveScale(0.75f) && pinch.ViewChanged(0.75f, intermediate: false) == PinchZoomAction.Reset &&
            pinch.BeginReset(pinch.Settlement), "a second pinch can settle after the first");
        Check(pinch.ResetObserved(0.75f) == PinchZoomAction.Wait, "reset cannot commit optimistically");
        pinch.RetryLater();
        Check(pinch.ViewChanged(0.75f, intermediate: false) == PinchZoomAction.Reset &&
            pinch.BeginReset(pinch.Settlement) && pinch.ResetObserved(1) == PinchZoomAction.Apply,
            "a rejected request can retry and commit on native acknowledgement");
        pinch.Release();

        Check(PinchZoomState.Fold(2, 1.25f, 0.5, 4, 123.75, 601.25) == (2.5, 123.75, 601.25),
            "transferring an in-range zoom preserves exact panned offsets");
        Check(PinchZoomState.Fold(4, 2, 0.5, 4, 220, 880) == (4, 110, 440),
            "clamping preserves document coordinates");
        Check(PinchZoomState.Fold(0.25, 0.5f, 0.5, 4, 0, 100) == (0.25, 0, 200),
            "fit zoom below 50 percent remains a valid starting scale");
        Console.WriteLine("Pinch zoom and scroll handoff passed.");
    }

    private static void Check(bool condition, string scenario)
    {
        if (!condition)
            throw new InvalidOperationException(scenario);
    }
}
