namespace Rhwp.WinUI;

internal static class TableResizeMotion
{
    // Distance is measured in the window, independent of toolbar reflow and
    // scrolling. Only travel perpendicular to the captured edge is editable.
    internal static int Delta(double distance, double threshold, double scale, int minimum, int maximum) =>
        Math.Abs(distance) < threshold ? 0 :
        (int)Math.Round(Math.Clamp(distance * 75 / scale, minimum, maximum));
}
