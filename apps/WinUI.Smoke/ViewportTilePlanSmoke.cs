using Rhwp.WinUI;

internal static class ViewportTilePlanSmoke
{
    internal static void Run()
    {
        CheckLargeViewport();
        CheckScaleFallback();
        var layout = new ContinuousPageLayout();
        var document = new PageInfo(new DocumentTarget(7, 12), 3, 0, 140, 794, 1123);
        const double zoom = 0.25;
        const double width = 1180;
        const double height = 720;
        layout.UpdateDocument(document, width / zoom);
        var view = new ViewportTilePlan.View(layout.PlacementVersion, document.Target,
            document.FontGeneration, new ViewportOffset(0, 0), width, height, zoom, 1.5 * zoom, 1, Moving: true);
        Check(PageTile.RasterScale(width, height, zoom, 1.5) == view.Scale,
            "a multi-page view keeps the requested device scale when it already fits");
        var caret = new PageCaret(7, 160, 120, 12, null, false);
        var plan = new ViewportTilePlan(layout, view, priorityPage: 0, caret);
        var rendered = new HashSet<(uint Page, PageTile Tile)>();
        int probes = 0;
        bool Covers(ViewportTilePlan.TileWork item)
        {
            probes++;
            return rendered.Contains((item.Placement.Index, item.Tile));
        }

        var first = plan.NextMissing(Covers);
        Check(first is { Visible: true } && first.ContainsCaret(caret),
            "a visible caret takes priority over the navigation page");
        Check(ReferenceEquals(first, plan.NextMissing(Covers)),
            "a tile remains pending until its raster is committed");
        while (plan.NextMissing(Covers) is { } item)
        {
            Check(item.Visible && rendered.Add((item.Placement.Index, item.Tile)),
                "scrolling drains only the visible tiles, without repeats");
        }
        int visible = rendered.Count;
        Check(visible == plan.VisibleTileCount && visible >= 12 && probes <= 2 * visible + 3,
            "one plan handles a multi-row viewport with a linear number of cache probes");
        Check(plan.ByPage.SelectMany(group => group).All(item => item.Visible),
            "a moving viewport plans only tiles on screen");
        var settled = view with { Moving = false };
        Check(!plan.Matches(settled, null, null), "stopping at the same offset makes a prefetch plan eligible");
        var refill = new ViewportTilePlan(layout, settled, priorityPage: null, caret: null);
        Check(refill.VisibleTileCount == visible, "moving and settled plans agree on visible coverage");
        while (refill.NextMissing(Covers) is { } item)
        {
            Check(!item.Visible && rendered.Add((item.Placement.Index, item.Tile)),
                "when scrolling settles, refill the offscreen cache after visible tiles");
        }
        Check(rendered.Count - visible is > 0 and <= 8, "prefetch remains bounded");
        Check(plan.Matches(view, null, null), "consuming the caret and navigation priority keeps the tile order");
        Check(!plan.Matches(view, 1, null) && !plan.Matches(view, null, caret with { Page = 8 }),
            "a new navigation or caret priority invalidates the order");
        Check(!plan.Matches(view with { Target = document.Target with { Revision = 13 } }, null, null) &&
            !plan.Matches(view with { FontGeneration = 4 }, null, null) &&
            !plan.Matches(view with { PlacementVersion = 2 }, null, null) &&
            !plan.Matches(view with { Offset = new ViewportOffset(0, 2000) }, null, null),
            "revision, fonts, mixed paper reflow and viewport jumps invalidate the plan");
        double inset = layout.HorizontalInset(zoom, width);
        Check(first!.Placement.ClipToViewport(new ViewportOffset(0, 2000), width, height, zoom, inset,
            ViewportTilePlan.PrefetchMargin(height)) is null, "a large scroll jump leaves the original tile outside overscan");
    }

    private static void CheckLargeViewport()
    {
        foreach (double invalid in new[] { 0.0, -1.0, double.NaN, double.PositiveInfinity })
            Check(PageTile.RasterScale(invalid, 900, 1, 1) == 0 && PageTile.RasterScale(1600, invalid, 1, 1) == 0 &&
                PageTile.RasterScale(1600, 900, invalid, 1) == 0 && PageTile.RasterScale(1600, 900, 1, invalid) == 0,
                "invalid dimensions, zoom and DPI cannot schedule a tile");
        Check(PageTile.RasterScale(1, 1, 4, double.MaxValue) == 64,
            "a tiny viewport cannot exceed the native session scale limit");

        const double zoom = 1.25;
        var sheet = new PageInfo(new DocumentTarget(9, 4), 2, 0, 1, 50000, 50000);
        foreach (var (width, height, dpi) in new[] {
            (1703.0, 945.0, 1.5), (945.0, 1703.0, 1.5), (3440.0, 960.0, 1.0),
            (3840.0, 2160.0, 1.0), (2560.0, 1440.0, 1.5), (1440.0, 2560.0, 1.5), (1440.0, 900.0, 2.0),
            (2560.0, 1440.0, 2.0), (3840.0, 2160.0, 2.0), (3500.0, 3500.0, 1.5), (32000.0, 250.0, 1.25),
            (16000.0, 9000.0, 1.0) })
        {
            double scale = PageTile.RasterScale(width, height, zoom, dpi);
            double legacy = Math.Min(dpi, 2046 / Math.Max(width, height)) * zoom;
            var layout = new ContinuousPageLayout();
            layout.UpdateDocument(sheet, width / zoom);
            var view = new ViewportTilePlan.View(layout.PlacementVersion, sheet.Target, sheet.FontGeneration,
                new ViewportOffset(511.75 * zoom / scale, 511.75 * zoom / scale), width, height,
                zoom, scale, 1, Moving: true);
            var moving = new ViewportTilePlan(layout, view, null, null);
            var settled = new ViewportTilePlan(layout, view with { Moving = false }, null, null);
            var items = moving.ByPage[0].ToArray();
            long bytes = 0;
            foreach (var tile in items)
            {
                RasterWindow pixels = tile.Viewport.Pixels;
                double w = pixels.Right - pixels.Left, h = pixels.Bottom - pixels.Top;
                Check(tile.Visible && w is > 0 and <= 516 && h is > 0 and <= 516,
                    "moving plans only request visible tiles with their sampling borders");
                bytes += (long)(w * h) * 4;
            }
            Console.WriteLine($"Viewport {width}x{height} at {dpi}x, raster scale {scale:R}, tiles {items.Length}, bytes {bytes}");
            Check(scale >= legacy && scale <= dpi * zoom, "a wide tile plan preserves the old minimum without oversampling");
            // A lower scale is stretched back to the display and blurs every glyph.
            Check(width * height * dpi * dpi > 7680.0 * 4320 || scale == dpi * zoom,
                "a viewport up to an 8K screen keeps one raster pixel per display pixel");
            Check(items.Length is > 0 and <= PageTile.MaxVisibleTiles &&
                bytes <= (long)PageTile.MaxVisibleTiles * PageTile.MaxPixelBytes,
                "subpixel scroll within a sheet stays within the tile budget");
            Check(settled.VisibleTileCount == items.Length && settled.ByPage[0].Count() <= items.Length + 8 &&
                settled.ByPage[0].Take(items.Length).All(item => item.Visible),
                "coming to rest keeps the same display tiles and bounds prefetch");
            var single = PageViewport.Visible(sheet, 42.25, 118.125, width, height, zoom, dpi)!.Pixels;
            Check(single.Right - single.Left <= 2048 && single.Bottom - single.Top <= 2048,
                "the independent single-frame limit remains in force");
        }

        var rows = new ContinuousPageLayout();
        rows.UpdateDocument(sheet with { Width = 603, Height = 395, PageCount = 20 }, 1703 / zoom);
        var pages = new ViewportTilePlan.View(rows.PlacementVersion, sheet.Target, sheet.FontGeneration,
            new ViewportOffset(0, 126.25), 1703, 945, zoom, PageTile.RasterScale(1703, 945, zoom, 1.5), 1, Moving: true);
        var multi = new ViewportTilePlan(rows, pages, null, null);
        var visible = multi.ByPage.SelectMany(group => group).ToArray();
        double covered = visible.Sum(tile =>
        {
            var pixels = tile.Viewport.Pixels;
            return (pixels.Right - pixels.Left) * (pixels.Bottom - pixels.Top);
        });
        Check(multi.ByPage.Count >= 4 && visible.All(tile => tile.Visible) && covered <= 25L * PageTile.MaxPixelBytes / 4,
            "a high-DPI viewport crossing paper rows does not request more than 25 full tiles of pixels");

        // Several sheets beside each other on a 4K screen, at the zoom levels that showed them blurred.
        foreach (double sheets in new[] { 0.8, 1.0, 1.1, 1.21, 1.331 })
            Check(PageTile.RasterScale(2560, 1440, sheets, 1.5) == 1.5 * sheets,
                "a 4K window keeps the display's scale while it shows several sheets");
    }

    private static void CheckScaleFallback()
    {
        // One A4 sheet in a 4K window at 150%, zoomed out before the new tiles arrive.
        var sheet = new PageInfo(new DocumentTarget(9, 4), 2, 0, 1, 794, 1123);
        int VisibleTiles(double zoom)
        {
            var layout = new ContinuousPageLayout();
            layout.UpdateDocument(sheet, 2513 / zoom);
            double scale = PageTile.RasterScale(Math.Min(2513, layout.Width * zoom), 1218, zoom, 1.5);
            return new ViewportTilePlan(layout, new ViewportTilePlan.View(layout.PlacementVersion, sheet.Target,
                sheet.FontGeneration, new ViewportOffset(0, 400), 2513, 1218, zoom, scale, 1, Moving: true),
                null, null).VisibleTileCount;
        }

        int wide = VisibleTiles(4), half = VisibleTiles(2), whole = VisibleTiles(1);
        Check(wide > 2 * whole, "zooming out leaves more painted tiles than twice the new plan");
        var fallback = new ScaleFallback();
        Check(fallback.Budget(wide, whole, refining: false) >= wide,
            "zooming out keeps every painted tile on screen until the new ones arrive");
        Check(fallback.Budget(0, wide, refining: false) >= wide, "zooming in keeps room for one viewport");
        fallback.Budget(wide, half, refining: false);
        Check(fallback.Budget(half, whole, refining: true) >= wide + half,
            "a second gesture keeps the first viewport beneath its partial refinement");
        Check(fallback.Budget(whole, whole, refining: false) == Math.Max(8, 2 * whole),
            "a covered viewport releases the larger budget");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
