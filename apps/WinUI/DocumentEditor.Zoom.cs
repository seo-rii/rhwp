using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private enum ZoomFitMode { Width, Page }

    private ZoomFitMode? zoomFitMode;
    private bool fitResizeScheduled;
    private ulong zoomRequest;
    private readonly PinchZoomState pinchZoom = new();
    private float? requestedNativeZoom;
    private PageViewAnchor? requestedZoomAnchor;
    private Point? pinchFocalPoint;
    private double ViewZoom => zoom * pinchZoom.Scale;
    private bool PinchOwnsViewport => pinchZoom.OwnsViewport || PageScroll.ZoomFactor != pinchZoom.Scale ||
        (requestedNativeZoom is float requested && PageScroll.ZoomFactor != requested);

    private void OnZoomOutClicked(object sender, RoutedEventArgs args) => ZoomTo(ViewZoom / 1.25);
    private void OnZoomInClicked(object sender, RoutedEventArgs args) => ZoomTo(ViewZoom * 1.25);
    private void OnActualSizeClicked(object sender, RoutedEventArgs args) => ZoomTo(1);

    private void OnZoomAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (FocusManager.GetFocusedElement(Root.XamlRoot) is Microsoft.UI.Xaml.Controls.TextBox focused &&
            focused != DirectInput)
            return;

        args.Handled = TryZoomFromKey(sender.Key);
    }

    private bool TryZoomFromKey(VirtualKey key)
    {
        if (!DocumentActionsAvailable || page is null || PinchOwnsViewport)
            return false;

        double? next = key switch
        {
            VirtualKey.Up or VirtualKey.Right or VirtualKey.Add => ViewZoom * 1.25,
            VirtualKey.Down or VirtualKey.Left or VirtualKey.Subtract => ViewZoom / 1.25,
            VirtualKey.Number0 or VirtualKey.NumberPad0 => 1,
            _ => null,
        };
        if (next is not double value)
            return false;

        ZoomTo(value);
        return true;
    }

    private void OnViewChanging(object? sender, ScrollViewerViewChangingEventArgs args)
    {
        // When the compositor scales about a point, its offsets change by that
        // point's distance from the content origin times the change in scale.
        var next = args.NextView;
        double ratio = next.ZoomFactor / (double)PageScroll.ZoomFactor;
        if (pinchFocalPoint is null && requestedNativeZoom is null && continuousPages is { } layout &&
            suspendedView is null && Math.Abs(ratio - 1) > 0.001)
        {
            double width = PageScroll.ViewportWidth;
            double before = layout.HorizontalInset(zoom * PageScroll.ZoomFactor, width);
            double after = layout.HorizontalInset(zoom * next.ZoomFactor, width);
            pinchFocalPoint = new Point(
                Math.Clamp((next.HorizontalOffset - after - (PageScroll.HorizontalOffset - before) * ratio) / (ratio - 1), 0, width),
                Math.Clamp((next.VerticalOffset - PageScroll.VerticalOffset * ratio) / (ratio - 1), 0, PageScroll.ViewportHeight));
        }
        ObservePinchScale(args.NextView.ZoomFactor);
    }

    private void ObservePinchScale(float factor)
    {
        if (closing || suspendedView is not null || !pinchZoom.ObserveScale(factor))
            return;
        if (requestedNativeZoom is null)
            zoomRequest++;
        InvalidateKeyboardViewport();
        CancelPictureResize();
        renderRequest?.Cancel();
    }

    private bool HandleGestureZoom(bool isIntermediate)
    {
        if (closing)
            return true;

        float factor = PageScroll.ZoomFactor;
        ObservePinchScale(factor);
        if (!pinchZoom.OwnsViewport)
        {
            if (!isIntermediate && requestedNativeZoom == factor)
            {
                requestedNativeZoom = null;
                requestedZoomAnchor = null;
            }
            return false;
        }
        if (isIntermediate)
            return true;

        bool changed = pinchZoom.Settle(factor);
        if (changed && requestedNativeZoom != factor)
            zoomFitMode = null;
        PageViewAnchor? anchor = requestedNativeZoom == factor ? requestedZoomAnchor : null;
        requestedNativeZoom = null;
        requestedZoomAnchor = null;
        if (changed)
        {
            UpdateNativeZoomLimits();
            if (continuousPages is { } layout && layout.TryGet(0, out _))
            {
                if (anchor is null && pinchFocalPoint is { } focus)
                    anchor = layout.CaptureAnchor(CurrentViewportOffset, ViewZoom, PageScroll.ViewportWidth, focus.X, focus.Y);
                ReflowViewport(layout, anchor);
            }
            RefreshViewportOverlays(page);
            RefreshButtons();
        }
        pinchFocalPoint = null;
        // ViewChanged handles the final pan and schedules tiles at ViewZoom.
        // The page visuals and their compositor transform stay in place.
        return false;
    }

    private void ResetDocumentZoom(double documentZoom)
    {
        pinchFocalPoint = null;
        requestedZoomAnchor = null;
        zoom = documentZoom;
        pinchZoom.Settle(PageScroll.ZoomFactor);
        // A different document has its own canvas scale. Normalize the native
        // transform while the previous document's canvas is empty.
        if (pinchZoom.Scale != 1)
        {
            requestedNativeZoom = 1;
            PageScroll.MinZoomFactor = Math.Min(PageScroll.MinZoomFactor, 1f);
            PageScroll.MaxZoomFactor = Math.Max(PageScroll.MaxZoomFactor, 1f);
            if (!PageScroll.ChangeView(0, 0, 1f, disableAnimation: true))
            {
                requestedNativeZoom = null;
                pinchZoom.Settle(PageScroll.ZoomFactor);
                zoom = documentZoom / pinchZoom.Scale;
            }
        }
        UpdateNativeZoomLimits();
    }

    private void UpdateNativeZoomLimits()
    {
        PageScroll.MaxZoomFactor = (float)(MaxZoom / zoom);
        PageScroll.MinZoomFactor = (float)(Math.Min(MinZoom, ViewZoom) / zoom);
    }

    private async void OnFitWidthClicked(object sender, RoutedEventArgs args)
    {
        if (DocumentActionsAvailable)
            await FitZoomAsync(ZoomFitMode.Width, userInitiated: true);
    }

    private async void OnFitPageClicked(object sender, RoutedEventArgs args)
    {
        if (DocumentActionsAvailable)
            await FitZoomAsync(ZoomFitMode.Page, userInitiated: true);
    }

    private void ZoomTo(double value)
    {
        if (!DocumentActionsAvailable || PinchOwnsViewport || page is not PageInfo current ||
            continuousPages is not { } layout)
            return;

        zoomRequest++;
        zoomFitMode = null;
        ApplyZoom(current, layout, Math.Clamp(value, MinZoom, MaxZoom));
    }

    private async Task FitZoomAsync(ZoomFitMode mode, bool userInitiated)
    {
        if (closing || PinchOwnsViewport || page is not PageInfo current || continuousPages is not { } layout)
            return;

        ulong request = userInitiated ? ++zoomRequest : zoomRequest;
        try
        {
            PagePlacement? placement = await EnsurePagePlacementAsync(current, current.Page, CancellationToken.None);
            if (closing || PinchOwnsViewport || request != zoomRequest ||
                (userInitiated ? !DocumentActionsAvailable : zoomFitMode != mode) ||
                placement is not { } sheet || !ReferenceEquals(continuousPages, layout) ||
                page is not { } active || active.Target != current.Target || active.Page != current.Page ||
                active.FontGeneration != current.FontGeneration ||
                PageScroll.ViewportWidth <= 0 || PageScroll.ViewportHeight <= 0)
                return;

            double nextZoom = PageScroll.ViewportWidth / sheet.Width;
            if (mode == ZoomFitMode.Page)
                nextZoom = Math.Min(nextZoom, PageScroll.ViewportHeight / sheet.Height);
            if (!double.IsFinite(nextZoom) || nextZoom <= 0)
                return;

            // Fit can require less than 50% even for an ordinary page in a small window.
            zoomFitMode = mode;
            ApplyZoom(active, layout, Math.Min(nextZoom, MaxZoom), userInitiated ? sheet : null,
                userInitiated && mode == ZoomFitMode.Page);
        }
        catch (Exception error)
        {
            if (!closing && request == zoomRequest && ReferenceEquals(continuousPages, layout) &&
                page?.Target == current.Target)
                StatusText.Text = "쪽을 화면에 맞출 수 없습니다. " + error.Message;
        }
    }

    private void ApplyZoom(PageInfo current, ContinuousPageLayout layout, double nextZoom,
        PagePlacement? sheet = null, bool alignPageTop = false)
    {
        var anchor = CaptureReadingAnchor(layout);
        if (sheet is { } fit)
        {
            anchor = layout.CaptureAnchor(CurrentViewportOffset, ViewZoom, PageScroll.ViewportWidth,
                PageScroll.ViewportWidth / 2, 0, fit) with { X = fit.Width / 2, ScreenX = PageScroll.ViewportWidth / 2 };
            if (alignPageTop)
                anchor = anchor with { Y = 0, ScreenY = 0 };
        }
        float? native = null;
        if (nextZoom != ViewZoom)
        {
            InvalidateKeyboardViewport();
            renderRequest?.Cancel();
            if (pinchZoom.Scale == 1)
            {
                zoom = nextZoom;
                UpdateNativeZoomLimits();
                layout.SetAvailableWidth(PageScroll.ViewportWidth / nextZoom);
                UpdatePageExtent(layout);
                PageScroll.UpdateLayout();
            }
            else
            {
                // Keep the existing canvas coordinates and change the same native
                // transform that positioned the last pinch. The final event commits it.
                native = (float)(nextZoom / zoom);
                PageScroll.MinZoomFactor = Math.Min(PageScroll.MinZoomFactor, native.Value);
                requestedNativeZoom = native;
                requestedZoomAnchor = anchor;
            }
        }
        else if (sheet is null)
        {
            return;
        }

        var offset = layout.RestoreAnchor(anchor, nextZoom, PageScroll.ViewportWidth);
        if (!PageScroll.ChangeView(offset.Left, offset.Top, native, disableAnimation: true))
        {
            requestedNativeZoom = null;
            requestedZoomAnchor = null;
        }
        RefreshViewportOverlays(current);
        RefreshButtons();
        QueueRender();
    }

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs args)
    {
        CancelKeyboardNavigation();
        QueueRender();
        if (fitResizeScheduled || PinchOwnsViewport || suspendedView is not null)
            return;

        // SizeChanged runs during layout. Read the actual viewport after that pass.
        ulong request = zoomRequest;
        fitResizeScheduled = DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (closing || suspendedView is not null || PinchOwnsViewport)
                    return;
                if (request == zoomRequest && zoomFitMode is { } mode)
                    await FitZoomAsync(mode, userInitiated: false);
                if (continuousPages is { } layout && !PinchOwnsViewport)
                {
                    ReflowViewport(layout);
                    UpdateDocumentEnd(layout);
                }
            }
            finally
            {
                fitResizeScheduled = false;
            }
        });
    }

    private void RefreshFitZoomActions(bool enabled)
    {
        FitWidthMenuItem.IsEnabled = enabled;
        FitPageMenuItem.IsEnabled = enabled;
        StatusFitWidthButton.IsEnabled = enabled;
        StatusFitPageButton.IsEnabled = enabled;
        ActualSizeMenuItem.IsEnabled = enabled;
    }
}
