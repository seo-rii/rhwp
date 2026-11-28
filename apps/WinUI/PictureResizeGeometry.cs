namespace Rhwp.WinUI;

internal static class PictureResizeGeometry
{
    public static (uint Width, uint Height) Resize(uint width, uint height, uint limit,
        double displayedWidth, double displayedHeight, double dx, double dy, bool keepAspect)
    {
        if (dx == 0 && dy == 0)
            return (width, height);
        if (!keepAspect)
            return (ClampUnits(width * (1 + dx / displayedWidth), limit),
                ClampUnits(height * (1 + dy / displayedHeight), limit));

        // Project movement onto the displayed diagonal so both dimensions change together.
        double scale = 1 + (dx * displayedWidth + dy * displayedHeight) /
            (displayedWidth * displayedWidth + displayedHeight * displayedHeight);
        double min = 1.0 / Math.Min(width, height);
        double max = (double)limit / Math.Max(width, height);
        scale = Math.Clamp(scale, Math.Min(min, max), max);
        return (ClampUnits(width * scale, limit), ClampUnits(height * scale, limit));
    }

    private static uint ClampUnits(double value, uint limit) =>
        (uint)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 1, limit);
}
