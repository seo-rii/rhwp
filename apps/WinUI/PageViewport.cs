namespace Rhwp.WinUI;

internal sealed record DocumentTarget(ulong DocumentId, ulong Revision);
internal sealed record PageInfo(DocumentTarget Target, ulong FontGeneration, uint Page,
    uint PageCount, double Width, double Height)
{
    public bool PageCountComplete { get; init; } = true;
    public ulong? LayoutGeneration { get; init; }
    internal string PageLabel => $"{Page + 1} / {(PageCountComplete ? PageCount.ToString() : "?")}쪽";
    public uint? Section { get; init; }
    public uint? SectionCount { get; init; }
}

// A provisional page belongs to a read-only file. Leaving the view does not
// require the remaining pages, but editing, saving and exporting do.
internal readonly record struct DocumentViewAccess(PageInfo? Page, bool Busy, bool Saving, bool Exporting)
{
    internal bool CanView => !Busy && !Saving && !Exporting;
    internal bool CanUseDocument => CanView && Page is not { PageCountComplete: false };
    internal bool CanZoom => CanView && Page is not null;
    // Number entry needs the final page range, unlike stepping through the visible prefix.
    internal bool CanJumpByNumber => CanUseDocument && Page is not null;
    internal bool CanTransferView(bool canSwitchAway, bool manipulating) => CanView && canSwitchAway && !manipulating;
    internal bool CanUsePartialFile(ulong? fileDocumentId, bool dirty) =>
        CanView && !dirty && Page is { PageCountComplete: false } current && current.Target.DocumentId == fileDocumentId;
}

internal sealed record RenderRegion(double X, double Y, double Width, double Height);

internal readonly record struct RasterWindow(double Left, double Top, double Right, double Bottom)
{
    // Skia renders the enclosing integer pixel window. Give the JSON boundary
    // room for a last-bit decimal conversion at fractional zoom or display DPI.
    internal RenderRegion ToNativeRegion(double scale) =>
        new((Left + 0.25) / scale, (Top + 0.25) / scale,
            (Right - Left - 0.5) / scale, (Bottom - Top - 0.5) / scale);
}

internal sealed record PageViewport(RenderRegion Region, double Scale, double DeviceScale)
{
    internal const int MaxRasterDimension = 2048;
    // Keep the visible tile's logical area independent of the sampling pixels.
    // Neighboring opaque images overlap so XAML can filter fractional edges
    // without exposing the paper behind two separately composited quads.
    internal RasterWindow? TilePixels { get; init; }
    internal RasterWindow? TileContentPixels { get; init; }
    internal RasterWindow UnpaddedPixels => TileContentPixels ?? Pixels;

    internal RasterWindow Pixels => TilePixels ?? new(
        Math.Floor(Region.X * Scale), Math.Floor(Region.Y * Scale),
        Math.Ceiling((Region.X + Region.Width) * Scale),
        Math.Ceiling((Region.Y + Region.Height) * Scale));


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
    double DeviceScale, byte[] Bgra)
{
    // A viewport render can borrow an array larger than the current tile.
    internal int BgraLength => PixelWidth * PixelHeight * 4;
}

internal readonly record struct PageTile(int Column, int Row)
{
    // Match the Native tiled renderer's physical pixel grid across viewport movement.
    internal const int Size = 512;
    internal const int SamplingBorder = 2;
    private const int PaddedSize = Size + 2 * SamplingBorder;
    internal const int MaxPixelBytes = PaddedSize * PaddedSize * 4;
    // One sheet on an 8K screen (7680 x 4320 pixels), with a partial tile at
    // both ends of each axis. Smaller viewports use only the tiles they show.
    internal const int MaxVisibleTiles = (7680 / Size + 2) * (4320 / Size + 2);

    internal static PageTile AtCaret(PageCaret caret, double scale, double pageWidth, double pageHeight)
    {
        // At the outer edge the caret still belongs to the last partial paper tile.
        double x = Math.Clamp(caret.X * scale, 0, Math.Max(0, Math.Ceiling(pageWidth * scale) - 1));
        double y = Math.Clamp((caret.Y + caret.Height / 2) * scale, 0, Math.Max(0, Math.Ceiling(pageHeight * scale) - 1));
        return new((int)(x / Size), (int)(y / Size));
    }

    internal static double RasterScale(double viewportWidth, double viewportHeight, double zoom, double deviceScale)
    {
        if (!double.IsFinite(viewportWidth) || !double.IsFinite(viewportHeight) ||
            !double.IsFinite(zoom) || !double.IsFinite(deviceScale) ||
            viewportWidth <= 0 || viewportHeight <= 0 || zoom <= 0 || deviceScale <= 0)
            return 0;

        // Below the display's own scale every tile is stretched and its text blurs,
        // so lower it only for a viewport larger than any single screen. Reserve one
        // partial tile per axis for arbitrary scroll offsets and try each shape.
        double longer = Math.Max(viewportWidth, viewportHeight);
        double shorter = Math.Min(viewportWidth, viewportHeight);
        double fit = 0;
        for (int rows = (int)Math.Sqrt(MaxVisibleTiles) - 1; rows > 0; rows--)
        {
            int columns = MaxVisibleTiles / (rows + 1) - 1;
            fit = Math.Max(fit, Math.Min((columns * Size - 2) / longer, (rows * Size - 2) / shorter));
        }
        // Match the native session's upper limit even for extreme DPI values.
        return Math.Min(64, Math.Min(deviceScale, fit) * zoom);
    }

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
        var pixels = new RasterWindow(
            Math.Max(0, Column * (double)Size - SamplingBorder),
            Math.Max(0, Row * (double)Size - SamplingBorder),
            Math.Min(Math.Ceiling(pageWidth * scale), (Column + 1.0) * Size + SamplingBorder),
            Math.Min(Math.Ceiling(pageHeight * scale), (Row + 1.0) * Size + SamplingBorder));
        var content = new RasterWindow(Column * (double)Size, Row * (double)Size,
            Math.Min(Math.Ceiling(pageWidth * scale), (Column + 1.0) * Size),
            Math.Min(Math.Ceiling(pageHeight * scale), (Row + 1.0) * Size));
        return new PageViewport(new RenderRegion(x, y, right - x, bottom - y), scale, scale / zoom)
        {
            TilePixels = pixels,
            TileContentPixels = content,
        };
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
