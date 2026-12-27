namespace Rhwp.WinUI;

internal readonly record struct PagePlacement(uint Index, double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;
    public double Bottom => Top + Height;

    internal RenderRegion? ClipToViewport(ViewportOffset offset, double width, double height, double zoom,
        double horizontalInset, double margin)
    {
        double pageX = Left * zoom + horizontalInset;
        double pageY = Top * zoom;
        double horizontal = Math.Min(margin, 192);
        double left = Math.Max(offset.Left - horizontal, pageX);
        double top = Math.Max(offset.Top - margin, pageY);
        double right = Math.Min(offset.Left + width + horizontal, pageX + Width * zoom);
        double bottom = Math.Min(offset.Top + height + margin, pageY + Height * zoom);
        return right > left && bottom > top
            ? new RenderRegion((left - pageX) / zoom, (top - pageY) / zoom, (right - left) / zoom, (bottom - top) / zoom)
            : null;
    }

    public double ScrollLeft(double offset, double viewport, double scale)
    {
        double start = Left * scale;
        double end = Right * scale - viewport;
        return Math.Max(0, Math.Clamp(offset, Math.Min(start, end), Math.Max(start, end)));
    }
}

internal readonly record struct PageViewAnchor(uint Page, double X, double Y, double ScreenX, double ScreenY);

internal sealed class ContinuousPageLayout
{
    private readonly record struct Row(int First, int End, double Top, double Bottom, double Width);
    private const double Gap = 16;
    private readonly List<Row> rows = [];
    private PageInfo?[] measured = [];
    private PagePlacement[] placements = [];
    private double estimatedWidth;
    private double estimatedHeight;
    private double widestFittingRow;
    private double nextReflowWidth = double.PositiveInfinity;
    private DocumentTarget? target;
    private ulong fontGeneration;
    private ulong? layoutGeneration;
    private bool pageCountComplete;

    public double Width { get; private set; }
    public double Height { get; private set; }
    public double AvailableWidth { get; private set; }
    public ulong PlacementVersion { get; private set; }

    public double HorizontalInset(double scale, double viewportWidth) => Math.Max(0, (viewportWidth - Width * scale) / 2);

    public bool UpdateDocument(PageInfo page, double viewportWidth)
    {
        int count = checked((int)page.PageCount);
        bool replace = target?.DocumentId != page.Target.DocumentId ||
            layoutGeneration != page.LayoutGeneration || fontGeneration != page.FontGeneration;
        layoutGeneration = page.LayoutGeneration;
        pageCountComplete = page.PageCountComplete;
        target = page.Target;
        fontGeneration = page.FontGeneration;
        if (replace)
        {
            estimatedWidth = page.Width;
            estimatedHeight = page.Height;
            measured = [];
        }
        bool resized = placements.Length != count || replace;
        if (resized)
        {
            Array.Resize(ref measured, count);
            placements = new PagePlacement[count];
        }

        bool changed = count > 0 && Measure(page);
        if (resized || changed)
        {
            AvailableWidth = viewportWidth;
            Rebuild();
            return true;
        }
        return SetAvailableWidth(viewportWidth);
    }

    public bool SetAvailableWidth(double width)
    {
        AvailableWidth = width;
        // Resizing within these bounds leaves every sheet and tile exactly where it was.
        if (width >= widestFittingRow && width < nextReflowWidth)
            return false;
        Rebuild();
        return true;
    }

    public bool Matches(PageInfo page) =>
        target == page.Target && fontGeneration == page.FontGeneration && placements.Length == page.PageCount &&
        layoutGeneration == page.LayoutGeneration && pageCountComplete == page.PageCountComplete;

    public bool Measure(PageInfo page)
    {
        PageInfo? previous = measured[page.Page];
        measured[page.Page] = page;
        return (previous?.Width ?? estimatedWidth) != page.Width ||
            (previous?.Height ?? estimatedHeight) != page.Height;
    }

    public void Rebuild()
    {
        PlacementVersion++;
        Width = Height = widestFittingRow = 0;
        nextReflowWidth = double.PositiveInfinity;
        rows.Clear();
        for (int index = 0; index < placements.Length;)
        {
            int first = index;
            double top = index == 0 ? 0 : Height + Gap;
            double rowWidth = 0;
            while (index < placements.Length)
            {
                double width = measured[index]?.Width ?? estimatedWidth;
                double height = measured[index]?.Height ?? estimatedHeight;
                double left = index == first ? 0 : rowWidth + Gap;
                if (index != first && left + width > AvailableWidth)
                {
                    nextReflowWidth = Math.Min(nextReflowWidth, left + width);
                    break;
                }
                placements[index] = new((uint)index, left, top, width, height);
                Height = Math.Max(Height, top + height);
                rowWidth = left + width;
                index++;
            }
            if (rowWidth <= AvailableWidth)
                widestFittingRow = Math.Max(widestFittingRow, rowWidth);
            else
                nextReflowWidth = Math.Min(nextReflowWidth, rowWidth);
            Width = Math.Max(Width, rowWidth);
            rows.Add(new(first, index, top, Height, rowWidth));
        }
        // A single oversized sheet can require horizontal scrolling. Keep the
        // rows that do fit visible at the normal, unpanned reading position.
        foreach (Row row in rows)
            for (int i = row.First; i < row.End; i++)
                placements[i] = placements[i] with { Left = placements[i].Left + Math.Max(0, (widestFittingRow - row.Width) / 2) };
    }

    public bool TryGet(uint index, out PagePlacement placement)
    {
        if (index < placements.Length)
        {
            placement = placements[index];
            return true;
        }
        placement = default;
        return false;
    }

    public PageInfo? Measured(PageInfo current, uint index)
    {
        PageInfo? known = index < measured.Length ? measured[index] : null;
        return known?.Target == current.Target && known.FontGeneration == current.FontGeneration &&
            known.PageCount == current.PageCount && known.LayoutGeneration == current.LayoutGeneration &&
            known.PageCountComplete == current.PageCountComplete ? known : null;
    }

    public PageInfo Describe(PageInfo document, PagePlacement placement) =>
        Measured(document, placement.Index) ?? document with
        {
            Page = placement.Index, Width = placement.Width, Height = placement.Height,
            Section = placement.Index == document.Page ? document.Section : null,
        };

    private int RowAt(double y)
    {
        int low = 0;
        int high = rows.Count - 1;
        while (low < high)
        {
            int middle = low + (high - low + 1) / 2;
            if (rows[middle].Top > y)
                high = middle - 1;
            else
                low = middle;
        }
        return low;
    }

    public PagePlacement AtOffset(double y, uint preferredPage)
    {
        Row row = rows[RowAt(y)];
        return placements[preferredPage >= row.First && preferredPage < row.End ? (int)preferredPage : row.First];
    }

    public bool TryHit(double x, double y, out PagePlacement placement)
    {
        if (rows.Count > 0)
        {
            Row row = rows[RowAt(y)];
            for (int i = row.First; i < row.End; i++)
            {
                placement = placements[i];
                if (x < placement.Left) break;
                if (x < placement.Right && y >= row.Top && y < placement.Bottom) return true;
            }
        }
        placement = default;
        return false;
    }

    public PagePlacement NearestPage(double x, double y)
    {
        int row = RowAt(y);
        PagePlacement nearest = default;
        double best = double.PositiveInfinity;
        CheckRow(rows[row]);
        for (int i = row - 1; i >= 0 && Math.Pow(y - rows[i].Bottom, 2) <= best; i--)
            CheckRow(rows[i]);
        for (int i = row + 1; i < rows.Count && Math.Pow(rows[i].Top - y, 2) <= best; i++)
            CheckRow(rows[i]);
        return nearest;

        void CheckRow(Row candidate)
        {
            for (int i = candidate.First; i < candidate.End; i++)
            {
                PagePlacement sheet = placements[i];
                double dx = x - Math.Clamp(x, sheet.Left, sheet.Right);
                double dy = y - Math.Clamp(y, sheet.Top, sheet.Bottom);
                double distance = dx * dx + dy * dy;
                if (distance < best)
                {
                    best = distance;
                    nearest = sheet;
                }
            }
        }
    }

    public PageViewAnchor CaptureAnchor(ViewportOffset offset, double scale, double viewportWidth,
        double screenX, double screenY, PagePlacement? preferred = null)
    {
        double inset = HorizontalInset(scale, viewportWidth);
        double x = (offset.Left + screenX - inset) / scale;
        double y = (offset.Top + screenY) / scale;
        PagePlacement sheet = preferred ?? NearestPage(x, y);
        double localX = Math.Clamp(x - sheet.Left, 0, sheet.Width);
        double localY = Math.Clamp(y - sheet.Top, 0, sheet.Height);
        return new(sheet.Index, localX, localY, (sheet.Left + localX) * scale + inset - offset.Left,
            (sheet.Top + localY) * scale - offset.Top);
    }

    public ViewportOffset RestoreAnchor(PageViewAnchor anchor, double scale, double viewportWidth)
    {
        PagePlacement sheet = placements[Math.Min(anchor.Page, (uint)placements.Length - 1)];
        double inset = HorizontalInset(scale, viewportWidth);
        return new(Math.Max(0, (sheet.Left + Math.Min(sheet.Width, anchor.X)) * scale + inset - anchor.ScreenX),
            Math.Max(0, (sheet.Top + Math.Min(sheet.Height, anchor.Y)) * scale - anchor.ScreenY));
    }

    public PagePlacement NearestPage(double y)
    {
        PagePlacement above = AtOffset(y);
        return y >= above.Bottom && TryGet(above.Index + 1, out PagePlacement below) &&
            below.Top - y <= y - above.Bottom ? below : above;
    }

    public IEnumerable<PagePlacement> Intersecting(double top, double bottom)
    {
        if (rows.Count == 0 || top >= bottom)
            yield break;
        for (int index = rows[RowAt(top)].First; index < placements.Length; index++)
        {
            PagePlacement placement = placements[index];
            if (placement.Top >= bottom)
                yield break;
            if (placement.Bottom > top)
                yield return placement;
        }
    }
}
