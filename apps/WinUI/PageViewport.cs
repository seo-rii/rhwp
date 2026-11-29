namespace Rhwp.WinUI;

internal sealed record DocumentTarget(ulong DocumentId, ulong Revision);
internal sealed record PageInfo(DocumentTarget Target, ulong FontGeneration, uint Page,
    uint PageCount, double Width, double Height)
{
    public uint? Section { get; init; }
    public uint? SectionCount { get; init; }
}
internal sealed record RenderRegion(double X, double Y, double Width, double Height);

internal sealed record PageViewport(RenderRegion Region, double Scale, double DeviceScale)
{
    internal const int MaxRasterDimension = 2048;

    public static PageViewport? Visible(PageInfo page, double offsetX, double offsetY,
        double viewportWidth, double viewportHeight, double zoom, double deviceScale)
    {
        if (!double.IsFinite(offsetX) || !double.IsFinite(offsetY) ||
            !double.IsFinite(viewportWidth) || !double.IsFinite(viewportHeight) ||
            !double.IsFinite(zoom) || !double.IsFinite(deviceScale) ||
            viewportWidth <= 0 || viewportHeight <= 0 || zoom <= 0 || deviceScale <= 0)
            return null;

        double x = Math.Max(0, offsetX / zoom);
        double y = Math.Max(0, offsetY / zoom);
        double width = Math.Min(page.Width - x, viewportWidth / zoom);
        double height = Math.Min(page.Height - y, viewportHeight / zoom);
        if (width <= 0 || height <= 0)
            return null;

        // The native pixel window rounds both edges outward. Leave room for
        // both edges so the returned frame is at most 2048² pixels (16 MiB).
        double scale = Math.Min(zoom * deviceScale,
            (MaxRasterDimension - 2) / Math.Max(width, height));
        return new PageViewport(new RenderRegion(x, y, width, height), scale, scale / zoom);
    }
}

internal sealed record PageFrame(int PixelWidth, int PixelHeight, int OriginX, int OriginY,
    double DeviceScale, byte[] Bgra);

internal readonly record struct PageTile(int Column, int Row)
{
    // Match the Native tiled renderer's physical pixel grid across viewport movement.
    internal const int Size = 512;

    internal static double RasterScale(double viewportWidth, double viewportHeight, double zoom, double deviceScale) =>
        Math.Min(deviceScale, (PageViewport.MaxRasterDimension - 2) / Math.Max(viewportWidth, viewportHeight)) * zoom;

    internal static IEnumerable<PageTile> Intersecting(RenderRegion region, double scale)
    {
        int firstColumn = (int)Math.Floor(region.X * scale / Size);
        int firstRow = (int)Math.Floor(region.Y * scale / Size);
        int endColumn = (int)Math.Ceiling((region.X + region.Width) * scale / Size);
        int endRow = (int)Math.Ceiling((region.Y + region.Height) * scale / Size);
        for (int row = firstRow; row < endRow; row++)
            for (int column = firstColumn; column < endColumn; column++)
                yield return new PageTile(column, row);
    }

    internal PageViewport Viewport(double pageWidth, double pageHeight, double scale, double zoom)
    {
        double x = Column * (double)Size / scale;
        double y = Row * (double)Size / scale;
        double right = Math.Min(pageWidth, (Column + 1.0) * Size / scale);
        double bottom = Math.Min(pageHeight, (Row + 1.0) * Size / scale);
        return new PageViewport(new RenderRegion(x, y, right - x, bottom - y), scale, scale / zoom);
    }

    internal static bool Overlaps(RenderRegion left, RenderRegion right) =>
        left.X < right.X + right.Width && left.X + left.Width > right.X &&
        left.Y < right.Y + right.Height && left.Y + left.Height > right.Y;
}

internal readonly record struct ViewportOffset(double Left, double Top)
{
    internal ViewportOffset Reveal(double x, double y, double caretHeight, double width, double height) =>
        new(RevealAxis(Left, x, 2, width, 16), RevealAxis(Top, y, caretHeight, height, 24));

    private static double RevealAxis(double offset, double start, double size, double viewport, double padding)
    {
        if (viewport <= 0)
            return offset;
        if (size >= viewport && start >= offset && start < offset + viewport)
            return offset;
        if (start < offset || size >= viewport)
            return Math.Max(0, start - Math.Min(padding, viewport / 4));
        if (start + size > offset + viewport)
            return Math.Max(0, start + size + Math.Min(padding, viewport / 4) - viewport);
        return offset;
    }

    internal ViewportOffset Clamp(double width, double height) =>
        new(Math.Clamp(Left, 0, Math.Max(0, width)), Math.Clamp(Top, 0, Math.Max(0, height)));

    internal bool IsNear(ViewportOffset other) =>
        Math.Abs(Left - other.Left) < 0.5 && Math.Abs(Top - other.Top) < 0.5;
}
