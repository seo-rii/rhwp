using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private readonly Queue<Func<Task>> directActions = new();
    private Task pendingDirectEdits = Task.CompletedTask;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer recoveryTimer;
    private bool directEditing;
    private bool directQueueRunning;
    private bool DeferPageRaster => directQueueRunning;
    private const int MaxDeferredCaretUpdates = 4;
    private int directCaretUpdatesPending;
    private long lastDirectPaint;
    private bool editorWindowActive;
    private ulong viewportCaretVersion;
    private ulong? pendingCaretViewport;
    private ulong? compositionCaretViewport;
    private bool changingInput;
    private string capturedInputText = "";
    private string compositionInputPrefix = "";
    private bool platformComposing;
    private TaskCompletionSource? platformCompositionFinished;
    private bool nativePreviewDisabled;
    private string previewText = "";
    private long previewVersion;
    private sealed record CompositionFeedback(long Sequence, string PaintedBuffer, string Text,
        PageCaret Anchor, DocumentTarget PaintedTarget, DocumentTarget? CommittedTarget, bool ReplacingSelection);

    private long compositionSequence;
    private bool compositionFeedbackPosted;
    private CompositionFeedback? compositionFeedback;
    private (RichTextBlock Text, Run Run)? compositionMeasure;
    private double? shiftedCompositionWidth;
    private (DocumentTarget Target, PageCaret Caret)? lastInputCaret;
    private (double Size, FontFamily? Family, bool LeftOrigin)? directInputFont;
    private uint? dragPointer;
    private TextPosition? dragAnchor;
    private (TextSelection Range, NativeTextUnit Unit)? dragTextUnit;
    private long pointerGesture;
    private long dragVersion;
    private double? preferredX;
    private (DocumentTarget Target, ulong FontGeneration, TextSelection Range, PageCaret? Caret, SelectionRectangle[] Selection)? directGeometry;

    private bool HasActiveComposition => platformComposing || editorInfo?.CompositionId is not null;

    internal void SetWindowActivation(bool active)
    {
        if (editorWindowActive == active)
            return;

        editorWindowActive = active;
        CancelKeyboardNavigation();
        if (!active)
        {
            lastPageClick = null;
            CancelPictureResize();
            CancelPageDrag();
            ClearPageHover();
        }
    }

    private void OnPageBringIntoViewRequested(UIElement sender, BringIntoViewRequestedEventArgs args)
    {
        // The transparent input proxy can request forced scrolling when its native
        // caret changes. The editor scrolls explicitly for document navigation.
        if (ReferenceEquals(args.OriginalSource, DirectInput) || ReferenceEquals(args.TargetElement, DirectInput))
            args.Handled = true;
    }

    private void OnPagePointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse)
            return;
        PointerPoint point = args.GetCurrentPoint(PageCanvas);
        if (!point.Properties.IsLeftButtonPressed)
            return;

        if (IsKeyPressed(VirtualKey.Control) && !IsKeyPressed(VirtualKey.Menu) && !HasActiveComposition &&
            AcceptPageInput(point.Position, out PageInfo cellPage, out Point cellPoint))
        {
            args.Handled = true;
            lastPageClick = null;
            CancelKeyboardNavigation();
            if (continuousPages is { } layout && layout.TryGet(cellPage.Page, out var placement))
                PreferViewportPage(cellPage, placement);
            _ = CommitFormattingFontSizeAsync(restoreEditorFocus: false);
            _ = EnqueueDirectEdit(() => ToggleTableCellAsync(cellPage, cellPoint));
            return;
        }

        CancelKeyboardNavigation();
        ClearTableObjectSelection();
        ClearPictureObjectSelection();
        ClearShapeObjectSelection();
        ClearTableCellBlock();
        if (!AcceptPageInput(point.Position, out PageInfo current, out Point location, allowUnmeasured: true))
        {
            lastPageClick = null;
            return;
        }

        args.Handled = true;
        // The new document selection is queued before the textbox loses focus.
        _ = CommitFormattingFontSizeAsync(restoreEditorFocus: false);
        PageClick? click = BeginPageClick(current, args.GetCurrentPoint(Root).Position, point.Timestamp);
        PageCanvas.CapturePointer(args.Pointer);
        dragPointer = args.Pointer.PointerId;
        StartPageDragScroll();
        if (click is not null) BeginTablePress(current, location, click);
        QueuePointerSelection(current, location, extend: false, click: click);
    }

    private void OnPagePointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (dragPointer is null && args.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
        {
            UpdateMouseHover(args);
            return;
        }
        if (dragPointer != args.Pointer.PointerId || !ContinueTextDrag(args.GetCurrentPoint(Root).Position))
            return;

        PointerPoint pointer = args.GetCurrentPoint(PageScroll);
        if (!pointer.Properties.IsLeftButtonPressed)
            return;

        if (UpdateTableDrag(args.GetCurrentPoint(Root).Position))
        {
            args.Handled = true;
            return;
        }

        Point point = OutsidePageViewport(pointer.Position)
            ? PageDragEdgePoint(pointer.Position) : args.GetCurrentPoint(PageCanvas).Position;
        if (!AcceptPageInput(point, out PageInfo current, out Point location, extend: true))
            return;

        args.Handled = true;
        QueuePointerSelection(current, location, extend: true);
    }

    private void OnPagePointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (dragPointer != args.Pointer.PointerId)
            return;

        args.Handled = true;
        StopPageDragScroll();
        Point pointer = args.GetCurrentPoint(PageScroll).Position;
        Point point = OutsidePageViewport(pointer) ? PageDragEdgePoint(pointer) : args.GetCurrentPoint(PageCanvas).Position;
        bool dragged = ContinueTextDrag(args.GetCurrentPoint(Root).Position);
        if (dragged && AcceptPageInput(point, out PageInfo current, out Point location, extend: true))
        {
            if (!FinishTablePress(args.GetCurrentPoint(Root).Position, current, location))
                QueuePointerSelection(current, location, extend: true, final: true);
        }
        else ClearTablePress();
        dragPointer = null;
        PageCanvas.ReleasePointerCapture(args.Pointer);
        UpdateMouseHover(args);
        RefreshFormattingActions();
        if (!dragged && lastPageClick is { Previous: not null } click)
            _ = ShowDoubleClickedObjectPropertiesAsync(click);
    }

    private void OnPagePointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (dragPointer == args.Pointer.PointerId)
            CancelPageDrag();
    }

    private void OnPageTapped(object sender, TappedRoutedEventArgs args)
    {
        args.Handled = SelectFromPageTap(args.PointerDeviceType, args.GetPosition(PageCanvas), args.GetPosition(Root));
    }

    private void OnPageDoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        args.Handled = SelectFromPageTap(args.PointerDeviceType, args.GetPosition(PageCanvas), args.GetPosition(Root));
    }

    private bool SelectFromPageTap(PointerDeviceType device, Point canvasPoint, Point rootPoint)
    {
        if (device == PointerDeviceType.Mouse)
            return false;
        ClearShapeObjectSelection();
        if (!AcceptPageInput(canvasPoint, out PageInfo current, out Point location, allowUnmeasured: true))
        {
            lastPageClick = null;
            return false;
        }

        PageClick? click = RegisterPageClick(current, device, rootPoint, (ulong)Environment.TickCount64 * 1000);
        _ = CommitFormattingFontSizeAsync(restoreEditorFocus: false);
        QueuePointerSelection(current, location, extend: false, click: click, pickDrawingObject: true);
        return true;
    }

    private void OnPageEditKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (HandlePageContextKey(args)) return;
        if (tablePress?.Moved is not null && args.Key == VirtualKey.Escape)
        {
            CancelPageDrag();
            args.Handled = true;
            return;
        }
        if (pictureResizeDrag is not null && args.Key == VirtualKey.Escape)
        {
            CancelPictureResize();
            args.Handled = true;
            return;
        }
        if (TryHandleObjectDelete(args) || TryHandleTableCellKey(args))
        {
            args.Handled = true;
            return;
        }

        if (selectedShape is { } shape && worker.ShapeTextAvailable && args.Key is VirtualKey.F2 or VirtualKey.Enter &&
            !IsKeyPressed(VirtualKey.Control) && !IsKeyPressed(VirtualKey.Menu) && !IsKeyPressed(VirtualKey.Shift))
        {
            args.Handled = true;
            _ = EnqueueDirectEdit(() => EnterShapeTextAsync(shape));
            return;
        }

        if (IsKeyPressed(VirtualKey.Control) && !IsKeyPressed(VirtualKey.Shift) && !IsKeyPressed(VirtualKey.Menu) &&
            TryZoomFromKey(args.Key))
        {
            args.Handled = true;
            return;
        }

        if (TryScrollDocumentKey(args.Key, editingText: ReferenceEquals(FocusManager.GetFocusedElement(Root.XamlRoot), DirectInput)))
        {
            args.Handled = true;
            return;
        }

        bool exitObject = args.Key == VirtualKey.Escape &&
            (selectedTable is not null || selectedPicture is not null || selectedShape is not null);
        if ((!exitObject && (args.Key != VirtualKey.F2 || IsKeyPressed(VirtualKey.Control))) ||
            !DocumentActionsAvailable || page is not PageInfo current)
            return;

        args.Handled = true;
        ClearTableObjectSelection();
        ClearPictureObjectSelection();
        ClearShapeObjectSelection();
        EnqueueDirectEdit(async () =>
        {
            if (editorInfo is { Editing: true, Selection: not null } info && info.Target == current.Target)
            {
                directEditing = true;
                await UpdateDirectGeometryAsync(followCaret: true, focus: true);
                return;
            }

            if (continuousPages is not { } layout || !layout.TryGet(current.Page, out PagePlacement placement))
                return;

            var location = new Point(
                Math.Clamp((PageScroll.HorizontalOffset + 4 - layout.HorizontalInset(ViewZoom, PageScroll.ViewportWidth)) / ViewZoom -
                    placement.Left, 0, Math.Max(0, placement.Width - 1)),
                Math.Clamp((PageScroll.VerticalOffset + 4) / ViewZoom - placement.Top, 0, Math.Max(0, placement.Height - 1)));
            await MovePointerSelectionAsync(current, location, extend: false);
        });
    }

    private bool AcceptPageInput(Point point, out PageInfo current, out Point location, bool extend = false,
        bool allowUnmeasured = false)
    {
        current = null!;
        location = default;
        if (page is not { PageCount: > 0 } active || PinchOwnsViewport || HasActiveComposition ||
            !CanQueueDirectEdit || continuousPages is not { } layout || !layout.Matches(active))
            return false;

        double x = point.X / zoom;
        double y = point.Y / zoom;
        if (!layout.TryHit(x, y, out PagePlacement placement))
        {
            if (!extend)
                return false;
            placement = layout.NearestPage(x, y);
        }

        PageInfo? measured = layout.Measured(active, placement.Index);
        if (measured is null && !extend && !allowUnmeasured)
            return false;

        current = measured ?? layout.Describe(active, placement);
        location = new Point(x - placement.Left, y - placement.Top);
        return true;
    }

    private void QueuePointerSelection(PageInfo current, Point location, bool extend, bool final = false,
        PageClick? click = null, bool pickDrawingObject = false)
    {
        if (continuousPages is { } layout && layout.TryGet(current.Page, out var placement))
            PreferViewportPage(current, placement);
        long gesture = extend ? pointerGesture : ++pointerGesture;
        long version = ++dragVersion;
        EnqueueDirectEdit(() =>
            !extend || final || (gesture == pointerGesture && version == dragVersion)
                ? MovePointerSelectionAsync(current, location, extend, click, selectTableBorder: !extend,
                    pickDrawingObject: click is not null || pickDrawingObject)
                : Task.CompletedTask);
    }

    private async Task<bool> MovePointerSelectionAsync(PageInfo original, Point location, bool extend,
        PageClick? click = null, bool selectTableBorder = false, bool pickDrawingObject = false)
    {
        if (!extend)
        {
            dragAnchor = null;
            dragTextUnit = null;
        }
        if (page is not PageInfo activePage || activePage.Target.DocumentId != original.Target.DocumentId ||
            continuousPages is not { } layout || !layout.TryGet(original.Page, out PagePlacement placement))
            return false;

        CancellationToken token = CancellationToken.None;
        PageInfo? measured = layout.Measured(activePage, placement.Index);
        PageInfo current = measured ?? await worker.GetPageAsync(activePage, placement.Index, token);
        if (measured is null)
        {
            if (!ReferenceEquals(layout, continuousPages) || page is not { } visibleDocument || !layout.Matches(visibleDocument) ||
                !layout.Matches(current))
                return false;
            if (ApplyPageMeasurements(layout, [current]))
                QueueRender(priorityPage: current.Page);
        }
        if (extend)
        {
            // A captured drag can pass through the canvas margin or between sheets.
            location = new Point(Math.Clamp(location.X, 0, Math.Max(0, current.Width - 1)),
                Math.Clamp(location.Y, 0, Math.Max(0, current.Height - 1)));
        }
        else if (location.X >= current.Width || location.Y >= current.Height)
        {
            return false;
        }

        if (extend && selectedTableCells is not null)
            return await ExtendTableCellBlockAsync(current, location);

        if (selectTableBorder &&
            await FindTableContextAsync(current, location, borderOnly: true) is { } table)
        {
            if (click is not null)
                click.Table = table;
            await SelectTableObjectAsync(table, preservePointer: click is not null);
            return false;
        }

        // The outline selects the object. Only a scalar hit owned by this
        // exact shape can enter its text through the usual caret/IME pipeline.
        TextHit? hit = null;
        if (pickDrawingObject && await worker.GetDrawingObjectAtAsync(current, location.X, location.Y,
            pictureLimits is { MaxDimension: > 0 }, token) is { } drawing)
        {
            if (drawing.Shape is { } shape)
            {
                var context = new ShapeContext(current, shape);
                if (worker.ShapeTextAvailable && IsShapeInterior(shape, location))
                {
                    hit = await worker.HitTestAsync(current, location.X, location.Y, token);
                    if (hit?.Caret?.Page != current.Page || !shape.Address.OwnsText(hit.Position))
                    {
                        // Selecting a blank shape must not create its first text box.
                        if (click?.Previous?.Shape is { } previous && previous.Shape.Address.Matches(shape.Address) &&
                            await EnterShapeTextAsync(context, preservePointer: true))
                            return true;
                        hit = null;
                    }
                }
                if (hit is not null)
                    shapeTextOwner = shape.Address;
                else
                {
                    if (click is not null)
                        click.Shape = context;
                    SelectShapeObject(context, preservePointer: click is not null);
                    return false;
                }
            }
            else if (drawing.Picture is { } picture)
            {
                var context = new PictureContext(current, picture);
                if (click is not null)
                    click.Picture = context;
                SelectPictureObject(context, preservePointer: click is not null);
                return false;
            }
        }

        hit ??= await worker.HitTestAsync(current, location.X, location.Y, token);
        if (hit?.Caret?.Page != current.Page)
        {
            if (extend)
                return await ExtendTableCellBlockAsync(current, location);
            if (!pickDrawingObject && click is null && await FindPictureContextAsync(current, location) is { } picture)
            {
                SelectPictureObject(picture);
                return false;
            }
            if (await worker.SelectTableCellsAsync(current, token, point: new(location.X, location.Y)) is not { } cell)
                return false;
            PageCaret? cellCaret = await TryGetCellCaretAsync(current, cell.Focus, token);
            if (cellCaret?.Page != current.Page)
            {
                dragAnchor = cell.Anchor;
                SetTableCellBlock(current, cell, CellSelectionPhase.Cell);
                return false;
            }
            hit = new TextHit(cell.Focus, cellCaret);
        }

        if (hit is null)
            return false;
        if (!extend)
            dragAnchor = hit.Position;
        if (dragAnchor is not TextPosition anchor || anchor.Section != hit.Position.Section)
            return false;
        if ((anchor.CellPath.Length != 0 || hit.Position.CellPath.Length != 0) &&
            !SharesTextLeaf(anchor, hit.Position) &&
            (!SharesTableCell(anchor, hit.Position) || !await worker.SupportsCellParagraphSelectionAsync(token)))
            return extend && await ExtendTableCellBlockAsync(current, location);

        var selection = new TextSelection(anchor, hit.Position);
        if (click is not null)
            click.TextHit = hit.Position;
        if (extend && dragTextUnit is { } unitDrag)
        {
            TextSelection initial = unitDrag.Range;
            bool backward = CompareInTextContainer(hit.Position, initial.Anchor) < 0;
            bool forward = CompareInTextContainer(hit.Position, initial.Focus) > 0;
            selection = initial;
            if (backward || forward)
            {
                TextPosition endpoint = hit.Position;
                if (editorInfo is { Editing: true } editing && editing.Target == current.Target &&
                    await worker.SelectTextUnitAsync(current.Target, unitDrag.Unit, hit.Position, token) is { } endpointEdit &&
                    endpointEdit.Outcome.Selection is { } endpointRange)
                {
                    // Native now holds just the endpoint unit. Track it so the
                    // usual selection update restores the full drag range.
                    editorInfo = editing with { Selection = endpointRange };
                    endpoint = backward ? endpointRange.Anchor : endpointRange.Focus;
                }
                selection = new TextSelection(backward ? initial.Focus : initial.Anchor, endpoint);
            }
        }
        if (editorInfo is { Editing: true } active && active.Target == current.Target)
        {
            if (active.Selection is not { } old ||
                !SamePosition(old.Anchor, selection.Anchor) || !SamePosition(old.Focus, selection.Focus))
            {
                EditResult selected = await worker.SetSelectionAsync(current.Target, selection, token);
                editorInfo = active with { Selection = selected.Outcome.Selection };
            }
        }
        else
        {
            editorInfo = await worker.BeginEditAsync(current.Target, selection, token);
        }

        if (!extend && click?.TextUnit is { } textUnit &&
            await worker.SelectTextUnitAsync(current.Target, textUnit, hit.Position, token) is { } unitEdit)
        {
            if (unitEdit.Outcome.Selection is { } unitRange)
                dragTextUnit = (unitRange, textUnit);
            editorInfo = editorInfo! with { Selection = unitEdit.Outcome.Selection };
        }

        if (!extend && !platformComposing)
        {
            if (shapeTextOwner?.OwnsText(hit.Position) != true)
                shapeTextOwner = null;
            ClearTableObjectSelection();
            ClearPictureObjectSelection();
            ClearShapeObjectSelection();
            ClearTableCellBlock();
            EmptyInputControl();
        }
        preferredX = null;
        directEditing = true;
        await UpdateDirectGeometryAsync(followCaret: false, focus: !extend);
        return true;
    }

    private static bool SharesTextLeaf(TextPosition left, TextPosition right) =>
        left.Section == right.Section && left.Paragraph == right.Paragraph &&
        left.CellPath.SequenceEqual(right.CellPath);

    private static bool SharesTableCell(TextPosition left, TextPosition right)
    {
        int depth = left.CellPath.Length;
        if (depth == 0 || right.CellPath.Length != depth || left.Section != right.Section ||
            left.Paragraph != right.Paragraph)
            return false;

        CellPathEntry a = left.CellPath[^1];
        CellPathEntry b = right.CellPath[^1];
        return a.Control == b.Control && a.Cell == b.Cell &&
            left.CellPath.AsSpan(0, depth - 1).SequenceEqual(right.CellPath.AsSpan(0, depth - 1));
    }

    private static bool SamePosition(TextPosition left, TextPosition right) =>
        SharesTextLeaf(left, right) && left.ScalarOffset == right.ScalarOffset &&
        left.InlineAffinity == right.InlineAffinity;

    private bool CanQueueDirectEdit => !closing && !picking && documentRequest is null &&
        (!editorBusy || directQueueRunning);

    private Task EnqueueDirectEdit(Func<Task> action)
    {
        if (!CanQueueDirectEdit)
            return Task.CompletedTask;

        directActions.Enqueue(action);
        if (!directQueueRunning)
        {
            directQueueRunning = true;
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingDirectEdits = finished.Task;
            // TextChanging can run during XAML layout. Capture its text in
            // order and leave visual tree and document operations to the queue.
            if (!DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    await DrainDirectEditsAsync();
                }
                finally
                {
                    finished.TrySetResult();
                }
            }))
            {
                directActions.Clear();
                directQueueRunning = false;
                finished.TrySetResult();
            }
        }
        return pendingDirectEdits;
    }

    private async Task SettleDirectInputAsync()
    {
        if (platformCompositionFinished is { Task: var finished })
        {
            PageCanvas.Focus(FocusState.Programmatic);
            try
            {
                await finished.WaitAsync(TimeSpan.FromSeconds(1));
            }
            catch (TimeoutException)
            {
                StatusText.Text = "입력기 조합이 끝난 뒤 다시 시도하세요.";
            }
        }

        await pendingDirectEdits;
        await CommitFormattingFontSizeAsync(restoreEditorFocus: false);
    }

    private async Task DrainDirectEditsAsync()
    {
        editorBusy = true;
        try
        {
            while (!closing)
            {
                try
                {
                    if (directCaretUpdatesPending != 0 && (directActions.Count == 0 ||
                        directCaretUpdatesPending >= MaxDeferredCaretUpdates || Environment.TickCount64 - lastDirectPaint >= 16))
                    {
                        // The edited line gets a real Skia tile between batches, even
                        // when the next key arrives before the rest of the sheet.
                        bool changed = pendingEditPaint is not null;
                        await PaintDirectInputAsync();
                        await UpdateDirectGeometryAsync(followCaret: pendingCaretViewport == viewportCaretVersion);
                        if (changed && directGeometry is { Caret: { } caret } geometry)
                        {
                            // Wrapping and paragraph joins can move the caret onto another tile.
                            pendingEditPaint = (geometry.Target, caret);
                            await PaintDirectInputAsync();
                        }
                        lastDirectPaint = Environment.TickCount64;
                    }
                    else if (directActions.TryDequeue(out Func<Task>? action))
                    {
                        await action();
                    }
                    else
                    {
                        break;
                    }
                }
                catch (Exception error)
                {
                    try
                    {
                        await CancelNativePreviewAsync();
                    }
                    catch (Exception cleanup)
                    {
                        System.Diagnostics.Debug.WriteLine(cleanup);
                    }
                    if (error is not NativeRequestException { IsUnsupportedTextPosition: true })
                        StatusText.Text = "문서를 편집할 수 없습니다. " + error.Message;
                }
            }
        }
        finally
        {
            directQueueRunning = false;
            editorBusy = false;
            if (!closing)
            {
                ScheduleRender(immediate: true);
                UpdateAutomationDocument(page);
            }
            RefreshButtons();
        }
    }

    private Task EnqueueTextInput(Func<Task> action)
    {
        if (!directQueueRunning)
        {
            renderRequest?.Cancel();
            if (automationRequest is not null)
            {
                automationRequest.Cancel();
                automationDocument = null;
            }
        }
        return EnqueueDirectEdit(action);
    }

    private void OnDirectTextChanging(TextBox sender, TextBoxTextChangingEventArgs args)
    {
        if (changingInput || platformComposing || !directEditing || !CanQueueDirectEdit)
            return;

        string current = sender.Text;
        DirectInputChange change = DirectInputChange.Between(capturedInputText, current);
        capturedInputText = current;
        if (change.RemovedSuffix.Length != 0 || change.InsertedSuffix.Length != 0)
        {
            ulong? caretViewport = CaptureCaretViewport();
            EnqueueTextInput(() => ApplyDirectInputChangeAsync(change, caretViewport));
        }
    }

    private void EmptyInputControl(bool preserveForwardDelete = false)
    {
        capturedInputText = "";
        compositionFeedback = null;
        if (!preserveForwardDelete)
        {
            directInputFont = null;
            ResetForwardDelete();
        }
        PostCompositionFeedback();
        if (DirectInput.Text.Length == 0)
            return;
        changingInput = true;
        try
        {
            DirectInput.Text = "";
        }
        finally
        {
            changingInput = false;
        }
    }

    private ulong? CaptureCaretViewport() => editorWindowActive && !directViewportManipulation && !PinchOwnsViewport
        ? viewportCaretVersion : null;

    private void DeferDirectGeometry(ulong? caretViewport)
    {
        directCaretUpdatesPending++;
        if (caretViewport == viewportCaretVersion)
            pendingCaretViewport = caretViewport;
    }

    private async Task InsertDirectTextAsync(string text, ulong? caretViewport)
    {
        if (!directEditing || page is not PageInfo current || editorInfo?.Editing != true || text.Length == 0)
            return;

        EditResult edit = await worker.ReplaceAsync(current.Target, text, CancellationToken.None);
        preferredX = null;
        await RefreshEditedPageAsync(current, edit);
        DeferDirectGeometry(caretViewport);
    }

    private async Task ApplyDirectInputChangeAsync(DirectInputChange change, ulong? caretViewport)
    {
        if (change.RemovedSuffix.Length == 0)
        {
            await InsertDirectTextAsync(change.InsertedSuffix, caretViewport);
            return;
        }

        if (!directEditing || page is not PageInfo current || editorInfo is not { Editing: true, Selection: { } selection })
            return;

        // The platform can rewrite characters it previously delivered. Replace
        // that suffix only if it still sits immediately before the native caret.
        CancellationToken token = CancellationToken.None;
        ImeEditContext context = await worker.ReadImeEditContextAsync(current.Target, token);
        if (context.CompositionId is not null ||
            !SamePosition(selection.Anchor, selection.Focus) ||
            !SamePosition(context.Selection.Anchor, context.Selection.Focus) ||
            !SamePosition(context.Selection.Focus, selection.Focus) ||
            !SamePosition(context.Context.Position, selection.Focus))
            throw new InvalidOperationException("입력기 조합 중 문서의 커서 위치가 바뀌었습니다.");

        ImeReplacement replacement = change.ReplacementAtCaret(context.Context);
        EditResult edit = await worker.CommitImeAsync(current.Target, context, replacement, null, token);
        preferredX = null;
        await RefreshEditedPageAsync(current, edit);
        DeferDirectGeometry(caretViewport);
    }

    private void OnDirectCompositionStarted(TextBox sender, TextCompositionStartedEventArgs args)
    {
        if (!directEditing || changingInput || platformComposing || !CanQueueDirectEdit)
            return;

        CancelKeyboardNavigation();
        ResetForwardDelete(keepPreparedLine: true);
        compositionInputPrefix = capturedInputText;
        compositionCaretViewport = CaptureCaretViewport();
        platformComposing = true;
        platformCompositionFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        previewVersion++;
        owner?.UpdateTabDragAvailability();
    }

    private void OnDirectCompositionChanged(TextBox sender, TextCompositionChangedEventArgs args)
    {
        if (!directEditing || !platformComposing)
            return;

        long version = ++previewVersion;
        string current = sender.Text;
        if (nativePreviewDisabled)
        {
            SetCompositionFeedback(compositionInputPrefix, current);
            return;
        }
        if (!current.StartsWith(compositionInputPrefix, StringComparison.Ordinal))
        {
            EnqueueDirectEdit(async () =>
            {
                if (version != previewVersion)
                    return;
                nativePreviewDisabled = true;
                await CancelNativePreviewAsync();
            });
            return;
        }

        string text = current[compositionInputPrefix.Length..];
        ulong? caretViewport = compositionCaretViewport;
        EnqueueTextInput(() => version == previewVersion ? SetNativePreviewAsync(text, live: true, caretViewport) :
            Task.CompletedTask);
    }

    private void OnDirectSelectionChanged(object sender, RoutedEventArgs args)
    {
        if (platformComposing)
            PostCompositionFeedback();
    }

    private void OnDirectCompositionEnded(TextBox sender, TextCompositionEndedEventArgs args)
    {
        if (!platformComposing)
            return;
        string current = sender.Text;
        DirectInputChange change = DirectInputChange.Between(compositionInputPrefix, current);
        TaskCompletionSource? finished = platformCompositionFinished;
        platformCompositionFinished = null;
        compositionInputPrefix = "";
        ulong? caretViewport = compositionCaretViewport;
        compositionCaretViewport = null;
        platformComposing = false;
        compositionSequence++;
        compositionFeedback = null;
        PostCompositionFeedback();
        previewVersion++;
        capturedInputText = current;
        EnqueueTextInput(() => FinishNativePreviewAsync(change, caretViewport));
        finished?.TrySetResult();
    }

    private async Task SetNativePreviewAsync(string text, bool live, ulong? caretViewport)
    {
        if (nativePreviewDisabled || previewText == text || page is not PageInfo current)
            return;

        CancellationToken token = CancellationToken.None;
        try
        {
            if (editorInfo?.CompositionId is null)
            {
                if (!live || editorInfo?.Selection is not { } selection ||
                    !SharesTextLeaf(selection.Anchor, selection.Focus))
                    return;

                // Short compositions may finish before a preedit is drawn. Leave those
                // as a single committed edit and avoid taking a speculative snapshot.
                EditResult started = await worker.BeginCompositionAsync(current.Target, token);
                await RefreshEditedPageAsync(current, started);
            }

            if (editorInfo?.CompositionId is not ulong composition)
                return;
            EditResult preview = await worker.UpdateCompositionAsync(current.Target, composition, text, token);
            previewText = text;
            await RefreshEditedPageAsync(current, preview);
        }
        catch (NativeRequestException error) when (error.Code is "limitExceeded" or "unsupported")
        {
            nativePreviewDisabled = true;
            await CancelNativePreviewAsync();
            if (live && platformComposing)
                SetCompositionFeedback(compositionInputPrefix, DirectInput.Text);
            return;
        }

        if (live)
            DeferDirectGeometry(caretViewport);
    }

    private async Task FinishNativePreviewAsync(DirectInputChange change, ulong? caretViewport)
    {
        try
        {
            if (change.RemovedSuffix.Length != 0)
            {
                await CancelNativePreviewAsync();
                await ApplyDirectInputChangeAsync(change, caretViewport);
                return;
            }

            string text = change.InsertedSuffix;
            if (text.Length == 0)
            {
                await CancelNativePreviewAsync();
            }
            else
            {
                await SetNativePreviewAsync(text, live: false, caretViewport);
                if (page is PageInfo current && editorInfo?.CompositionId is ulong composition)
                {
                    EditResult edit = await worker.CommitCompositionAsync(current.Target, composition, CancellationToken.None);
                    await RefreshEditedPageAsync(current, edit);
                }
                else
                {
                    await InsertDirectTextAsync(text, caretViewport);
                }
            }
        }
        finally
        {
            nativePreviewDisabled = false;
            previewText = "";
            preferredX = null;
            DeferDirectGeometry(caretViewport);
        }
    }

    private async Task CancelNativePreviewAsync()
    {
        if (page is PageInfo current && editorInfo?.CompositionId is ulong composition)
        {
            EditResult cancelled = await worker.CancelCompositionAsync(current.Target, composition, CancellationToken.None);
            await RefreshEditedPageAsync(current, cancelled);
        }
        previewText = "";
    }

    private void SetCompositionFeedback(string before, string buffer, bool submitting = false)
    {
        if (compositionFeedback is { } feedback && page?.Target.DocumentId == feedback.PaintedTarget.DocumentId)
        {
            // Carry forward the whole unpainted suffix, including preceding committed syllables.
            compositionFeedback = buffer.StartsWith(feedback.PaintedBuffer, StringComparison.Ordinal)
                ? feedback with
                {
                    Sequence = compositionSequence,
                    Text = buffer[feedback.PaintedBuffer.Length..],
                    CommittedTarget = submitting ? null : feedback.CommittedTarget,
                }
                : null;
        }
        else
            compositionFeedback = CreateCompositionFeedback(before, buffer);
        if (!submitting && !platformComposing && compositionFeedback is { Text.Length: 0, CommittedTarget: null })
            compositionFeedback = null;
        PostCompositionFeedback();
    }

    private CompositionFeedback? CreateCompositionFeedback(string before, string buffer) =>
        page is { } current && lastInputCaret is { } position && position.Target == current.Target &&
        buffer.Length > before.Length && buffer.StartsWith(before, StringComparison.Ordinal)
            ? new CompositionFeedback(compositionSequence, before, buffer[before.Length..], position.Caret,
                position.Target, null, editorInfo?.Selection is { } selection &&
                    !SamePosition(selection.Anchor, selection.Focus))
            : null;

    private void PostCompositionFeedback()
    {
        if (compositionFeedbackPosted)
            return;
        compositionFeedbackPosted = DispatcherQueue.TryEnqueue(() =>
        {
            compositionFeedbackPosted = false;
            DrawCompositionFeedback();
        });
    }

    private void DrawCompositionFeedback()
    {
        shiftedCompositionWidth = null;
        if (forwardDeleteOverlay is not null)
            forwardDeleteOverlay.Visibility = Visibility.Collapsed;
        DirectCompositionFallback.Visibility = Visibility.Collapsed;
        if (TryDrawInlineComposition())
            return;

        DirectCompositionHint.Visibility = Visibility.Collapsed;
        if (editLine is { Requested: > 0 } deleting && DrawForwardDelete(deleting))
            return;
        DirectCaret.Visibility = Visibility.Collapsed;
    }

    private bool TryDrawInlineComposition()
    {
        if (compositionFeedback is not { } feedback || page?.Target.DocumentId != feedback.PaintedTarget.DocumentId)
            return false;

        if (feedback.CommittedTarget is { } target &&
            pageSurfaces.TryGetValue(feedback.Anchor.Page, out PageSurface? surface) &&
            surface.ContainsCommittedPoint(target, new Point(feedback.Anchor.X, feedback.Anchor.Y)))
        {
            // Once the confirmed prefix is painted, continue the live composition at its native caret.
            compositionFeedback = platformComposing ? CreateCompositionFeedback(capturedInputText, DirectInput.Text) : null;
            if (compositionFeedback is not { } remaining)
                return false;
            feedback = remaining;
        }

        PageCaret anchor = feedback.Anchor;
        if (feedback.Text.Length == 0 || continuousPages?.TryGet(anchor.Page, out PagePlacement placement) != true)
            return false;

        double x = (placement.Left + anchor.X) * zoom;
        double y = (placement.Top + anchor.Y) * zoom;
        double height = anchor.Height * zoom;
        if (DirectCompositionRun.Text != feedback.Text)
            DirectCompositionRun.Text = feedback.Text;
        DirectCompositionText.FontSize = directInputFont is { } font ? font.Size * zoom : InputFontSize(height);
        DirectCompositionText.FontFamily = directInputFont?.Family ?? DirectInput.FontFamily;
        DirectCompositionText.LineHeight = height;
        DirectCompositionHint.Visibility = Visibility.Visible;
        if (!feedback.ReplacingSelection && !PrepareCompositionSpace(feedback))
        {
            DirectCompositionHint.Visibility = Visibility.Collapsed;
            DirectCompositionFallback.Text = feedback.Text;
            DirectCompositionFallback.Visibility = Visibility.Visible;
            ShowDirectCaret(x, y, height);
            return true;
        }
        Canvas.SetLeft(DirectCompositionHint, x);
        Canvas.SetTop(DirectCompositionHint, y);
        UpdateCompositionCaret();
        return true;
    }

    private bool PrepareCompositionSpace(CompositionFeedback feedback)
    {
        if (forwardDeleteProbe is not { } probe || probe.Target != feedback.PaintedTarget ||
            !pageSurfaces.TryGetValue(feedback.Anchor.Page, out PageSurface? surface) ||
            !surface.HasFrame(probe.Frame))
            return false;
        if (editLineAtEnd)
            return true;
        if (editLine is not { Requested: 0 } line || line.Anchor != feedback.Anchor)
            return false;

        double width = MeasureCompositionWidth(feedback.Text);
        double advance = width / zoom;
        if (advance <= 0 || advance > line.FreeWidth ||
            !DrawShiftedEditLine(line, line.Anchor.X, advance, line.Bounds.Right - line.Anchor.X + advance))
            return false;
        shiftedCompositionWidth = width;
        return true;
    }

    private double MeasureCompositionWidth(string text)
    {
        if (compositionMeasure is null)
        {
            var run = new Run();
            var paragraph = new Paragraph { Inlines = { run } };
            var block = new RichTextBlock
            {
                TextWrapping = DirectCompositionText.TextWrapping,
                LineStackingStrategy = DirectCompositionText.LineStackingStrategy,
                Blocks = { paragraph },
            };
            compositionMeasure = (block, run);
        }

        // Keep the on-screen run arranged so its text pointers can move the caret.
        var (probe, probeRun) = compositionMeasure.Value;
        probe.FontSize = DirectCompositionText.FontSize;
        probe.FontFamily = DirectCompositionText.FontFamily;
        probe.LineHeight = DirectCompositionText.LineHeight;
        if (probeRun.Text != text)
            probeRun.Text = text;
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width;
    }

    private void OnCompositionLayoutUpdated(object? sender, object args) => UpdateCompositionCaret();

    private void UpdateCompositionCaret()
    {
        if (DirectCompositionHint.Visibility != Visibility.Visible || compositionFeedback is not { } feedback)
            return;

        int offset = feedback.Text.Length;
        if (platformComposing && feedback.Sequence == compositionSequence)
        {
            offset = Math.Clamp(DirectInput.SelectionStart + DirectInput.SelectionLength - feedback.PaintedBuffer.Length,
                0, offset);
        }

        if (offset == feedback.Text.Length && shiftedCompositionWidth is double width)
        {
            ShowDirectCaret(Canvas.GetLeft(DirectCompositionHint) + width,
                Canvas.GetTop(DirectCompositionHint), DirectCompositionText.LineHeight);
            return;
        }

        // RichTextBlock exposes the glyph edge after XAML lays out the run.
        LogicalDirection direction = offset == feedback.Text.Length ? LogicalDirection.Backward : LogicalDirection.Forward;
        TextPointer? position = offset == feedback.Text.Length ? DirectCompositionRun.ContentEnd :
            DirectCompositionRun.ContentStart.GetPositionAtOffset(offset, direction);
        if (position?.GetCharacterRect(direction) is { Height: > 0 } edge)
        {
            ShowDirectCaret(Canvas.GetLeft(DirectCompositionHint) + edge.X,
                Canvas.GetTop(DirectCompositionHint), DirectCompositionText.LineHeight);
        }
    }

    private static double InputFontSize(double height) => Math.Clamp(height * 0.8, 9, 48);

    private void ShowDirectCaret(double x, double y, double height)
    {
        HideNavigationCaret();
        Canvas.SetLeft(DirectCaret, x);
        Canvas.SetTop(DirectCaret, y);
        DirectCaret.Height = height;
        DirectCaret.Visibility = Visibility.Visible;
    }

    private async void OnDirectPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (HandlePageContextKey(args)) return;
        if (tablePress?.Moved is not null && args.Key == VirtualKey.Escape)
        {
            CancelPageDrag();
            args.Handled = true;
            return;
        }
        if (!directEditing || IsKeyPressed(VirtualKey.Menu))
            return;

        bool control = IsKeyPressed(VirtualKey.Control);
        bool shift = IsKeyPressed(VirtualKey.Shift);
        if (control && args.Key == VirtualKey.S)
        {
            args.Handled = true;
            await SaveDocumentAsync(saveAs: shift);
            RestorePageEditFocus();
            return;
        }
        if (HasActiveComposition)
            return;

        if (TryScrollDocumentKey(args.Key, editingText: true))
        {
            args.Handled = true;
            return;
        }

        if (control && !shift && args.Key is VirtualKey.F or VirtualKey.H or VirtualKey.F2)
        {
            args.Handled = true;
            await ShowSearchPanelAsync(replace: args.Key != VirtualKey.F);
            return;
        }

        if (control && args.Key == VirtualKey.Enter && CanInsertLayoutBreak)
        {
            args.Handled = true;
            EmptyInputControl();
            _ = QueueLayoutBreakAsync(column: shift);
            return;
        }

        if (TryHandleObjectDelete(args) || TryHandleTableCellKey(args))
        {
            args.Handled = true;
            return;
        }

        if (control && !shift && TryZoomFromKey(args.Key))
        {
            args.Handled = true;
            return;
        }

        if (control && args.Key is VirtualKey.Z or VirtualKey.Y)
        {
            args.Handled = true;
            EmptyInputControl();
            bool redo = args.Key == VirtualKey.Y || shift;
            EnqueueDirectEdit(() => EditHistoryAsync(redo));
            return;
        }
        if (control && args.Key is VirtualKey.C or VirtualKey.X or VirtualKey.V)
        {
            args.Handled = true;
            if (args.Key != VirtualKey.C)
                EmptyInputControl();
            EnqueueClipboardAction(args.Key);
            return;
        }

        if (!control && args.Key == VirtualKey.Tab &&
            editorInfo?.Selection?.Focus is { CellPath.Length: > 0 } tabFocus && !InShapeParagraph(tabFocus))
        {
            args.Handled = true;
            EmptyInputControl();
            ulong? viewport = CaptureCaretViewport();
            _ = EnqueueDirectEdit(() => NavigateDirectTableCellAsync(shift, viewport));
            return;
        }

        NativeEditKey? key = control
            ? args.Key == VirtualKey.A ? NativeEditKey.SelectAll : null
            : args.Key switch
            {
                VirtualKey.Left => NativeEditKey.MoveLeft,
                VirtualKey.Right => NativeEditKey.MoveRight,
                VirtualKey.Up => NativeEditKey.MoveUp,
                VirtualKey.Down => NativeEditKey.MoveDown,
                VirtualKey.Home => NativeEditKey.Home,
                VirtualKey.End => NativeEditKey.End,
                VirtualKey.Back => NativeEditKey.DeleteBackward,
                VirtualKey.Delete => NativeEditKey.DeleteForward,
                VirtualKey.Enter => NativeEditKey.SplitParagraph,
                _ => null,
            };
        if (key is NativeEditKey command)
        {
            args.Handled = true;
            if (command == NativeEditKey.DeleteForward && editLine is { CanDelete: true })
            {
                QueueForwardDelete();
                return;
            }
            EmptyInputControl();
            ulong? viewport = CaptureCaretViewport();
            if (command is NativeEditKey.DeleteBackward or NativeEditKey.DeleteForward)
                _ = EnqueueTextInput(() => ApplyDirectKeyAsync(command, shift, viewport));
            else
                _ = EnqueueDirectEdit(() => ApplyDirectKeyAsync(command, shift, viewport));
        }
    }

    private static bool IsKeyPressed(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private async Task NavigateDirectTableCellAsync(bool previous, ulong? viewport)
    {
        if (page is not PageInfo current || editorInfo?.Selection is not { Focus.CellPath.Length: > 0 })
            return;

        EditResult edit = await worker.NavigateTableCellAsync(current.Target, previous, CancellationToken.None);
        preferredX = null;
        await RefreshEditedPageAsync(current, edit);
        await UpdateDirectGeometryAsync(followCaret: viewport == viewportCaretVersion, keyboard: true);
    }

    private async Task ApplyDirectKeyAsync(NativeEditKey key, bool extendSelection, ulong? viewport)
    {
        if (page is not PageInfo current || editorInfo?.Selection is not { } selection)
            return;

        CancellationToken token = CancellationToken.None;
        if (selection.Focus.CellPath.Length != 0 && key != NativeEditKey.SplitParagraph &&
            !await worker.SupportsCellTextNavigationAsync(token))
        {
            if (key is NativeEditKey.DeleteBackward or NativeEditKey.DeleteForward &&
                !SamePosition(selection.Anchor, selection.Focus))
            {
                EditResult removed = await worker.ReplaceAsync(current.Target, "", token);
                await RefreshEditedPageAsync(current, removed);
                DeferDirectGeometry(viewport);
                return;
            }
            StatusText.Text = "이 Native 라이브러리는 표 셀 방향키와 삭제 명령을 지원하지 않습니다.";
            return;
        }

        NativeCommandResult result = await worker.ExecuteEditCommandAsync(current.Target, key, token, extendSelection,
            preferredX);
        preferredX = result.PreferredX;
        await RefreshEditedPageAsync(current, result.Edit);
        if (key is NativeEditKey.DeleteBackward or NativeEditKey.DeleteForward)
        {
            DeferDirectGeometry(viewport);
            return;
        }
        bool movement = key is NativeEditKey.MoveLeft or NativeEditKey.MoveRight or NativeEditKey.MoveUp or
            NativeEditKey.MoveDown or NativeEditKey.Home or NativeEditKey.End;
        await UpdateDirectGeometryAsync(followCaret: viewport == viewportCaretVersion, keyboard: movement);
    }

    private async Task UpdateDirectGeometryAsync(bool followCaret, bool focus = false, bool keyboard = false)
    {
        directCaretUpdatesPending = 0;
        pendingCaretViewport = null;
        if (!directEditing || page is not PageInfo current || editorInfo?.Selection is not { } selection)
            return;

        ulong? caretViewport = CaptureCaretViewport();
        CancellationToken token = CancellationToken.None;
        PageCaret? caret = await worker.CaretAsync(current.Target, selection.Focus, token);
        SelectionRectangle[] rectangles = SamePosition(selection.Anchor, selection.Focus) ? [] :
            await worker.GetSelectionRectanglesAsync(current, selection, token);
        if (caret is not null && rectangles.Length == 0 && !platformComposing &&
            (focus || (directInputFont is null && capturedInputText.Length == 0)))
        {
            // Resolve the insertion style at the caret, before the next typing burst.
            // Font size is stored in hundredths of a point, converted to 96-DPI units here.
            await ReadDirectInputFontAsync(current, selection, token);
        }
        if (page is not { } active || active.Target != current.Target || active.FontGeneration != current.FontGeneration)
            return;

        directGeometry = (current.Target, current.FontGeneration, selection, caret, rectangles);
        if (caret is not null && pendingEditPaint?.Target == current.Target)
            pendingEditPaint = (current.Target, caret);
        if (followCaret && caret is not null && caretViewport == viewportCaretVersion &&
            await EnsurePagePlacementAsync(current, caret.Page, token) is { } placement &&
            caretViewport == viewportCaretVersion)
            ShowDocumentPoint(placement, caret.X, caret.Y, caret.Height, keyboard);
        DrawDirectGeometry(keyboard && followCaret && caretViewport == viewportCaretVersion);
        PrepareDirectEditLine();
        if (focus && caret is not null && editorWindowActive)
        {
            PageCanvas.UpdateLayout();
            DirectInput.Focus(FocusState.Programmatic);
        }
    }

    private async Task ReadDirectInputFontAsync(PageInfo current, TextSelection selection, CancellationToken token)
    {
        try
        {
            NativeSelectionFormatting? formatting = await worker.GetSelectionFormattingAsync(current.Target,
                current.FontGeneration, selection, token);
            if (page is not { } active || active.Target != current.Target || active.FontGeneration != current.FontGeneration)
                return;
            directInputFont = null;
            if (formatting is { FontSize: { Kind: "uniform", Value: > 0 } size })
            {
                string? family = formatting.FontNames?.FirstOrDefault() is { Kind: "uniform" } name ? name.Value : null;
                directInputFont = (size.Value / 75.0, string.IsNullOrWhiteSpace(family) ? null : new FontFamily(family),
                    string.Equals(formatting.Alignment, "left", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(formatting.Alignment, "justify", StringComparison.OrdinalIgnoreCase));
            }
        }
        catch (Exception error)
        {
            // Text entry remains available when the engine cannot inspect the insertion style.
            System.Diagnostics.Debug.WriteLine(error);
        }
    }

    private void DrawDirectGeometry(bool keyboard = false)
    {
        if (selectionMarks.Parent is null)
            DirectEditOverlay.Children.Add(selectionMarks);
        selectionMarks.Children.Clear();
        DrawCompositionFeedback();
        if (page is not PageInfo current || directGeometry is not { } geometry ||
            geometry.Target != current.Target || geometry.FontGeneration != current.FontGeneration ||
            continuousPages is not { } layout)
        {
            HideNavigationCaret();
            return;
        }

        foreach (SelectionRectangle rectangle in geometry.Selection)
            if (layout.TryGet(rectangle.Page, out PagePlacement placement) &&
                rectangle.Bounds.Width > 0 && rectangle.Bounds.Height > 0)
                DrawMark(placement.Left + rectangle.Bounds.X, placement.Top + rectangle.Bounds.Y,
                    rectangle.Bounds.Width * zoom, rectangle.Bounds.Height * zoom,
                    (Brush)DirectEditOverlay.Resources["DirectSelectionBrush"], 0.32, selectionMarks);

        if (geometry.Caret is not { Height: > 0 } caret || !layout.TryGet(caret.Page, out PagePlacement caretPage))
        {
            HideNavigationCaret();
            return;
        }

        lastInputCaret = (current.Target, caret);
        double x = caretPage.Left + caret.X;
        double y = caretPage.Top + caret.Y;
        if (geometry.Selection.Length == 0 && DirectCaret.Visibility != Visibility.Visible)
            PositionNavigationCaret(caret.Page, x * zoom, y * zoom, caret.Height * zoom, keyboard);
        else
            HideNavigationCaret();

        // Keep the input service's native candidate window anchored while it composes.
        if (platformComposing)
            return;

        DirectInput.Visibility = Visibility.Visible;
        DirectInput.Height = Math.Max(18, caret.Height * zoom);
        DirectInput.FontSize = Math.Clamp(caret.Height * zoom * 0.8, 9, 48);
        Canvas.SetLeft(DirectInput, x * zoom);
        Canvas.SetTop(DirectInput, y * zoom);
    }

    private void DrawMark(double x, double y, double width, double height, Brush brush, double opacity,
        Canvas? overlay = null)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(width) || !double.IsFinite(height))
            return;

        var mark = new Rectangle { Width = width, Height = height, Fill = brush, Opacity = opacity };
        Canvas.SetLeft(mark, x * zoom);
        Canvas.SetTop(mark, y * zoom);
        (overlay ?? DirectEditOverlay).Children.Add(mark);
    }

    private void ClearDirectGeometry()
    {
        directGeometry = null;
        selectionMarks.Children.Clear();
        HideNavigationCaret();
        DrawCompositionFeedback();
        ClearTableObjectSelection();
        ClearShapeObjectSelection();
    }

    private void DismissDirectEditor(bool preservePointer = false)
    {
        shapeTextOwner = null;
        directEditing = false;
        directCaretUpdatesPending = 0;
        pendingCaretViewport = null;
        compositionCaretViewport = null;
        platformComposing = false;
        platformCompositionFinished?.TrySetResult();
        platformCompositionFinished = null;
        compositionInputPrefix = "";
        nativePreviewDisabled = false;
        previewText = "";
        if (!preservePointer)
        {
            ClearTablePress();
            StopPageDragScroll();
            dragPointer = null;
            lastPageClick = null;
            pointerGesture++;
        }
        dragAnchor = null;
        dragTextUnit = null;
        preferredX = null;
        previewVersion++;
        compositionSequence++;
        compositionFeedback = null;
        lastInputCaret = null;
        ClearDirectGeometry();
        ClearTableCellBlock();
        DirectInput.Visibility = Visibility.Collapsed;
        EmptyInputControl();
    }

    private void RestorePageEditFocus()
    {
        if (closing || !editorWindowActive || refreshingPropertySelection)
            return;
        if (directEditing && DirectInput.Visibility == Visibility.Visible &&
            DirectInput.Focus(FocusState.Programmatic))
            return;
        if (page is not null && PageCanvas.IsLoaded && !PageCanvas.Focus(FocusState.Programmatic))
            PageScroll.Focus(FocusState.Programmatic);
    }
}
