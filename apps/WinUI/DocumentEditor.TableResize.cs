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
    private sealed record EdgePoint(PageInfo Sheet, Point Location);
    private sealed class TablePress(EdgePoint start, PageClick click, Task<NativeTableResizeEdge?> lookup, double scale)
    {
        public EdgePoint Start { get; } = start;
        public PageClick Click { get; } = click;
        public Task<NativeTableResizeEdge?> Lookup { get; } = lookup;
        public double Scale { get; } = scale;
        public Point? Moved { get; set; }
        public bool Drawing => Click.Shape is not null || Click.Picture is not null;
    }

    private TablePress? tablePress;
    private EdgePoint? pendingEdgeHover;
    private (EdgePoint At, NativeTableResizeEdge? Edge)? edgeHover;
    private bool edgeHoverRunning;
    private Line? edgeGuide;

    private bool SameEdgePage(PageInfo a, PageInfo b) => a.Target == b.Target && a.FontGeneration == b.FontGeneration && a.Page == b.Page;

    private async Task<NativeTableResizeEdge?> ReadEdgeAsync(EdgePoint at)
    {
        try { return await worker.HitTableResizeEdgeAsync(at.Sheet, new(at.Location.X, at.Location.Y), Math.Min(32, 4 / ViewZoom), CancellationToken.None); }
        catch (Exception error) { Debug.WriteLine(error); return null; }
    }

    private void HoverTableEdge(Point canvas)
    {
        if (dragPointer is not null || !AcceptPageInput(canvas, out var sheet, out var location))
        {
            pendingEdgeHover = null;
            PageCanvas.SetTableResizeCursor(null);
            return;
        }
        var next = new EdgePoint(sheet, location);
        if (edgeHover is { } previous && SameEdgePage(previous.At.Sheet,sheet) &&
            Math.Abs(previous.At.Location.X-location.X)*ViewZoom<1 && Math.Abs(previous.At.Location.Y-location.Y)*ViewZoom<1)
        {
            pendingEdgeHover = null;
            PageCanvas.SetTableResizeCursor(previous.Edge?.Axis);
            return;
        }
        pendingEdgeHover = next;
        if (!edgeHoverRunning) _ = RefreshEdgeHoverAsync();
    }

    private async Task RefreshEdgeHoverAsync()
    {
        edgeHoverRunning = true;
        try
        {
            while (pendingEdgeHover is not null && dragPointer is null)
            {
                await Task.Delay(30);
                if (pendingEdgeHover is not { } at || dragPointer is not null) break;
                var hit = await ReadEdgeAsync(at);
                if (pendingEdgeHover != at || dragPointer is not null) continue;
                pendingEdgeHover = null;
                if (!IsCurrentTablePage(at.Sheet)) continue;
                edgeHover = (at,hit);
                PageCanvas.SetTableResizeCursor(hit?.Axis);
            }
        }
        finally { edgeHoverRunning = false; }
    }

    private void BeginTablePress(PageInfo sheet, Point location, PageClick click)
    {
        ClearTablePress();
        if (IsKeyPressed(Windows.System.VirtualKey.Shift) || IsKeyPressed(Windows.System.VirtualKey.Control) ||
            IsKeyPressed(Windows.System.VirtualKey.Menu)) return;
        var at = new EdgePoint(sheet, location);
        var lookup = edgeHover is { } cached && SameEdgePage(cached.At.Sheet,sheet) && cached.At.Location == location
            ? Task.FromResult(cached.Edge) : ReadEdgeAsync(at);
        var press = new TablePress(at,click,lookup,ViewZoom);
        tablePress = press;
        _ = ResolveTablePressAsync(press);
    }

    private async Task ResolveTablePressAsync(TablePress press)
    {
        var edge = await press.Lookup;
        if (!ReferenceEquals(tablePress,press)) return;
        if (edge is not null && !press.Drawing)
        {
            PageCanvas.SetTableResizeCursor(edge.Axis);
            if (press.Moved is Point moved) UpdateTableDrag(moved);
        }
        else
        {
            ClearTablePress();
            if (!press.Drawing && press.Moved is Point point &&
                AcceptPageInput(point, out var pageAt, out var location, extend: true))
                QueuePointerSelection(pageAt, location, extend: true);
        }
    }

    private int EdgeDelta(TablePress press, NativeTableResizeEdge edge, Point point)
    {
        if (continuousPages is not { } layout || !layout.TryGet(press.Start.Sheet.Page, out var placement)) return 0;
        double change = edge.Column ? point.X/press.Scale-placement.Left-press.Start.Location.X :
            point.Y/press.Scale-placement.Top-press.Start.Location.Y;
        return (int)Math.Round(Math.Clamp(change*75,edge.MinDelta,edge.MaxDelta));
    }

    private bool UpdateTableDrag(Point canvas)
    {
        if (tablePress is not { } press) return false;
        if (press.Drawing || PinchOwnsViewport || ViewZoom != press.Scale || !IsCurrentTablePage(press.Start.Sheet))
        {
            ClearTablePress();
            return false;
        }
        press.Moved = canvas;
        if (!press.Lookup.IsCompletedSuccessfully) return true;
        if (press.Lookup.Result is not { } edge) return false;
        StopPageDragScroll();
        PageCanvas.SetTableResizeCursor(edge.Axis);
        if (continuousPages is not { } layout || !layout.TryGet(press.Start.Sheet.Page, out var placement)) return true;
        if (edgeGuide is null)
        {
            edgeGuide = new Line { IsHitTestVisible = false, StrokeThickness = 2,
                Stroke = (Brush)DirectEditOverlay.Resources["DirectSelectionBrush"] };
            AutomationProperties.SetAutomationId(edgeGuide,"TableResizeGuide");
            PageCanvas.Children.Add(edgeGuide);
        }
        double coordinate=edge.Coordinate+EdgeDelta(press,edge,canvas)/75.0;
        edgeGuide.X1=(placement.Left+(edge.Column ? coordinate : edge.Start))*press.Scale;
        edgeGuide.X2=(placement.Left+(edge.Column ? coordinate : edge.End))*press.Scale;
        edgeGuide.Y1=(placement.Top+(edge.Column ? edge.Start : coordinate))*press.Scale;
        edgeGuide.Y2=(placement.Top+(edge.Column ? edge.End : coordinate))*press.Scale;
        return true;
    }

    private bool FinishTablePress(Point canvas, PageInfo sheet, Point location)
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
            int delta = EdgeDelta(press,edge,canvas);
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
        pendingEdgeHover = null;
        if (edgeGuide is not null) { PageCanvas.Children.Remove(edgeGuide); edgeGuide=null; }
        PageCanvas.SetTableResizeCursor(null);
    }
}
