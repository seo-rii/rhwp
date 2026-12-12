using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Windows.Foundation;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private DispatcherQueueTimer? dragScrollTimer;
    private Point? dragScrollPointer;

    private bool CanScrollPageDrag => dragPointer is not null && editorWindowActive && CanQueueDirectEdit &&
        !PinchOwnsViewport && !HasActiveComposition && PageScroll.ViewportHeight > 0;

    private bool OutsidePageViewport(Point pointer) => pointer.Y < 0 || pointer.Y > PageScroll.ViewportHeight;

    private void StartPageDragScroll()
    {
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

    private void CancelPageDrag()
    {
        ClearTablePress();
        StopPageDragScroll();
        if (dragPointer is null)
            return;

        dragPointer = null;
        lastPageClick = null;
        dragVersion++;
        PageCanvas.ReleasePointerCaptures();
        RefreshFormattingActions();
    }

    private void OnPageDragScrollTick(DispatcherQueueTimer sender, object args)
    {
        if (!CanScrollPageDrag)
        {
            CancelPageDrag();
            return;
        }

        if (!IsPrimaryMouseButtonPressed())
        {
            // A release outside the top-level window may never route to the canvas.
            Point? edge = dragScrollPointer;
            CancelPageDrag();
            if (edge is Point released &&
                AcceptPageInput(PageDragEdgePoint(released), out PageInfo current, out Point location, extend: true))
                QueuePointerSelection(current, location, extend: true, final: true);
            return;
        }

        // WinUI's capture can remain local to its XAML island. Read the desktop
        // pointer after the press so crossing the window frame still scrolls.
        if (!TryGetDragDesktopPoint(out Point rootPosition) || !ContinueTextDrag(rootPosition))
            return;
        Point pointer = Root.TransformToVisual(PageScroll).TransformPoint(rootPosition);
        if (!OutsidePageViewport(pointer) || dragAnchor is null)
        {
            dragScrollPointer = null;
            return;
        }

        bool entered = dragScrollPointer is null;
        dragScrollPointer = pointer;
        if (entered)
            UpdateScrolledDragSelection();

        double distance = pointer.Y < 0 ? pointer.Y : pointer.Y - PageScroll.ViewportHeight;
        double step = Math.CopySign(Math.Clamp(Math.Abs(distance) * 0.45, 4, 56), distance);
        double top = PageScroll.VerticalOffset;
        double next = Math.Clamp(top + step, 0, PageScroll.ScrollableHeight);
        if (next != top)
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

    private bool TryGetDragDesktopPoint(out Point point)
    {
        point = default;
        if (Root.XamlRoot is not { RasterizationScale: > 0 } root || !GetCursorPos(out DragScreenPoint pixels) ||
            !ScreenToClient(Win32Interop.GetWindowFromWindowId(AppWindow.Id), ref pixels))
            return false;

        point = new Point(pixels.X / root.RasterizationScale, pixels.Y / root.RasterizationScale);
        return true;
    }

    private static bool IsPrimaryMouseButtonPressed()
    {
        const int swappedButtons = 23;
        const int leftButton = 0x01;
        const int rightButton = 0x02;
        return GetAsyncKeyState(GetSystemMetrics(swappedButtons) == 0 ? leftButton : rightButton) < 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DragScreenPoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out DragScreenPoint position);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(nint window, ref DragScreenPoint position);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetrics(int index);
}
