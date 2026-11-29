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

    public static (uint Width, uint Height) ResizeGrip(uint width, uint height, uint limit,
        double displayedWidth, double displayedHeight, double dx, double dy, int x, int y, bool independent)
    {
        var size = Resize(width, height, limit, displayedWidth, displayedHeight, dx * x, dy * y,
            keepAspect: x != 0 && y != 0 && !independent);
        return (x == 0 ? width : size.Width, y == 0 ? height : size.Height);
    }

    // An end-aligned object's left (or top) edge moves when only its size changes.
    // Compensate for that automatic movement so the opposite handle stays in place.
    public static int ResizeOffset(int original, string alignment, int direction, long sizeDelta, int limit)
    {
        double following = alignment switch { "Right" or "Bottom" or "Outside" => 1, "Center" => 0.5, _ => 0 };
        double translation = (following - (direction < 0 ? 1 : 0)) * sizeDelta;
        double offset = original + Math.Round((following == 1 ? -1 : 1) * translation,
            MidpointRounding.AwayFromZero);
        return checked((int)Math.Clamp(offset, -limit, limit));
    }

    private static uint ClampUnits(double value, uint limit) =>
        (uint)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 1, limit);
}
