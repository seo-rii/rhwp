using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private sealed record EdgePoint(PageInfo Sheet, Point Location, double Scale);
    private sealed class TablePress(EdgePoint start, PageClick click, Task<NativeTableResizeEdge?> lookup, double scale, Size threshold)
    {
        public EdgePoint Start { get; } = start;
        public PageClick Click { get; } = click;
        public Task<NativeTableResizeEdge?> Lookup { get; } = lookup;
        public double Scale { get; } = scale;
        public Size Threshold { get; } = threshold;
        public Point? Moved { get; set; }
        public bool MeasuringCell { get; set; }
        public (double Units, int Direction)? OriginalSize { get; set; }
        public bool Drawing => Click.Shape is not null || Click.Picture is not null;
    }

    private TablePress? tablePress;
    private Line? edgeGuide;
    private Border? edgeFeedback;

    private bool SameEdgePage(PageInfo a, PageInfo b) => a.Target == b.Target && a.FontGeneration == b.FontGeneration && a.Page == b.Page;

    private async Task<NativeTableResizeEdge?> ReadEdgeAsync(EdgePoint at)
    {
        try { return await worker.HitTableResizeEdgeAsync(at.Sheet, new(at.Location.X, at.Location.Y), Math.Min(32, 4 / at.Scale), CancellationToken.None); }
        catch (Exception error) { Debug.WriteLine(error); return null; }
    }

    private void BeginTablePress(PageInfo sheet, Point location, PageClick click)
    {
        ClearTablePress();
        if (IsKeyPressed(Windows.System.VirtualKey.Shift) || IsKeyPressed(Windows.System.VirtualKey.Control) ||
            IsKeyPressed(Windows.System.VirtualKey.Menu)) return;
        var at = new EdgePoint(sheet, location, ViewZoom);
        var lookup = lastPageHover is { } cached && cached.At == at
            ? Task.FromResult(cached.Edge) : ReadEdgeAsync(at);
        double dpiScale = Root.XamlRoot?.RasterizationScale ?? 1;
        uint dpi = (uint)Math.Round(96 * dpiScale);
        var threshold = new Size(Math.Max(1, GetSystemMetricsForDpi(DragWidthMetric, dpi)) / dpiScale,
            Math.Max(1, GetSystemMetricsForDpi(DragHeightMetric, dpi)) / dpiScale);
        var press = new TablePress(at, click, lookup, ViewZoom, threshold);
        tablePress = press;
        _ = ResolveTablePressAsync(press);
    }

    private async Task ResolveTablePressAsync(TablePress press)
    {
        var edge = await press.Lookup;
        if (!ReferenceEquals(tablePress,press)) return;
        if (edge is not null && !press.Drawing)
        {
            PageCanvas.SetPageCursor(DocumentCanvas.TableCursorShape(edge.Axis));
            if (press.Moved is Point moved) UpdateTableDrag(moved);
        }
        else
        {
            ClearTablePress();
            if (!press.Drawing && press.Moved is Point point &&
                AcceptPageInput(Root.TransformToVisual(PageCanvas).TransformPoint(point), out var pageAt,
                    out var location, extend: true))
                QueuePointerSelection(pageAt, location, extend: true);
        }
    }

    private static int EdgeDelta(TablePress press, NativeTableResizeEdge edge, Point rootPoint)
    {
        double travel = edge.Column ? rootPoint.X - press.Click.Origin.X : rootPoint.Y - press.Click.Origin.Y;
        return TableResizeMotion.Delta(travel, edge.Column ? press.Threshold.Width : press.Threshold.Height,
            press.Scale, edge.MinDelta, edge.MaxDelta);
    }

    private bool UpdateTableDrag(Point rootPoint)
    {
        if (tablePress is not { } press) return false;
        if (press.Drawing || PinchOwnsViewport || ViewZoom != press.Scale || !IsCurrentTablePage(press.Start.Sheet))
        {
            ClearTablePress();
            return false;
        }
        press.Moved = rootPoint;
        if (!press.Lookup.IsCompletedSuccessfully) return true;
        if (press.Lookup.Result is not { } edge) return false;
        int delta = EdgeDelta(press, edge, rootPoint);
        if (delta == 0 && edgeGuide is null) return true;
        StopPageDragScroll();
        PageCanvas.SetPageCursor(DocumentCanvas.TableCursorShape(edge.Axis));
        if (continuousPages is not { } layout || !layout.TryGet(press.Start.Sheet.Page, out var placement)) return true;
        if (edgeGuide is null)
        {
            edgeGuide = new Line { IsHitTestVisible = false, StrokeThickness = 2,
                Stroke = (Brush)DirectEditOverlay.Resources["DirectSelectionBrush"] };
            AutomationProperties.SetAutomationId(edgeGuide,"TableResizeGuide");
            PageCanvas.Children.Add(edgeGuide);
        }
        // GetCurrentPoint(PageCanvas) and its children use untransformed canvas
        // coordinates. ScrollViewer applies native pinch zoom exactly once.
        Point canvas = Root.TransformToVisual(PageCanvas).TransformPoint(rootPoint);
        double coordinate = edge.Coordinate + delta / 75.0;
        edgeGuide.X1 = (placement.Left + (edge.Column ? coordinate : edge.Start)) * zoom;
        edgeGuide.X2 = (placement.Left + (edge.Column ? coordinate : edge.End)) * zoom;
        edgeGuide.Y1 = (placement.Top + (edge.Column ? edge.Start : coordinate)) * zoom;
        edgeGuide.Y2 = (placement.Top + (edge.Column ? edge.End : coordinate)) * zoom;
        ShowTableResizeFeedback(press, edge, delta, canvas);
        if (!press.MeasuringCell)
        {
            press.MeasuringCell = true;
            _ = ReadResizeCellSizeAsync(press, edge);
        }
        return true;
    }

    private async Task ReadResizeCellSizeAsync(TablePress press, NativeTableResizeEdge edge)
    {
        try
        {
            var token = CancellationToken.None;
            var cells = await worker.SelectTableCellsAsync(press.Start.Sheet, token, edge.Position, edge.Position);
            if (!ReferenceEquals(tablePress, press) || cells is null) return;
            var box = cells.Bounds.FirstOrDefault(b => edge.Column
                ? b.Y <= press.Start.Location.Y && press.Start.Location.Y <= b.Y + b.Height
                : b.X <= press.Start.Location.X && press.Start.Location.X <= b.X + b.Width);
            if (box is null || !cellAppearanceAvailable) return;
            var appearance = await worker.ReadCellAppearanceAsync(press.Start.Sheet.Target,
                new(new(edge.Position, edge.Position), false), token);
            if (!ReferenceEquals(tablePress, press) || !appearance.Values.TryGetProperty(edge.Column ? "width" : "height",
                out var value) || !value.TryGetDouble(out double units)) return;
            double start = edge.Column ? box.X : box.Y;
            double extent = edge.Column ? box.Width : box.Height;
            // Native starts a row resize at its painted height when text expanded the stored minimum.
            double painted = Math.Round(extent * 75);
            if (!edge.Column && painted > units + 1) units = painted;
            int direction = Math.Abs(edge.Coordinate - start) < Math.Abs(edge.Coordinate - start - extent) ? -1 : 1;
            press.OriginalSize = (units, direction);
            if (press.Moved is Point last) UpdateTableDrag(last);
        }
        catch (Exception error) { Debug.WriteLine(error); } // The exact clamped delta remains visible.
    }

    private void ShowTableResizeFeedback(TablePress press, NativeTableResizeEdge edge, int delta, Point canvas)
    {
        if (edgeFeedback is null)
        {
            var label = new TextBlock { Foreground = (Brush)DirectEditOverlay.Resources["ResizeFeedbackForeground"],
                FontSize = 12 };
            edgeFeedback = new Border { Child = label, IsHitTestVisible = false, CornerRadius = new(4),
                Padding = new Thickness(7, 3, 7, 3), Background = (Brush)DirectEditOverlay.Resources["ResizeFeedbackBackground"] };
            AutomationProperties.SetAutomationId(label, "TableResizeMeasurement");
            PageCanvas.Children.Add(edgeFeedback);
        }
        var text = (TextBlock)edgeFeedback.Child;
        string axis = edge.Column ? "열 너비" : "행 높이";
        const double mmPerUnit = 25.4 / 7200;
        string value = press.OriginalSize is { } size
            ? $"{axis} {(size.Units + size.Direction * delta) * mmPerUnit:F1} mm"
            : $"{(edge.Column ? "세로 경계" : "가로 경계")} {delta * mmPerUnit:+0.0;-0.0;0.0} mm";
        if (text.Text != value) text.Text = value;

        // Keep the readout away from the edge and inside the visible editor at any DPI.
        var screen = PageCanvas.TransformToVisual(PageScroll).TransformPoint(canvas);
        double factor = PageScroll.ZoomFactor;
        edgeFeedback.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double width = edgeFeedback.DesiredSize.Width * factor, height = edgeFeedback.DesiredSize.Height * factor;
        double x = screen.X + 14 + width <= PageScroll.ViewportWidth ? screen.X + 14 : screen.X - width - 14;
        double y = screen.Y + 14 + height <= PageScroll.ViewportHeight ? screen.Y + 14 : screen.Y - height - 14;
        var local = PageScroll.TransformToVisual(PageCanvas).TransformPoint(new Point(Math.Max(0, x), Math.Max(0, y)));
        Canvas.SetLeft(edgeFeedback, local.X);
        Canvas.SetTop(edgeFeedback, local.Y);
    }

    private bool FinishTablePress(Point rootPoint, PageInfo sheet, Point location)
    {
        var press = tablePress;
        ClearTablePress();
        if (press is null || press.Drawing || (press.Lookup.IsCompletedSuccessfully && press.Lookup.Result is null)) return false;
        _ = EnqueueDirectEdit(async () =>
        {
            var edge = await press.Lookup;
            if (press.Drawing || edge is null)
            {
                await MovePointerSelectionAsync(sheet,location,extend:true);
                return;
            }
            if (!IsCurrentTablePage(press.Start.Sheet) || PinchOwnsViewport || ViewZoom != press.Scale) return;
            // A release can route after the toolbar appeared or the page scrolled.
            // Require an actual held move and a nonzero final size on this axis.
            if (press.Moved is not Point moved || EdgeDelta(press, edge, moved) == 0) return;
            int delta = EdgeDelta(press, edge, rootPoint);
            if (delta == 0) return;
            var token = CancellationToken.None;
            if (editorInfo is not { Editing:true } editing || editing.Target != press.Start.Sheet.Target)
                editorInfo = await worker.BeginEditAsync(press.Start.Sheet.Target,new(edge.Position,edge.Position),token);
            var change = await worker.ResizeTableEdgeAsync(press.Start.Sheet,edge,delta,token);
            if (!change.Outcome.DocumentChanged) return;
            await RefreshEditedPageAsync(press.Start.Sheet,change);
            if (directEditing) await UpdateDirectGeometryAsync(followCaret:false);
            StatusText.Text = edge.Column ? "열 너비를 조절했습니다." : "행 높이를 조절했습니다.";
        });
        return true;
    }

    private void ClearTablePress()
    {
        tablePress = null;
        pendingPageHover = null;
        if (edgeGuide is not null) { PageCanvas.Children.Remove(edgeGuide); edgeGuide = null; }
        if (edgeFeedback is not null) { PageCanvas.Children.Remove(edgeFeedback); edgeFeedback = null; }
    }
}
