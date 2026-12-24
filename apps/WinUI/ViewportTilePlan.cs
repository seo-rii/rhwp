namespace Rhwp.WinUI;

internal sealed class ViewportTilePlan
{
    internal readonly record struct View(ulong PlacementVersion, DocumentTarget Target,
        ulong FontGeneration, ViewportOffset Offset, double Width, double Height, double Zoom,
        double Scale, int ScrollDirection, bool Moving);

    internal sealed record TileWork(PagePlacement Placement, PageTile Tile, PageViewport Viewport,
        bool Visible, double Distance)
    {
        internal bool ContainsCaret(PageCaret caret) => Placement.Index == caret.Page &&
            Tile == PageTile.AtCaret(caret, Viewport.Scale, Placement.Width, Placement.Height);
    }

    internal const int PrefetchTiles = 8;
    private readonly View view;
    private readonly uint? priorityPage;
    private readonly PageCaret? caret;
    private readonly TileWork[] tiles;
    private int next;

    internal ILookup<uint, TileWork> ByPage { get; }
    internal int VisibleTileCount { get; }
    internal bool IsMoving => view.Moving;

    internal ViewportTilePlan(ContinuousPageLayout layout, View view, uint? priorityPage, PageCaret? caret)
    {
        this.view = view;
        this.priorityPage = priorityPage;
        this.caret = caret;
        var visible = new List<TileWork>();
        var ahead = view.Moving ? null : new List<TileWork>();
        double margin = view.Moving ? 0 : PrefetchMargin(view.Height);
        double top = view.Offset.Top / view.Zoom;
        double bottom = (view.Offset.Top + view.Height) / view.Zoom;
        double centerY = (top + bottom) / 2;
        double inset = layout.HorizontalInset(view.Zoom, view.Width);
        double centerX = (view.Offset.Left + view.Width / 2 - inset) / view.Zoom;
        foreach (PagePlacement placement in layout.Intersecting(top - margin / view.Zoom, bottom + margin / view.Zoom))
        {
            if (placement.ClipToViewport(view.Offset, view.Width, view.Height, view.Zoom, inset, margin) is not { } near)
                continue;

            RenderRegion? shown = view.Moving ? near :
                placement.ClipToViewport(view.Offset, view.Width, view.Height, view.Zoom, inset, 0);
            foreach (PageTile tile in PageTile.Intersecting(near, view.Scale))
            {
                PageViewport viewport = tile.Viewport(placement.Width, placement.Height, view.Scale, view.Zoom);
                RenderRegion area = viewport.Region;
                if (area.Width <= 0 || area.Height <= 0)
                    continue;

                bool onScreen = shown is not null && PageTile.Overlaps(shown, area);
                double x = placement.Left + area.X + area.Width / 2;
                double y = placement.Top + area.Y + area.Height / 2;
                double distance = Math.Abs(x - centerX) + Math.Abs(y - centerY);
                if (!onScreen && Math.Sign(y - centerY) == view.ScrollDirection)
                    distance *= 0.65;
                (onScreen ? visible : ahead)?.Add(new TileWork(placement, tile, viewport, onScreen, distance));
            }
        }

        VisibleTileCount = visible.Count;
        var visibleInOrder = visible.OrderByDescending(item => caret is not null && item.ContainsCaret(caret))
            .ThenByDescending(item => item.Placement.Index == priorityPage)
            .ThenBy(item => item.Distance);
        tiles = ahead is null ? visibleInOrder.ToArray() :
            visibleInOrder.Concat(ahead.OrderBy(item => item.Distance).Take(PrefetchTiles)).ToArray();
        ByPage = tiles.ToLookup(item => item.Placement.Index);
    }

    // A priority can be consumed while this viewport is still settling.
    // Keep its ordering unless a new caret or explicit destination arrives.
    internal bool Matches(View current, uint? priority, PageCaret? editCaret) =>
        view == current && (priority is null || priority == priorityPage) && (editCaret is null || editCaret == caret);

    internal TileWork? NextMissing(Func<TileWork, bool> covers)
    {
        while (next < tiles.Length)
        {
            TileWork item = tiles[next];
            if (!covers(item))
                return item;
            next++;
        }
        return null;
    }

    internal static double PrefetchMargin(double height) => Math.Clamp(height * 0.75, 192, 640);
}

/// Bounds the tiles of earlier scales that stay on screen until new tiles cover them.
internal struct ScaleFallback
{
    private const int MinTiles = 8;
    private int largest;

    // Keep at least one viewport of old rasters while the new tiles arrive. Zooming
    // out needs fewer tiles than are on screen, so count both. A second viewport
    // allows another gesture to begin during that refinement.
    internal int Budget(int painted, int planned, bool refining)
    {
        largest = Math.Max(refining ? largest : 0, Math.Max(painted, planned));
        return Math.Max(MinTiles, 2 * largest);
    }
}
