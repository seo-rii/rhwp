using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using TileWork = Rhwp.WinUI.ViewportTilePlan.TileWork;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private const double PageOverscan = 96;
    private const int PagesPerRender = 4;
    private const int ScaleFallbackTiles = 8;
    private const int LargeViewportTileCount = 8;
    private const double DocumentEndGap = 20;
    private const double DocumentEndHeight = 28;
    private const double DocumentEndPadding = 16;
    private const double DocumentEndWidth = 120;
    private ContinuousPageLayout? continuousPages;
    private uint? preferredViewportPage;
    private CancellationTokenSource? viewportLayoutRequest;
    private readonly Dictionary<uint, PageSurface> pageSurfaces = [];
    private ulong? firstPaintDocument;
    private uint? pendingPriorityRenderPage;
    private (DocumentTarget Target, PageCaret Caret)? pendingEditPaint;
    private Task activePagePaint = Task.CompletedTask;
    private ViewportTilePlan? tilePlan;
    private TileWork? paintingTile;
    private byte[]? viewportPixelScratch;
    private bool memoryConstrained;
    private bool renderPosted;
    private bool viewportMoving;
    private double? tileScale;
    private double scrollTop;
    private int scrollDirection;

    internal void ApplyMemoryPressure(bool constrained)
    {
        if (closing || memoryConstrained == constrained) return;
        memoryConstrained = constrained;
        if (!constrained) return;

        viewportPixelScratch = null;
#if RHWP_D3D_TILES
        StopTileProducer(repaint: true);
#endif
        worker.TrimForMemoryPressure();
    }

    private void ResetContinuousPages()
    {
        viewportLayoutRequest?.Cancel();
        viewportLayoutRequest = null;
        ResetPresentationMetrics();
        ClearPageHover();
        ClearChatPreview();
        continuousPages = null;
        preferredViewportPage = null;
        firstPaintDocument = null;
        FinishOpeningProgress();
        pendingPriorityRenderPage = null;
        pendingEditPaint = null;
        tilePlan = null;
        viewportPixelScratch = null;
        worker.SetViewportCacheExpanded(false);
        viewportMoving = false;
        tileScale = null;
        scrollTop = 0;
        scrollDirection = 0;
        ClearPictureObjectSelection();
        ClearShapeObjectSelection();
        ClearTableCellBlock();
#if RHWP_D3D_TILES
        StopTileProducer(repaint: false);
#endif
        pageSurfaces.Clear();
        PageLayers.Children.Clear();
        PageCanvas.Width = 0;
        PageCanvas.Height = 0;
        DocumentEndMarker.Visibility = Visibility.Collapsed;
    }

    private void SetPageSize(PageInfo current)
    {
        var layout = continuousPages ??= new ContinuousPageLayout();
        if (preferredViewportPage >= current.PageCount)
            preferredViewportPage = null;
        PageViewAnchor? anchor = layout.TryGet(0, out _) ? CaptureReadingAnchor(layout) : null;
        if (layout.UpdateDocument(current, PageScroll.ViewportWidth / ViewZoom))
        {
            UpdatePageExtent(layout);
            if (anchor is { } saved && current.PageCount > 0 && suspendedView is null && !PinchOwnsViewport)
                RestoreReadingAnchor(layout, saved);
        }
        RefreshViewportOverlays(current);
        if (!current.PageCountComplete && viewportLayoutRequest is null)
            _ = FollowViewportLayoutAsync(current.Target);
    }

    private async Task FollowViewportLayoutAsync(DocumentTarget target)
    {
        using var request = new CancellationTokenSource();
        viewportLayoutRequest = request;
        try
        {
            // Leave the dispatch thread free for the first tile and scrolling.
            while (!closing && page is { PageCountComplete: false } active && active.Target == target)
            {
                await Task.Delay(80, request.Token);
                if (closing || page is not { PageCountComplete: false } before || before.Target != target)
                    return;
                PageInfo? next;
                try
                {
                    next = await worker.RefreshViewportAsync(before, request.Token);
                }
                catch (WorkerQueueFullException)
                {
                    // A progress query can yield to input and visible tiles.
                    continue;
                }
                if (closing || request.IsCancellationRequested || page is not { } shown || shown.Target != target)
                    return;
                if (next is null || before.Page != shown.Page)
                    continue;

                // Growing a prefix preserves its pixels. Retraction or final
                // total-page fields require a new set even at the same revision.
                if (next.LayoutGeneration != shown.LayoutGeneration || next.FontGeneration != shown.FontGeneration)
                {
                    renderRequest?.Cancel();
                    tilePlan = null;
                    pageSurfaces.Clear();
                    PageLayers.Children.Clear();
                }
                page = next;
                SetPageSize(next);
                RefreshButtons();
                QueueRender(priorityPage: next.Page);
            }
        }
        catch (OperationCanceledException) when (closing || request.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (!closing && !request.IsCancellationRequested && page?.Target == target)
            {
                CompleteFirstPaint(target.DocumentId);
                StatusText.Text = "나머지 쪽을 불러올 수 없습니다. " + error.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(viewportLayoutRequest, request))
                viewportLayoutRequest = null;
        }
    }

    private PageViewAnchor CaptureReadingAnchor(ContinuousPageLayout layout)
    {
        PagePlacement? preferred = preferredViewportPage is uint index && layout.TryGet(index, out var sheet) &&
            GetPageRegion(sheet, 0) is not null ? sheet : null;
        return layout.CaptureAnchor(CurrentViewportOffset, ViewZoom, PageScroll.ViewportWidth,
            PageScroll.ViewportWidth / 2, PageScroll.ViewportHeight / 2, preferred);
    }

    private void RestoreReadingAnchor(ContinuousPageLayout layout, PageViewAnchor anchor)
    {
        PageScroll.UpdateLayout();
        var offset = layout.RestoreAnchor(anchor, ViewZoom, PageScroll.ViewportWidth)
            .Clamp(PageScroll.ScrollableWidth, PageScroll.ScrollableHeight);
        if (!CurrentViewportOffset.IsNear(offset))
            PageScroll.ChangeView(offset.Left, offset.Top, null, disableAnimation: true);
    }

    private void ReflowViewport(ContinuousPageLayout layout, PageViewAnchor? anchor = null)
    {
        double width = PageScroll.ViewportWidth / ViewZoom;
        if (width <= 0 || width == layout.AvailableWidth || !layout.TryGet(0, out _))
            return;
        var saved = anchor ?? CaptureReadingAnchor(layout);
        if (!layout.SetAvailableWidth(width))
            return;
        renderRequest?.Cancel();
        UpdatePageExtent(layout);
        RestoreReadingAnchor(layout, saved);
        RefreshViewportOverlays(page);
    }

    private void UpdatePageExtent(ContinuousPageLayout layout)
    {
        PageCanvas.Width = layout.Width * zoom;
        UpdateDocumentEnd(layout);
        foreach (var (index, surface) in pageSurfaces)
            if (layout.TryGet(index, out PagePlacement placement))
                surface.Arrange(placement, zoom);
    }

    private void UpdateDocumentEnd(ContinuousPageLayout layout)
    {
        double paperBottom = layout.Height * zoom;
        if (paperBottom <= 0 || page is { PageCountComplete: false })
        {
            PageCanvas.Height = Math.Max(0, paperBottom);
            DocumentEndMarker.Visibility = Visibility.Collapsed;
            return;
        }

        // Keep the footer in viewport units while leaving sheet and tile
        // coordinates measured from the same canvas origin.
        double scale = pinchZoom.Scale;
        double viewportWidth = PageScroll.ViewportWidth;
        double center = (PageScroll.HorizontalOffset + viewportWidth / 2 -
            layout.HorizontalInset(ViewZoom, viewportWidth)) / scale;
        PageCanvas.Height = paperBottom + (DocumentEndGap + DocumentEndHeight + DocumentEndPadding) / scale;
        DocumentEndMarker.Width = Math.Min(DocumentEndWidth, viewportWidth) / scale;
        DocumentEndMarker.Height = DocumentEndHeight / scale;
        DocumentEndLabel.FontSize = 12 / scale;
        Canvas.SetLeft(DocumentEndMarker, center - DocumentEndMarker.Width / 2);
        Canvas.SetTop(DocumentEndMarker, paperBottom + DocumentEndGap / scale);
        DocumentEndMarker.Visibility = viewportWidth > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshViewportOverlays(PageInfo? current)
    {
        UpdateAutomationDocument(current);
        DrawSearchHighlight(current);
        DrawChatPreview();
        DrawDirectGeometry();
        DrawPictureObjectSelection();
        DrawShapeObjectSelection();
        DrawTableObjectSelection();
        DrawTableCellBlock();
        LayoutPageAreaEdit();
    }

    private Task GoToPageAsync(PageInfo current, uint index, bool preserveSelection = false)
    {
        if (!PinchOwnsViewport && continuousPages is { } layout && layout.Matches(current) &&
            layout.TryGet(index, out PagePlacement destination))
        {
            if (!preserveSelection)
                ClearShapeObjectSelection();
            PreferViewportPage(current, destination);
            PageScroll.UpdateLayout();
            double left = destination.ScrollLeft(PageScroll.HorizontalOffset, PageScroll.ViewportWidth, ViewZoom);
            NavigateViewport(new(left, destination.Top * ViewZoom), keyboard: true);
            QueueRender(priorityPage: index);
        }
        return Task.CompletedTask;
    }

    private async Task<PagePlacement?> EnsurePagePlacementAsync(PageInfo current, uint index,
        CancellationToken cancellation)
    {
        if (continuousPages is not { } layout || !layout.Matches(current) || !layout.TryGet(index, out _))
            return null;

        if (layout.Measured(current, index) is null)
        {
            PageInfo measured = await worker.GetPageAsync(current, index, cancellation);
            if (closing || !ReferenceEquals(continuousPages, layout) || page is not { } active ||
                !layout.Matches(active) || !layout.Matches(current))
                return null;

            if (ApplyPageMeasurements(layout, [measured]))
                QueueRender();
        }
        return layout.TryGet(index, out PagePlacement placement) ? placement : null;
    }

    private void ShowDocumentPoint(PagePlacement placement, double localX, double localY, double height,
        bool keyboard = false, bool fromOwnedWindow = false)
    {
        if ((!editorWindowActive && !fromOwnedWindow) || HasActiveComposition || directViewportManipulation || PinchOwnsViewport)
            return;

        if (page is { } current)
            PreferViewportPage(current, placement);
        ViewportOffset from = keyboard ? pendingKeyboardOffset ?? CurrentViewportOffset : CurrentViewportOffset;
        double inset = continuousPages?.HorizontalInset(ViewZoom, PageScroll.ViewportWidth) ?? 0;
        ViewportOffset target = from.Reveal((placement.Left + localX) * ViewZoom + inset, (placement.Top + localY) * ViewZoom,
            height * ViewZoom, PageScroll.ViewportWidth, PageScroll.ViewportHeight);
        if (from != target)
            NavigateViewport(target, keyboard, fromOwnedWindow);
    }

    private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        pendingPageHover = null;
        if (suspendedView is not null || HandleGestureZoom(args.IsIntermediate))
        {
            TrackScrollFrames(false);
            return;
        }
        viewportMoving = args.IsIntermediate;
        TrackScrollFrames(viewportMoving);
        if (!args.IsIntermediate && pendingKeyboardOffset is { } pending && CurrentViewportOffset.IsNear(pending))
            pendingKeyboardOffset = null;
        double top = PageScroll.VerticalOffset;
        if (top != scrollTop)
            scrollDirection = top > scrollTop ? 1 : -1;
        scrollTop = top;
        if (continuousPages is { } layout)
            UpdateDocumentEnd(layout);
        if (paintingTile is { } painting)
        {
            // An idle prefetch yields to a moving viewport unless its pixels
            // will now be visible. Already-visible tiles may finish nearby.
            double margin = viewportMoving && !painting.Visible ? 0 : ViewportTilePlan.PrefetchMargin(PageScroll.ViewportHeight);
            if (!TileIntersectsViewport(painting, margin))
                renderRequest?.Cancel();
        }
        PageInfo? previous = page;
        UpdateViewportPage();
        if (!args.IsIntermediate && hoverViewportPoint is not null && dragPointer is null && pictureResizeDrag is null)
            RefreshHoverAtViewportPoint();
        UpdateScrolledDragSelection();
        if (ReferenceEquals(page, previous) && selectedTable is not null)
            DrawTableObjectSelection();
        if (ReferenceEquals(page, previous) && selectedTableCells is not null)
            DrawTableCellBlock();
        if (previewReview is not null) DrawChatPreview();
        QueueRender();
    }

    private void UpdateViewportPage()
    {
        if (page is not { PageCount: > 0 } current || continuousPages is not { } layout || !layout.Matches(current))
            return;

        double top = PageScroll.VerticalOffset / ViewZoom;
        bool atEnd = top > 0 && PageScroll.VerticalOffset >= PageScroll.ScrollableHeight - 0.5;
        PagePlacement visible = preferredViewportPage is uint index && layout.TryGet(index, out var preferred) &&
            GetPageRegion(preferred, 0) is not null ? preferred :
            atEnd ? layout.AtOffset(layout.Height, current.PageCount - 1) : layout.AtOffset(top, current.Page);
        SetViewportPage(current, layout, visible);
    }

    private void PreferViewportPage(PageInfo current, PagePlacement placement)
    {
        if (continuousPages is not { } layout || !layout.Matches(current))
            return;
        preferredViewportPage = placement.Index;
        SetViewportPage(current, layout, placement);
    }

    private void SetViewportPage(PageInfo current, ContinuousPageLayout layout, PagePlacement visible)
    {
        PageInfo shown = layout.Describe(current, visible);
        if (page == shown)
            return;

        page = shown;
        RefreshViewportOverlays(page);
        RefreshButtons();
    }

    private void QueueRender(uint? priorityPage = null)
    {
        if (closing || page is not { } current || continuousPages?.Matches(current) != true)
            return;

        viewVersion++;
        if (priorityPage is uint index)
            pendingPriorityRenderPage = index;
        ScheduleRender(immediate: true);
    }

    private void ScheduleRender(bool immediate)
    {
        if (closing || suspendedView is not null || renderRequest is not null || renderPosted || page is not { } current ||
            continuousPages?.Matches(current) != true || PinchOwnsViewport ||
            (directQueueRunning && (directActions.Count != 0 || pendingEditPaint is not null)))
            return;

        bool priority = pendingPriorityRenderPage is not null || firstPaintDocument == current.Target.DocumentId;
        if (priority || immediate)
        {
            renderTimer.Stop();
            renderPosted = DispatcherQueue.TryEnqueue(priority ? DispatcherQueuePriority.Normal : DispatcherQueuePriority.Low,
                async () =>
                {
                    renderPosted = false;
                    await StartPagePaintAsync();
                });
            if (renderPosted)
                return;
        }

        if (!renderTimer.IsRunning)
            renderTimer.Start();
    }

    private async void OnRenderTick(DispatcherQueueTimer sender, object args) => await StartPagePaintAsync();

    private Task StartPagePaintAsync() =>
        activePagePaint.IsCompleted ? activePagePaint = RenderPagesAsync() : activePagePaint;

    private async Task PaintDirectInputAsync()
    {
        if (pendingEditPaint is null)
            return;
        await activePagePaint;
        if (pendingEditPaint is not { } edit || page is not { } current || edit.Target != current.Target ||
            continuousPages is not { } layout || !layout.TryGet(edit.Caret.Page, out var placement))
            return;

        double scale = CurrentTileScale(layout, Root.XamlRoot?.RasterizationScale ?? 1);
        if (scale <= 0 || PinchOwnsViewport ||
            GetPageRegion(placement, 0) is not { } visible)
            return;
        PageTile tile = PageTile.AtCaret(edit.Caret, scale, placement.Width, placement.Height);
        if (!PageTile.Overlaps(visible, tile.Viewport(placement.Width, placement.Height, scale, ViewZoom).Region) ||
            (pageSurfaces.TryGetValue(placement.Index, out var surface) && surface.Covers(current, tile, scale)))
        {
            pendingEditPaint = null;
            return;
        }
        await StartPagePaintAsync();
    }

    private async Task RenderPagesAsync()
    {
        if (closing || suspendedView is not null || renderRequest is not null || page is not PageInfo current ||
            continuousPages is not { } layout || !layout.Matches(current) ||
            PageScroll.ViewportHeight <= 0 || PageScroll.ViewportWidth <= 0 || PinchOwnsViewport)
            return;

        // A hidden tab may have changed width while its viewport updates were suspended.
        ReflowViewport(layout);
        uint? priorityPage = pendingPriorityRenderPage ?? (firstPaintDocument == current.Target.DocumentId ? current.Page : null);
        pendingPriorityRenderPage = null;
        ulong version = viewVersion;
        ulong placementVersion = layout.PlacementVersion;
        double renderZoom = ViewZoom;
        double deviceScale = Root.XamlRoot?.RasterizationScale ?? 1;
        double scale = CurrentTileScale(layout, deviceScale);
        if (scale <= 0) return;
        using var request = new CancellationTokenSource();
        renderRequest = request;
        bool more = false;
        bool urgent = false;
        try
        {
            var view = new ViewportTilePlan.View(placementVersion, current.Target, current.FontGeneration,
                CurrentViewportOffset, PageScroll.ViewportWidth, PageScroll.ViewportHeight, renderZoom, scale, scrollDirection,
                viewportMoving);
            PageCaret? caret = pendingEditPaint is { } edit && edit.Target == current.Target ? edit.Caret : null;
            if (tilePlan is not { } plan || !plan.Matches(view, priorityPage, caret))
            {
                plan = new ViewportTilePlan(layout, view, priorityPage, caret);
                tilePlan = plan;
                RetainTileSurfaces(layout, current, plan, scale);
            }

            TileWork? missing = plan.NextMissing(item =>
                pageSurfaces.TryGetValue(item.Placement.Index, out PageSurface? surface) && surface.Covers(current, item.Tile, scale));
            if (pendingEditPaint is { } focus && (focus.Target != current.Target || missing is not { Visible: true } ||
                !missing.ContainsCaret(focus.Caret)))
                pendingEditPaint = null;
            if (missing is not { Placement: var placement, Tile: var tile, Viewport: var viewport, Visible: var visible })
                return;

            more = true;
            urgent = visible;
            long inputToken = presentationMetrics?.BoundToken ?? 0;
            paintingTile = missing;
            // A viewport with several tiles needs room for neighboring views as well.
            // Keep the larger budget until this tab loses activation, as resizing
            // the Native cache also invalidates all of its current entries.
            if (editorWindowActive && !memoryConstrained && plan.VisibleTileCount >= LargeViewportTileCount)
                worker.SetViewportCacheExpanded(true);

            // renderRequest serializes viewport paints through the bitmap upload.
            // The scratch array never leaves this paint, including stale results.
            byte[]? GetScratch() => editorWindowActive && !memoryConstrained ? (viewportPixelScratch ??= new byte[PageTile.MaxPixelBytes]) : null;
            PageInfo? measured = layout.Measured(current, placement.Index);
            PageFrame? frame;
            bool published = false;
            if (measured is null)
            {
                (measured, frame) = await worker.MeasureAndRenderTileAsync(current, placement, viewport,
                    request.Token, GetScratch());
                if (!OwnsRender(current, layout, placementVersion, renderZoom, deviceScale, request))
                    return;

                ApplyPageMeasurements(layout, [measured]);
                if (frame is null)
                {
                    if (visible && priorityPage == placement.Index && viewVersion == version)
                        pendingPriorityRenderPage ??= priorityPage;
                    return;
                }
            }
            else
            {
#if RHWP_D3D_TILES
                if (visible && measured.PageCountComplete)
                {
                    published = await TryPaintD3dTileAsync(measured, viewport, deviceScale, request.Token,
                        () => version == viewVersion && OwnsRender(current, layout, placementVersion, renderZoom, deviceScale, request)
                            && scale == CurrentTileScale(layout, deviceScale) && TileIntersectsViewport(missing, 0),
                        panel =>
                        {
                            var surface = GetPageSurface(placement);
                            surface.Arrange(placement, zoom);
                            surface.CommitPanel(measured, tile, viewport, panel);
                        });
                    if (!OwnsRender(current, layout, placementVersion, renderZoom, deviceScale, request) ||
                        suspendedView is not null) return;
                }
#endif
                frame = published ? null : await worker.RenderAsync(measured, viewport, request.Token, GetScratch());
            }

            if (!OwnsRender(current, layout, placementVersion, renderZoom, deviceScale, request) ||
                scale != CurrentTileScale(layout, deviceScale) ||
                (version != viewVersion && !TileIntersectsViewport(missing, ViewportTilePlan.PrefetchMargin(PageScroll.ViewportHeight))))
                return;

            PageSurface painted = GetPageSurface(placement);
            painted.Arrange(placement, zoom);
            if (!published) painted.Commit(measured, tile, viewport, renderZoom, frame!);
            if (inputToken != 0)
                ObserveTile(inputToken, measured, missing);
            if (version == viewVersion)
                ReleaseCoveredFallback(painted, plan.ByPage[placement.Index], current, scale);
            if (pendingEditPaint is { } paintedEdit && paintedEdit.Target == measured.Target && missing.ContainsCaret(paintedEdit.Caret))
                pendingEditPaint = null;
            if (TileIntersectsViewport(missing, 0))
            {
                CompleteFirstPaint(current.Target.DocumentId);
                if (pdfCancellation is null && StatusText.Text == RenderingStatus)
                    StatusText.Text = documentError ?? string.Empty;
            }
        }
        catch (OperationCanceledException) when (closing || request.IsCancellationRequested)
        {
        }
        catch (StaleViewportException) when (!current.PageCountComplete)
        {
            // The info observer schedules a replacement for the settled layout.
            more = false;
        }
        catch (Exception error)
        {
            more = false;
            if (!closing && !request.IsCancellationRequested)
            {
                StatusText.Text = "쪽을 표시할 수 없습니다. " + error.Message;
                CompleteFirstPaint(current.Target.DocumentId);
            }
        }
        finally
        {
            paintingTile = null;
            renderRequest = null;
            if (more || version != viewVersion)
                ScheduleRender(urgent || version != viewVersion);
        }
    }

    private double CurrentTileScale(ContinuousPageLayout layout, double deviceScale) =>
        PageTile.RasterScale(Math.Min(PageScroll.ViewportWidth, layout.Width * ViewZoom),
            PageScroll.ViewportHeight, ViewZoom, deviceScale);

    private bool TileIntersectsViewport(TileWork tile, double margin) =>
        GetPageRegion(tile.Placement, margin) is { } recent && PageTile.Overlaps(recent, tile.Viewport.Region);

    private void RetainTileSurfaces(ContinuousPageLayout layout, PageInfo current, ViewportTilePlan plan, double scale)
    {
        // Preserve at least one viewport of old rasters while high-DPI tiles arrive.
        // A second viewport allows another gesture to begin during that refinement.
        int fallbackBudget = Math.Max(ScaleFallbackTiles, 2 * plan.VisibleTileCount);
        // Keep a bounded number of already-painted neighboring tiles during a scroll reversal.
        int nearbyBudget = plan.IsMoving ? ViewportTilePlan.PrefetchTiles : 0;
        double nearbyMargin = ViewportTilePlan.PrefetchMargin(PageScroll.ViewportHeight);
        foreach (uint index in pageSurfaces.Keys.ToArray())
        {
            PageSurface surface = pageSurfaces[index];
            IEnumerable<TileWork> tiles = plan.ByPage[index];
            TileWork? first = tiles.FirstOrDefault();
            RenderRegion? nearby = nearbyBudget > 0 && layout.TryGet(index, out PagePlacement placement)
                ? GetPageRegion(placement, nearbyMargin) : null;
            if (first is not null || nearby is not null)
            {
                if (tileScale != scale)
                {
                    RenderRegion? visible = first is null ? null : GetPageRegion(first.Placement, 0);
                    fallbackBudget -= surface.HoldVisibleFallback(current, visible, fallbackBudget);
                }
                HashSet<PageTile>? keep = first is null ? null : tiles
                    .Where(item => item.Visible || surface.Covers(current, item.Tile, scale))
                    .Select(item => item.Tile).ToHashSet();
                nearbyBudget -= surface.Retain(keep, current, scale, nearby, nearbyBudget);
                ReleaseCoveredFallback(surface, tiles, current, scale);
                if (first is not null || surface.HasRasters)
                    continue;
            }

#if RHWP_D3D_TILES
            surface.ClearPanels();
#endif
            PageLayers.Children.Remove(surface.Layer);
            pageSurfaces.Remove(index);
        }

        tileScale = scale;
        foreach (IGrouping<uint, TileWork> tiles in plan.ByPage)
        {
            TileWork first = tiles.First();
            if (first.Visible)
                GetPageSurface(first.Placement);
        }
    }

    private static void ReleaseCoveredFallback(PageSurface surface, IEnumerable<TileWork> tiles, PageInfo current, double scale)
    {
        if (surface.HasFallback && tiles.All(item => !item.Visible || surface.Covers(current, item.Tile, scale)))
            surface.ClearFallback();
    }

    private void CompleteFirstPaint(ulong documentId)
    {
        if (firstPaintDocument != documentId || page is not { } active || active.Target.DocumentId != documentId)
            return;

        firstPaintDocument = null;
        FinishOpeningProgress();
        UpdateAutomationDocument(active);
    }

    private bool ApplyPageMeasurements(ContinuousPageLayout layout, IEnumerable<PageInfo> measuredPages)
    {
        if (PinchOwnsViewport)
            return false;

        bool changed = false;
        bool currentPageMeasured = false;
        foreach (PageInfo measured in measuredPages)
        {
            changed |= layout.Measure(measured);
            currentPageMeasured |= measured.Page == page?.Page;
        }
        if (!changed)
        {
            if (currentPageMeasured && page is { } current)
                RefreshDocumentStatusBar(current);
            return false;
        }

        PageViewAnchor anchor = CaptureReadingAnchor(layout);
        layout.Rebuild();
        UpdatePageExtent(layout);
        RestoreReadingAnchor(layout, anchor);
        UpdateViewportPage();
        RefreshViewportOverlays(page);
        return true;
    }

    private bool OwnsRender(PageInfo current, ContinuousPageLayout layout, ulong placementVersion,
        double renderZoom, double deviceScale, CancellationTokenSource request) =>
        !closing && !request.IsCancellationRequested && ReferenceEquals(continuousPages, layout) &&
        layout.PlacementVersion == placementVersion && page is { } active &&
        active.Target == current.Target && active.FontGeneration == current.FontGeneration &&
        active.LayoutGeneration == current.LayoutGeneration &&
        ViewZoom == renderZoom && !PinchOwnsViewport && (Root.XamlRoot?.RasterizationScale ?? 1) == deviceScale;

    private IEnumerable<PagePlacement> VisiblePages(ContinuousPageLayout layout)
    {
        double top = PageScroll.VerticalOffset / ViewZoom;
        double bottom = (PageScroll.VerticalOffset + PageScroll.ViewportHeight) / ViewZoom;
        double margin = PageOverscan / ViewZoom;
        return layout.Intersecting(top - margin, bottom + margin)
            .OrderByDescending(placement => Math.Min(placement.Bottom, bottom) - Math.Max(placement.Top, top));
    }

    private RenderRegion? GetPageRegion(PagePlacement placement, double margin) =>
        placement.ClipToViewport(CurrentViewportOffset, PageScroll.ViewportWidth, PageScroll.ViewportHeight, ViewZoom,
            continuousPages?.HorizontalInset(ViewZoom, PageScroll.ViewportWidth) ?? 0, margin);

    private PageSurface GetPageSurface(PagePlacement placement)
    {
        if (pageSurfaces.TryGetValue(placement.Index, out PageSurface? existing))
            return existing;

        var sheet = new Canvas
        {
            Background = (Brush)PageLayers.Resources["PagePaperBrush"],
            Clip = new RectangleGeometry(),
        };
        // Tiles hold one pixel per display pixel from the sheet's corner. Scrolling and
        // the native transform kept after a pinch can leave that corner between pixels,
        // which filters every tile. Align it after those transforms are applied.
        ElementCompositionPreview.GetElementVisual(sheet).IsPixelSnappingEnabled = true;
        var surface = new PageSurface(sheet);
        pageSurfaces.Add(placement.Index, surface);
        PageLayers.Children.Add(sheet);
        surface.Arrange(placement, zoom);
        return surface;
    }

    private sealed class PageSurface(Canvas layer)
    {
        private sealed record Raster(FrameworkElement Image, RenderRegion Bounds, DocumentTarget Target, ulong FontGeneration, double Scale)
        {
            internal bool Matches(PageInfo page, double scale) => Target == page.Target &&
                FontGeneration == page.FontGeneration && Scale == scale;
        }
        private readonly Dictionary<PageTile, Raster> rasters = [];
        private readonly List<Raster> fallback = [];
        private (PagePlacement Placement, double Zoom) arrangement;

        public Canvas Layer { get; } = layer;
        public bool HasFallback => fallback.Count != 0;
        public bool HasRasters => rasters.Count != 0;

        public bool Covers(PageInfo page, PageTile tile, double scale) => rasters.TryGetValue(tile, out Raster? raster) &&
            raster.Matches(page, scale);

        private void Remove(Raster raster)
        {
#if RHWP_D3D_TILES
            if (raster.Image is SwapChainPanel panel) DetachPanel(panel);
#endif
            Layer.Children.Remove(raster.Image);
        }

#if RHWP_D3D_TILES
        public void ClearPanels()
        {
            foreach (var (tile, raster) in rasters)
            {
                if (raster.Image is not SwapChainPanel) continue;
                Remove(raster);
                rasters.Remove(tile);
            }
            for (int index = fallback.Count - 1; index >= 0; index--)
            {
                if (fallback[index].Image is not SwapChainPanel) continue;
                Remove(fallback[index]);
                fallback.RemoveAt(index);
            }
        }

        public void CommitPanel(PageInfo page, PageTile tile, PageViewport viewport, SwapChainPanel panel)
        {
            var p = viewport.Pixels;
            double scale = viewport.Scale;
            var bounds = new RenderRegion(p.Left / scale, p.Top / scale, (p.Right - p.Left) / scale,
                (p.Bottom - p.Top) / scale);
            var raster = new Raster(panel, bounds, page.Target, page.FontGeneration, scale);
            rasters.TryGetValue(tile, out var previous);
            Replace(tile, previous, raster);
        }
#endif

        public int Retain(HashSet<PageTile>? keep, PageInfo page, double scale, RenderRegion? nearby, int nearbyLimit)
        {
            int retained = 0;
            // Dictionary.Remove permits the active enumerator to continue.
            foreach ((PageTile tile, Raster raster) in rasters)
            {
                if (keep?.Contains(tile) == true)
                    continue;
                if (retained < nearbyLimit && nearby is not null && raster.Matches(page, scale) &&
                    PageTile.Overlaps(nearby, raster.Bounds))
                {
                    retained++;
                    continue;
                }
                Remove(raster);
                rasters.Remove(tile);
            }
            return retained;
        }

        public int HoldVisibleFallback(PageInfo page, RenderRegion? visible, int limit)
        {
            // The new rasters are already painted above any older fallback.
            // Keep the newest visible surfaces first if two gestures overlap.
            fallback.AddRange(rasters.Values);
            rasters.Clear();
            int kept = 0;
            for (int index = fallback.Count - 1; index >= 0; index--)
            {
                Raster raster = fallback[index];
                if (kept < limit && visible is not null && raster.Target == page.Target &&
                    raster.FontGeneration == page.FontGeneration && PageTile.Overlaps(visible, raster.Bounds))
                {
                    kept++;
                    continue;
                }
                Remove(raster);
                fallback.RemoveAt(index);
            }
            return kept;
        }

        public void ClearFallback()
        {
            foreach (Raster raster in fallback)
                Remove(raster);
            fallback.Clear();
        }

        public void Commit(PageInfo page, PageTile tile, PageViewport viewport, double zoom, PageFrame frame)
        {
            rasters.TryGetValue(tile, out Raster? previous);
            Image image = previous?.Image as Image ?? new Image { Stretch = Stretch.Fill, UseLayoutRounding = false };
            var bitmap = image.Source as WriteableBitmap;
            if (bitmap is null || bitmap.PixelWidth != frame.PixelWidth || bitmap.PixelHeight != frame.PixelHeight)
                bitmap = new WriteableBitmap(frame.PixelWidth, frame.PixelHeight);
            using (Stream pixels = bitmap.PixelBuffer.AsStream())
                pixels.Write(frame.Bgra, 0, frame.BgraLength);
            bitmap.Invalidate();
            if (!ReferenceEquals(image.Source, bitmap))
                image.Source = bitmap;

            double scale = frame.DeviceScale * zoom;
            var raster = new Raster(image, new RenderRegion(frame.OriginX / scale, frame.OriginY / scale,
                frame.PixelWidth / scale, frame.PixelHeight / scale), page.Target, page.FontGeneration, viewport.Scale);
            Replace(tile, previous, raster);
        }

        private void Replace(PageTile tile, Raster? previous, Raster raster)
        {
            bool changed = previous?.Image != raster.Image;
            if (changed || previous?.Bounds != raster.Bounds)
                ArrangeRaster(raster, arrangement.Zoom);
            if (changed)
            {
                Layer.Children.Add(raster.Image);
                if (previous is not null) Remove(previous);
            }
            rasters[tile] = raster;
        }

        public void Arrange(PagePlacement placement, double zoom)
        {
            if (arrangement == (placement, zoom))
                return;

            bool rescaled = arrangement.Zoom != zoom;
            arrangement = (placement, zoom);
            Layer.Width = placement.Width * zoom;
            Layer.Height = placement.Height * zoom;
            ((RectangleGeometry)Layer.Clip!).Rect = new Rect(0, 0, Layer.Width, Layer.Height);
            Canvas.SetLeft(Layer, placement.Left * zoom);
            Canvas.SetTop(Layer, placement.Top * zoom);
            if (rescaled)
                foreach (Raster raster in fallback.Concat(rasters.Values))
                    ArrangeRaster(raster, zoom);
        }

        private static void ArrangeRaster(Raster raster, double zoom)
        {
            RenderRegion bounds = raster.Bounds;
            Canvas.SetLeft(raster.Image, bounds.X * zoom);
            Canvas.SetTop(raster.Image, bounds.Y * zoom);
            raster.Image.Width = bounds.Width * zoom;
            raster.Image.Height = bounds.Height * zoom;
        }
    }
}
