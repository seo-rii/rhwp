using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private enum ZoomFitMode { Width, Page }

    private ZoomFitMode? zoomFitMode;
    private bool fitResizeScheduled;
    private ulong zoomRequest;
    private readonly PinchZoomState pinchZoom = new();
    private PinchZoomTarget? pinchZoomTarget;
    private bool requestingPinchReset;
    private bool discardPinchZoom;

    private sealed record PinchZoomTarget(ContinuousPageLayout Layout, ulong DocumentId,
        double Zoom, double Left, double Top);

    private bool PinchOwnsViewport => pinchZoom.OwnsViewport || PageScroll.ZoomFactor != 1;

    private void OnZoomOutClicked(object sender, RoutedEventArgs args) => ZoomTo(zoom / 1.25);
    private void OnZoomInClicked(object sender, RoutedEventArgs args) => ZoomTo(zoom * 1.25);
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
            VirtualKey.Up or VirtualKey.Right or VirtualKey.Add => zoom * 1.25,
            VirtualKey.Down or VirtualKey.Left or VirtualKey.Subtract => zoom / 1.25,
            VirtualKey.Number0 or VirtualKey.NumberPad0 => 1,
            _ => null,
        };
        if (next is not double value)
            return false;

        ZoomTo(value);
        return true;
    }

    private void OnViewChanging(object? sender, ScrollViewerViewChangingEventArgs args) =>
        ObservePinchScale(args.NextView.ZoomFactor);

    private void ObservePinchScale(float factor)
    {
        if (!closing && pinchZoom.ObserveScale(factor))
        {
            zoomRequest++;
            renderRequest?.Cancel();
        }
    }

    private bool HandleGestureZoom(bool isIntermediate)
    {
        if (closing || requestingPinchReset)
            return true;

        float factor = PageScroll.ZoomFactor;
        ObservePinchScale(factor);
        switch (pinchZoom.ViewChanged(factor, isIntermediate))
        {
            case PinchZoomAction.Scroll:
                discardPinchZoom = false;
                return false;
            case PinchZoomAction.Reset:
                QueuePinchZoomReset();
                break;
            case PinchZoomAction.Apply:
                double left = PageScroll.HorizontalOffset;
                double top = PageScroll.VerticalOffset;
                DispatcherQueue.TryEnqueue(() => ApplyPinchZoom(left, top));
                break;
        }
        return true;
    }

    private void QueuePinchZoomReset(bool retry = true)
    {
        ulong settlement = pinchZoom.Settlement;
        DispatcherQueue.TryEnqueue(() => ResetPinchZoom(settlement, retry));
    }

    private void ResetPinchZoom(ulong settlement, bool retry)
    {
        if (closing || !pinchZoom.BeginReset(settlement))
            return;

        float factor = PageScroll.ZoomFactor;
        if (!discardPinchZoom && factor != 1 && page is { } current &&
            continuousPages is { } layout && layout.Matches(current))
        {
            var result = PinchZoomState.Fold(zoom, factor, MinZoom, MaxZoom,
                PageScroll.HorizontalOffset, PageScroll.VerticalOffset);
            pinchZoomTarget = new(layout, current.Target.DocumentId, result.Zoom, result.Left, result.Top);
        }

        // WinUI can report the native reset later. Keep the existing extent until then,
        // and preserve the panned offsets before resetting can clamp them.
        bool accepted = true;
        requestingPinchReset = true;
        try
        {
            if (factor != 1)
                accepted = PageScroll.ChangeView(pinchZoomTarget?.Left, pinchZoomTarget?.Top, 1, true);
        }
        finally
        {
            requestingPinchReset = false;
        }

        float applied = PageScroll.ZoomFactor;
        if (pinchZoom.ResetObserved(applied) == PinchZoomAction.Apply)
            ApplyPinchZoom(PageScroll.HorizontalOffset, PageScroll.VerticalOffset);
        else if (!accepted)
        {
            pinchZoomTarget = null;
            pinchZoom.RetryLater();
            if (retry && pinchZoom.ViewChanged(applied, intermediate: false) == PinchZoomAction.Reset)
                QueuePinchZoomReset(retry: false);
        }
    }

    private void ApplyPinchZoom(double resetLeft, double resetTop)
    {
        if (closing)
            return;

        PinchZoomTarget? target = pinchZoomTarget;
        pinchZoomTarget = null;
        if (PageScroll.ZoomFactor != 1)
        {
            // A new native gesture started before the deferred commit could run.
            pinchZoom.RetryLater();
            return;
        }

        try
        {
            if (target is not null && page?.Target.DocumentId == target.DocumentId &&
                ReferenceEquals(continuousPages, target.Layout))
            {
                double left = target.Left + (PageScroll.HorizontalOffset - resetLeft);
                double top = target.Top + (PageScroll.VerticalOffset - resetTop);
                zoomFitMode = null;
                zoom = target.Zoom;
                UpdatePageExtent(target.Layout);
                PageScroll.UpdateLayout();
                PageScroll.ChangeView(Math.Max(0, left), Math.Max(0, top), null, true);
            }
            UpdateNativeZoomLimits();
        }
        finally
        {
            discardPinchZoom = false;
            pinchZoom.Release();
        }

        UpdateViewportPage();
        RefreshViewportOverlays(page);
        RefreshButtons();
        QueueRender();
    }

    private void DiscardPendingPinchZoom()
    {
        pinchZoomTarget = null;
        discardPinchZoom = PinchOwnsViewport;
    }

    private void UpdateNativeZoomLimits()
    {
        // Keep the native transform within the document limits throughout the gesture.
        PageScroll.MinZoomFactor = (float)(Math.Min(MinZoom, zoom) / zoom);
        PageScroll.MaxZoomFactor = (float)(MaxZoom / zoom);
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
        double ratio = nextZoom / zoom;
        double left = PageScroll.HorizontalOffset * ratio;
        double top = PageScroll.VerticalOffset * ratio;
        if (nextZoom != zoom)
        {
            renderRequest?.Cancel();
            zoom = nextZoom;
            UpdateNativeZoomLimits();
            UpdatePageExtent(layout);
            RefreshViewportOverlays(current);
            PageScroll.UpdateLayout();
        }
        else if (sheet is null)
        {
            return;
        }

        if (sheet is { } placement)
        {
            left = Math.Max(0, (placement.Left + placement.Width / 2) * zoom - PageScroll.ViewportWidth / 2);
            if (alignPageTop)
                top = placement.Top * zoom;
        }
        PageScroll.ChangeView(left, top, null, true);
        RefreshButtons();
        QueueRender();
    }

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs args)
    {
        viewportCaretVersion++;
        QueueRender();
        if (zoomFitMode is null || fitResizeScheduled || PinchOwnsViewport)
            return;

        // SizeChanged runs during layout. Read the actual viewport after that pass.
        ulong request = zoomRequest;
        fitResizeScheduled = DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (request == zoomRequest && zoomFitMode is { } mode)
                    await FitZoomAsync(mode, userInitiated: false);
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
