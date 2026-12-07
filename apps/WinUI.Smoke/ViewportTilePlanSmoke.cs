using Rhwp.WinUI;

internal static class ViewportTilePlanSmoke
{
    internal static void Run()
    {
        var layout = new ContinuousPageLayout();
        var document = new PageInfo(new DocumentTarget(7, 12), 3, 0, 140, 794, 1123);
        const double zoom = 0.25;
        const double width = 1180;
        const double height = 720;
        layout.UpdateDocument(document, width / zoom);
        var view = new ViewportTilePlan.View(layout.PlacementVersion, document.Target,
            document.FontGeneration, new ViewportOffset(0, 0), width, height, zoom, 1.5 * zoom, 1, Moving: true);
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

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
