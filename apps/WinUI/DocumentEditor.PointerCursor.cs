using System.Diagnostics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private sealed record PageHover(EdgePoint At, NativeTableResizeEdge? Edge, InputSystemCursorShape? Cursor);
    private EdgePoint? pendingPageHover;
    private PageHover? lastPageHover;
    private Point? hoverViewportPoint;
    private bool resolvingPageHover;

    private void OnPagePointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType == PointerDeviceType.Mouse && dragPointer is null &&
            pictureResizeDrag is null && ReferenceEquals(args.OriginalSource, PageCanvas))
            ClearPageHover();
    }

    private void ClearPageHover()
    {
        hoverViewportPoint = null;
        pendingPageHover = null;
        lastPageHover = null;
        PageCanvas.SetPageCursor(null);
    }

    private void SetPictureGripCursor(PictureGrip grip)
    {
        pendingPageHover = null;
        hoverViewportPoint = null;
        PageCanvas.SetPageCursor((grip.X, grip.Y) switch {
            (0, 0) => InputSystemCursorShape.SizeAll,
            (0, _) => InputSystemCursorShape.SizeNorthSouth,
            (_, 0) => InputSystemCursorShape.SizeWestEast,
            _ when grip.X == grip.Y => InputSystemCursorShape.SizeNorthwestSoutheast,
            _ => InputSystemCursorShape.SizeNortheastSouthwest,
        });
    }

    private void UpdateMouseHover(PointerRoutedEventArgs args)
    {
        if (!editorWindowActive || args.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        if (pictureResizeDrag?.Grip is { } moving) { SetPictureGripCursor(moving); return; }
        if (args.OriginalSource is FrameworkElement { Tag: PictureGrip grip }) { SetPictureGripCursor(grip); return; }
        hoverViewportPoint = args.GetCurrentPoint(PageScroll).Position;
        RefreshHoverAtViewportPoint();
    }

    private void RefreshHoverAtViewportPoint()
    {
        if (hoverViewportPoint is not Point point || !editorWindowActive || OutsidePageViewport(point) ||
            point.X < 0 || point.X > PageScroll.ViewportWidth ||
            !AcceptPageInput(PageScroll.TransformToVisual(PageCanvas).TransformPoint(point), out var sheet, out var location))
        {
            ClearPageHover();
            return;
        }
        if (lastPageHover is { } hit && SameEdgePage(hit.At.Sheet, sheet) && hit.At.Scale == ViewZoom &&
            Math.Abs(hit.At.Location.X - location.X) * ViewZoom < 1 &&
            Math.Abs(hit.At.Location.Y - location.Y) * ViewZoom < 1)
        {
            pendingPageHover = null;
            PageCanvas.SetPageCursor(hit.Cursor);
            return;
        }

        pendingPageHover = new EdgePoint(sheet, location, ViewZoom);
        if (!resolvingPageHover) _ = ResolvePageHoverAsync();
    }

    private async Task ResolvePageHoverAsync()
    {
        resolvingPageHover = true;
        try
        {
            while (pendingPageHover is not null)
            {
                // Coalesce physical packets before consulting the ABI. Never queue a
                // second hover or reset the displayed cursor while the worker is busy.
                await Task.Delay(30);
                if (pendingPageHover is not { } at) break;
                if (directQueueRunning)
                {
                    await pendingDirectEdits;
                    if (ReferenceEquals(pendingPageHover, at)) RefreshHoverAtViewportPoint();
                    continue;
                }
                if (!Current(at)) { pendingPageHover = null; break; }
                try
                {
                    var token = CancellationToken.None;
                    var p = at.Location;
                    var drawing = await worker.GetDrawingObjectAtAsync(at.Sheet, p.X, p.Y,
                        pictureLimits is { MaxDimension: > 0 }, token);
                    if (!Current(at)) continue;
                    NativeTableResizeEdge? edge = drawing is null ? await ReadEdgeAsync(at) : null;
                    if (!Current(at)) continue;
                    InputSystemCursorShape? cursor = edge is null ? null : DocumentCanvas.TableCursorShape(edge.Axis);
                    if (edge is null && drawing?.Picture is null && drawing?.Equation is null && (drawing?.Shape is not { } shape ||
                        worker.ShapeTextAvailable && IsShapeInterior(shape, p)))
                    {
                        var text = await worker.HitTestAsync(at.Sheet, p.X, p.Y, token);
                        if (!Current(at)) continue;
                        if (text?.Caret?.Page != at.Sheet.Page && drawing is null &&
                            await worker.SelectTableCellsAsync(at.Sheet, token, point: new(p.X, p.Y)) is { } cell && Current(at))
                        {
                            var caret = await TryGetCellCaretAsync(at.Sheet, cell.Focus, token);
                            text = new TextHit(cell.Focus, caret);
                        }
                        if (text?.Caret is { Height: > 0 } target && target.Page == at.Sheet.Page &&
                            (drawing?.Shape is { } owner ? owner.Address.OwnsText(text.Position) :
                             target.CellBounds is { } box && p.X >= box.X && p.X <= box.X + box.Width &&
                             p.Y >= box.Y && p.Y <= box.Y + box.Height || p.Y >= target.Y && p.Y <= target.Y + target.Height))
                        {
                            cursor = InputSystemCursorShape.IBeam;
                            // A protected table can still be selected by its outline even when its cells cannot resize.
                            if (drawing is null && target.CellBounds is { } bounds &&
                                Math.Min(Math.Min(Math.Abs(p.X - bounds.X), Math.Abs(p.X - bounds.X - bounds.Width)),
                                    Math.Min(Math.Abs(p.Y - bounds.Y), Math.Abs(p.Y - bounds.Y - bounds.Height))) <= 4 / at.Scale &&
                                await worker.HitTestTableBorderAsync(at.Sheet, new(p.X, p.Y), Math.Min(32, 4 / at.Scale), token)
                                    is not null)
                                cursor = null;
                        }
                    }
                    if (!Current(at)) continue;
                    lastPageHover = new(at, edge, cursor);
                    pendingPageHover = null;
                    PageCanvas.SetPageCursor(cursor);
                }
                catch (Exception error)
                {
                    Debug.WriteLine(error);
                    if (ReferenceEquals(pendingPageHover, at)) pendingPageHover = null;
                }
            }
        }
        finally { resolvingPageHover = false; }

        bool Current(EdgePoint at) => ReferenceEquals(pendingPageHover, at) && editorWindowActive &&
            dragPointer is null && pictureResizeDrag is null && !directQueueRunning && !HasActiveComposition &&
            !PinchOwnsViewport && at.Scale == ViewZoom && IsCurrentTablePage(at.Sheet);
    }
}
