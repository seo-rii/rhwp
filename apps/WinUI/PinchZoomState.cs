namespace Rhwp.WinUI;

internal sealed class PinchZoomState
{
    // The ScrollViewer keeps this native transform after the gesture. Tiles can
    // then be replaced at full resolution without ever displaying the old scale.
    internal float Scale { get; private set; } = 1;
    internal bool OwnsViewport { get; private set; }

    internal bool ObserveScale(float next)
    {
        if (OwnsViewport || next == Scale)
            return false;
        OwnsViewport = true;
        return true;
    }

    internal bool Settle(float actual)
    {
        bool changed = actual != Scale;
        Scale = actual;
        OwnsViewport = false;
        return changed;
    }
}
