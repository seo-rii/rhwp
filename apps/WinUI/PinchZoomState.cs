namespace Rhwp.WinUI;

internal enum PinchZoomAction { Scroll, Wait, Reset, Apply }

internal sealed class PinchZoomState
{
    private enum Phase { Idle, Moving, Settled, Resetting, Applying }

    private Phase phase;
    internal bool OwnsViewport => phase != Phase.Idle;
    internal ulong Settlement { get; private set; }

    internal bool ObserveScale(float factor)
    {
        if (factor == 1 || phase != Phase.Idle)
            return false;
        phase = Phase.Moving;
        return true;
    }

    internal PinchZoomAction ViewChanged(float factor, bool intermediate)
    {
        if (phase == Phase.Idle)
            return PinchZoomAction.Scroll;
        if (phase == Phase.Resetting)
            return intermediate ? PinchZoomAction.Wait : ResetObserved(factor);
        if (phase == Phase.Applying)
            return PinchZoomAction.Wait;

        if (intermediate)
        {
            phase = Phase.Moving;
            return PinchZoomAction.Wait;
        }
        if (factor == 1)
        {
            Release();
            return PinchZoomAction.Scroll;
        }
        if (phase == Phase.Settled)
            return PinchZoomAction.Wait;

        phase = Phase.Settled;
        Settlement++;
        return PinchZoomAction.Reset;
    }

    internal bool BeginReset(ulong settlement)
    {
        if (phase != Phase.Settled || settlement != Settlement)
            return false;
        phase = Phase.Resetting;
        return true;
    }

    internal PinchZoomAction ResetObserved(float factor)
    {
        if (phase != Phase.Resetting || factor != 1)
            return PinchZoomAction.Wait;
        phase = Phase.Applying;
        return PinchZoomAction.Apply;
    }

    internal void RetryLater() => phase = Phase.Moving;

    internal void Release() => phase = Phase.Idle;

    internal static (double Zoom, double Left, double Top) Fold(double zoom, float factor,
        double minZoom, double maxZoom, double left, double top)
    {
        double nativeZoom = zoom * factor;
        double nextZoom = Math.Clamp(nativeZoom, Math.Min(minZoom, zoom), maxZoom);
        double ratio = nextZoom / nativeZoom;
        return (nextZoom, left * ratio, top * ratio);
    }
}
