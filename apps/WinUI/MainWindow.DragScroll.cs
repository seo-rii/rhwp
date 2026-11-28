using Microsoft.UI.Dispatching;
using Windows.Foundation;

namespace Rhwp.WinUI;

public sealed partial class MainWindow
{
    private DispatcherQueueTimer? dragScrollTimer;
    private Point? dragScrollPointer;

    private bool CanScrollPageDrag => dragPointer is not null && editorWindowActive && CanQueueDirectEdit &&
        !PinchOwnsViewport && !HasActiveComposition && PageScroll.ViewportHeight > 0;

    private bool OutsidePageViewport(Point pointer) => pointer.Y < 0 || pointer.Y > PageScroll.ViewportHeight;

    private void TrackPageDragScroll(Point pointer)
    {
        if (!CanScrollPageDrag || !OutsidePageViewport(pointer))
        {
            StopPageDragScroll();
            return;
        }

        dragScrollPointer = pointer;
        if (dragScrollTimer is null)
        {
            dragScrollTimer = DispatcherQueue.CreateTimer();
            dragScrollTimer.Interval = TimeSpan.FromMilliseconds(32);
            dragScrollTimer.Tick += OnPageDragScrollTick;
        }
        if (!dragScrollTimer.IsRunning)
            dragScrollTimer.Start();
    }

    private void StopPageDragScroll()
    {
        dragScrollTimer?.Stop();
        dragScrollPointer = null;
    }

    private void OnPageDragScrollTick(DispatcherQueueTimer sender, object args)
    {
        if (!CanScrollPageDrag || dragScrollPointer is not Point pointer || !OutsidePageViewport(pointer))
        {
            StopPageDragScroll();
            return;
        }

        // The press is resolved by the native edit queue. A press on a picture
        // or a point without selectable content has no selection anchor.
        if (dragAnchor is null)
            return;

        double distance = pointer.Y < 0 ? pointer.Y : pointer.Y - PageScroll.ViewportHeight;
        double step = Math.CopySign(Math.Clamp(Math.Abs(distance) * 0.45, 4, 56), distance);
        double top = PageScroll.VerticalOffset;
        double next = Math.Clamp(top + step, 0, PageScroll.ScrollableHeight);
        if (next == top)
        {
            sender.Stop();
            return;
        }

        PageScroll.ChangeView(null, next, null, disableAnimation: true);
    }

    private Point PageDragEdgePoint(Point pointer)
    {
        double bottom = Math.Max(0, PageScroll.ViewportHeight - 1);
        var edge = new Point(pointer.X, Math.Clamp(pointer.Y, 0, bottom));
        return PageScroll.TransformToVisual(PageCanvas).TransformPoint(edge);
    }

    private void UpdateScrolledDragSelection()
    {
        if (dragScrollPointer is Point pointer && CanScrollPageDrag && dragAnchor is not null &&
            AcceptPageInput(PageDragEdgePoint(pointer), out PageInfo current, out Point location, extend: true))
            QueuePointerSelection(current, location, extend: true);
    }
}
