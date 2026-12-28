using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor : UserControl
{
    private const string IdleStatus = "HWP, HWPX 또는 PDF 파일을 여세요.";
    private const string RenderingStatus = "쪽 표시 중…";
    private const double MinZoom = 0.5;
    private const double MaxZoom = 4;
    private static readonly TimeSpan WindowCloseTimeout = TimeSpan.FromSeconds(12);
    private readonly NativeWorkerDispatcher worker = new();
    private TaskCompletionSource viewLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DispatcherQueueTimer renderTimer;
    private CancellationTokenSource? documentRequest;
    private CancellationTokenSource? renderRequest;
    private PageInfo? page;
    private string? fileName;
    private string? documentError;
    private ulong viewVersion;
    private double zoom = 1;
    private bool picking;
    private bool confirmingClose;
    private bool closing;
    private MainWindow? owner;
    private XamlRoot? observedXamlRoot;
    private (double Left, double Top, float Scale)? suspendedView;
    private bool capabilitiesStarted;
    private MainWindow OwnerWindow => owner ?? throw new InvalidOperationException("The document editor has no window.");
    private AppWindow AppWindow => OwnerWindow.AppWindow;
    private DocumentViewAccess ViewAccess => new(page,
        Busy: closing || editorBusy || directQueueRunning || picking || documentRequest is not null ||
            HasActiveComposition || pageAreaEdit is not null,
        Saving: backgroundAutoSave is not null, Exporting: pdfCancellation is not null);
    private bool DocumentActionsAvailable => ViewAccess.CanUseDocument;
    private bool ViewActionsAvailable => ViewAccess.CanView;
    private bool CanUsePartialFile => ViewAccess.CanUsePartialFile(saveLocation?.DocumentId, editorInfo?.IsDirty == true);

    public DocumentEditor()
    {
        InitializeComponent();
        InitializeChromeMotion();
        ApplyEditorPreferences(EditorPreferences.Default);
        Root.AddHandler(UIElement.DragOverEvent, new DragEventHandler(OnFilesDragOver), handledEventsToo: true);
        Root.AddHandler(UIElement.DropEvent, new DragEventHandler(OnFilesDropped), handledEventsToo: true);
        InitializeViewportNavigation();
        Root.AddHandler(UIElement.KeyDownEvent, new Microsoft.UI.Xaml.Input.KeyEventHandler((_, _) =>
            lastWorkspaceInput = Environment.TickCount64), handledEventsToo: true);
        Root.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) =>
            lastWorkspaceInput = Environment.TickCount64), handledEventsToo: true);
        PageCanvas.AutomationStarted += () =>
        {
            if (!closing && suspendedView is null)
                UpdateAutomationDocument(page);
        };
        searchUiReady = true;
        renderTimer = DispatcherQueue.CreateTimer();
        renderTimer.Interval = TimeSpan.FromMilliseconds(32);
        renderTimer.IsRepeating = false;
        renderTimer.Tick += OnRenderTick;
        recoveryTimer = DispatcherQueue.CreateTimer();
        recoveryTimer.IsRepeating = false;
        recoveryTimer.Tick += OnRecoveryTick;
    }

    internal void AttachToWindow(MainWindow window)
    {
        if (owner is not null)
            throw new InvalidOperationException("The document editor already belongs to a window.");

        owner = window;
    }

    internal void DetachFromWindow()
    {
        historyWindow?.Cancel();
        CancelObjectPropertiesForTabTransfer();
        SetWindowActivation(false);
        viewLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        owner = null;
    }

    internal MainWindow? WindowOwner => owner;
    internal bool HasDocument => fileName is not null || HasPendingWorkspace;
    private PdfOpenLayout? PdfSource => saveLocation?.Location.PdfLayout;
    internal string DocumentTitle => (fileName ?? pendingWorkspaceTab?.Title ?? UntitledDocumentName) +
        (PdfSource is { } layout ? $" [{PdfOpenContract.Label(layout)}]" : "") +
        (editorInfo?.IsDirty == true || PendingWorkspaceDirty ? " *" : "");
    internal bool CanSwitchAway => !closing && !confirmingClose && !picking && pdfCancellation is null &&
        documentRequest is null && pageAreaEdit is null && (!editorBusy || directQueueRunning);
    internal bool CanTransferView => ViewAccess.CanTransferView(CanSwitchAway, dragPointer is not null || PinchOwnsViewport);

    internal async Task SettleForTabSwitchAsync()
    {
        if (backgroundAutoSave is { } saving) await saving.Task;
        await SettleDirectInputAsync();
    }

    internal FrameworkElement GetTitleBarContent(bool hasBackdrop)
    {
        MenuBarPlaceholder.Child = null;
        HeaderFallback.Visibility = hasBackdrop ? Visibility.Collapsed : Visibility.Visible;
        return TitleBarLeadingContent;
    }

    internal void SuspendView()
    {
        suspendedView ??= (PageScroll.HorizontalOffset, PageScroll.VerticalOffset, PageScroll.ZoomFactor);
        foreach (var accelerator in Root.KeyboardAccelerators)
            accelerator.IsEnabled = false;
        SetWindowActivation(false);
        pendingSearch?.Cancel();
        renderRequest?.Cancel();
        renderTimer.Stop();
        UpdateAutomationDocument(null);
    }

    internal void ResumeView(bool restoreFocus)
    {
        if (suspendedView is not { } view || Visibility != Visibility.Visible ||
            !Root.IsLoaded || Root.XamlRoot != owner?.Content.XamlRoot)
            return;

        // A switch within one window keeps the page visuals and scroll offsets in place.
        // Moving the editor to a different XamlRoot may require restoring the viewport.
        PageScroll.UpdateLayout();
        directViewportManipulation = false;
        pinchZoom.Settle(PageScroll.ZoomFactor);
        float? restoreScale = view.Scale == pinchZoom.Scale ? null : view.Scale;
        if (restoreScale is not null || Math.Abs(PageScroll.HorizontalOffset - view.Left) > 0.5 ||
            Math.Abs(PageScroll.VerticalOffset - view.Top) > 0.5)
        {
            requestedNativeZoom = restoreScale;
            if (!PageScroll.ChangeView(view.Left, view.Top, restoreScale, disableAnimation: true))
                requestedNativeZoom = null;
        }
        suspendedView = null;
        RefreshSearchActions();
        viewportMoving = false;
        foreach (var accelerator in Root.KeyboardAccelerators)
            accelerator.IsEnabled = true;
        if (restoreFocus)
            RestorePageEditFocus();
        UpdateAutomationDocument(page);
        _ = RefreshRecentDocumentsAsync();
        QueueRender();
    }

    internal void ReportTabTransferFailure() => StatusText.Text = "문서 탭을 다른 창으로 옮길 수 없습니다.";

    internal void ShowDocumentOpenError(DocumentEditor failed)
    {
        if (failed.documentError is { } error)
            StatusText.Text = error;
    }

    private async void OnOpenClicked(object sender, RoutedEventArgs args) => await PickAndOpenAsync(false);

    private async void OnOpenPdfEditableClicked(object sender, RoutedEventArgs args) => await PickAndOpenAsync(true);

    private async Task PickAndOpenAsync(bool pdfEditable)
    {
        await SettleDirectInputAsync();
        if (!ViewActionsAvailable)
            return;

        picking = true;
        RefreshButtons();
        string? path = null;
        try
        {
            var picker = new FileOpenPicker(AppWindow.Id);
            if (!pdfEditable)
            {
                picker.FileTypeFilter.Add(".hwp");
                picker.FileTypeFilter.Add(".hwpx");
                picker.FileTypeFilter.Add(".hml");
            }
            picker.FileTypeFilter.Add(".pdf");
            path = (await picker.PickSingleFileAsync())?.Path;
        }
        catch (Exception error)
        {
            if (!closing)
                StatusText.Text = "파일 선택기를 열 수 없습니다. " + error.Message;
        }
        finally
        {
            picking = false;
            if (!closing)
                RefreshButtons();
        }

        if (path is not null && !closing)
            await OwnerWindow.OpenDocumentAsync(path, pdfEditable);
    }

    internal async Task OpenFileInEditorAsync(string path, bool pdfEditable = false)
    {
        if (!ViewActionsAvailable)
            return;

        UnsavedDecision decision = await ResolveUnsavedChangesAsync();
        if (decision == UnsavedDecision.Cancel)
            return;

        OpenedDocument? opened = null;
        bool committed = await ChangeDocumentAsync(async (token, progress) =>
        {
            opened = await OpenAskingPasswordAsync(Path.GetFileName(path), token, password =>
                worker.OpenWithLocationAsync(path, token,
                    discardChanges: decision == UnsavedDecision.Discard, progress: progress, pdfEditable: pdfEditable,
                    preferViewport: !restoringWorkspaceTab, password: password));
            return opened.Page;
        }, Path.GetFileName(path), resetZoom: true, async result =>
        {
            AdoptSaveLocation(result, opened?.Location);
            await ClearRecoveryAsync();
        }, workLabel: "파일 읽는 중…");
        if (committed && opened is not null)
            await RecordRecentDocumentAsync(opened.Location.Path);
    }

    private void OnFilesDragOver(object sender, DragEventArgs args)
    {
        if (ViewActionsAvailable && args.DataView.Contains(StandardDataFormats.StorageItems))
        {
            args.AcceptedOperation = DataPackageOperation.Copy;
            args.Handled = true;
        }
    }

    private async void OnFilesDropped(object sender, DragEventArgs args)
    {
        if (!ViewActionsAvailable || !args.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        args.Handled = true;
        args.AcceptedOperation = DataPackageOperation.Copy;
        var deferral = args.GetDeferral();
        FileDropAction? action = null;
        Point dropPoint = args.GetPosition(PageCanvas);
        DocumentTarget? displayedDocument = page?.Target;
        try
        {
            var files = await args.DataView.GetStorageItemsAsync();
            string[] paths = files.OfType<StorageFile>().Select(file => file.Path).ToArray();
            action = PrepareFileDrop(paths, dropPoint, displayedDocument);
            if (action is null)
                args.AcceptedOperation = DataPackageOperation.None;
        }
        catch (Exception error)
        {
            args.AcceptedOperation = DataPackageOperation.None;
            if (!closing)
                StatusText.Text = "놓은 파일을 읽을 수 없습니다. " + error.Message;
        }
        finally
        {
            deferral.Complete();
        }

        if (action is not null)
            await UseFileDropAsync(action);
    }

    private sealed record FileDropAction(string Path, PageInfo? PicturePage, Point PicturePosition);

    private FileDropAction? PrepareFileDrop(IReadOnlyList<string> paths, Point? dropPoint, DocumentTarget? displayed)
    {
        if (!ViewActionsAvailable)
            return null;
        if (FileActivation.FirstDocumentPath(paths) is { } document)
            return new FileDropAction(document, null, default);
        if (!DocumentActionsAvailable)
            return null;

        bool pictureEnabled = pictureLimits is { InputBytes: > 0 };
        string? picture = pictureEnabled ? FileActivation.FirstPicturePath(paths) : null;
        if (picture is not null && dropPoint is Point point && displayed is { } target && page?.Target == target &&
            AcceptPageInput(point, out PageInfo sheet, out Point location))
            return new FileDropAction(picture, sheet, location);

        StatusText.Text = picture is not null ? "문서의 입력 위치에 그림을 놓으세요." : pictureEnabled
            ? "HWP, HWPX, PDF, PNG 또는 JPEG 파일을 놓으세요." : "HWP, HWPX 또는 PDF 파일을 놓으세요.";
        return null;
    }

    private Task UseFileDropAsync(FileDropAction action) => action.PicturePage is { } sheet
        ? QueuePictureInsertionAsync(action.Path, sheet, dropLocation: action.PicturePosition)
        : OwnerWindow.OpenDocumentAsync(action.Path);

    internal void OnShellFileDrop(IReadOnlyList<string> paths, Point? clientPoint)
    {
        if (!ViewActionsAvailable || Root.XamlRoot is not { } root)
            return;

        Point? point = null;
        if (clientPoint is Point client)
        {
            double scale = root.RasterizationScale;
            point = owner?.Content?.TransformToVisual(PageCanvas)
                .TransformPoint(new Point(client.X / scale, client.Y / scale));
        }
        DocumentTarget? displayed = page?.Target;
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (PrepareFileDrop(paths, point, displayed) is { } action)
                await UseFileDropAsync(action);
        });
    }

    private async void OnCloseClicked(object sender, RoutedEventArgs args) => await OwnerWindow.CloseDocumentAsync(this);

    internal async Task CloseDocumentInEditorAsync()
    {
        UnsavedDecision decision = await ResolveUnsavedChangesAsync();
        if (decision == UnsavedDecision.Cancel)
            return;

        await ChangeDocumentAsync(async (token, _) =>
        {
            await worker.CloseDocumentAsync(token, discardChanges: decision == UnsavedDecision.Discard);
            return null;
        }, null, resetZoom: true, async result =>
        {
            AdoptSaveLocation(result, null);
            await ClearRecoveryAsync();
        });
    }

    private async void OnPreviousClicked(object sender, RoutedEventArgs args)
    {
        if (page is { Page: > 0 } current && ViewActionsAvailable)
            await GoToPageAsync(current, current.Page - 1);
    }

    private async void OnNextClicked(object sender, RoutedEventArgs args)
    {
        if (page is PageInfo current && current.Page + 1 < current.PageCount && ViewActionsAvailable)
            await GoToPageAsync(current, current.Page + 1);
    }

    private async Task<bool> ChangeDocumentAsync(Func<CancellationToken, DocumentWorkProgress?, Task<PageInfo?>> action,
        string? name, bool resetZoom, Func<PageInfo?, Task>? onCommitted = null, string? workLabel = null)
    {
        // Keep an accepted document action in flight until its UI and worker
        // state have both settled. Later open or drop gestures can then retry.
        if (!ViewActionsAvailable)
            return false;

        var progress = workLabel is null ? null : BeginStatusProgress(workLabel, showImmediately: true);
        bool awaitingFirstPaint = false;
        var priorPage = page;
        var priorFile = fileName;
        double priorZoom = ViewZoom;
        ZoomFitMode? priorFitMode = zoomFitMode;
        documentError = null;
        using var request = new CancellationTokenSource();
        documentRequest = request;
        if (progress is not null)
        {
            CancelOpenButton.IsEnabled = true;
            CancelOpenButton.Visibility = Visibility.Visible;
        }
        StatusText.Text = name is null ? "문서 닫는 중…" : "문서 읽는 중…";
        RefreshButtons();
        try
        {
            PageInfo? result;
            try
            {
                await PersistAgentConversationAsync();
                request.Token.ThrowIfCancellationRequested();
                result = await action(request.Token, progress);
            }
            finally
            {
                CancelOpenButton.Visibility = Visibility.Collapsed;
            }
            // If the worker published the new document, apply its successful result
            // even when cancellation was requested while the reply was in flight.
            if (closing)
                return false;
            if (priorPage?.Target.DocumentId != result?.Target.DocumentId)
            {
                historyWindow?.Cancel();
                editorViewMarks = default;
            }
            ClearPage();
            if (resetZoom)
            {
                zoomFitMode = null;
                ResetDocumentZoom(1);
                editorInfo = null;
                InvalidateSearchResults();
            }

            if (!restoringWorkspaceTab) WorkspaceId = Guid.NewGuid();
            lastWorkspaceTab = null;
            workspaceSnapshotTarget = null;
            discardedOnClose = false;
            fileName = name;
            page = result;
            Task? bookkeeping = onCommitted?.Invoke(result);
            UpdateTitle();
            if (result is null)
                StatusText.Text = IdleStatus;
            else
            {
                firstPaintDocument = result.Target.DocumentId;
                SetPageSize(result);
                if (!PinchOwnsViewport)
                    PageScroll.ChangeView(0, 0, null, true);
                StatusText.Text = RenderingStatus;
                openingPaintProgress = progress;
                progress?.SetStage("첫 쪽 표시 중…");
                QueueRender(priorityPage: result.Page);
            }
            if (bookkeeping is not null)
                await bookkeeping;
            SetAgentWorkspaceIdentity(WorkspaceId.ToString("N"));
            await RestoreAgentConversationAsync();
            awaitingFirstPaint = progress is not null && ReferenceEquals(openingPaintProgress, progress);
            return true;
        }
        catch (OperationCanceledException) when (closing || request.IsCancellationRequested)
        {
            if (!closing)
                StatusText.Text = documentError = "문서 열기를 취소했습니다.";
        }
        catch (Exception error)
        {
            if (!closing)
            {
                documentError = "문서 요청을 처리할 수 없습니다. " + error.Message;
                StatusText.Text = documentError;
                if (priorPage is not null)
                    await RestorePageAsync(priorPage, priorFile, priorZoom, priorFitMode, CancellationToken.None);
            }
        }
        finally
        {
            if (!awaitingFirstPaint && progress is not null)
            {
                if (ReferenceEquals(openingPaintProgress, progress)) openingPaintProgress = null;
                progress.Dispose();
            }
            if (ReferenceEquals(documentRequest, request))
            {
                documentRequest = null;
                if (!closing)
                    RefreshButtons();
            }
        }

        return false;
    }

    private async Task RestorePageAsync(PageInfo prior, string? name, double priorZoom, ZoomFitMode? priorFitMode,
        CancellationToken token)
    {
        try
        {
            PageInfo restored = await worker.GetPageAsync(prior, prior.Page, token);
            if (closing || token.IsCancellationRequested)
                return;

            page = restored;
            fileName = name;
            zoomFitMode = priorFitMode;
            ResetDocumentZoom(priorZoom);
            SetPageSize(restored);
            UpdateTitle();
            QueueRender();
        }
        catch (Exception)
        {
            // A replacement may have opened while its layout failed to load.
            // Only a validated previous target can supply the restored page.
        }
    }

    private void ClearPage()
    {
        InvalidateKeyboardViewport();
        requestedNativeZoom = null;
        DismissDirectEditor();
        page = null;
        UpdateAutomationDocument(null);
        DrawSearchHighlight(null);
        renderRequest?.Cancel();
        renderTimer.Stop();
        ResetContinuousPages();
    }

    internal Task WaitForLoadedAsync() => viewLoaded.Task;

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        observedXamlRoot = Root.XamlRoot;
        if (observedXamlRoot is { } root)
            root.Changed += OnXamlRootChanged;
        if (!capabilitiesStarted)
        {
            capabilitiesStarted = true;
            _ = RefreshRecentDocumentsAsync();
            _ = LoadTitleBarLogoAsync();
            _ = worker.LoadStartupCapabilitiesAsync(LoadFormattingCapabilitiesAsync, LoadDocumentExportCapabilitiesAsync,
                LoadInsertCapabilitiesAsync, LoadTableToolbarAsync, LoadPageSetupCapabilityAsync, LoadPageAreaEditCapabilitiesAsync,
                LoadStoryCapabilitiesAsync, LoadTypingFeaturesAsync, LoadReferenceFeaturesAsync, LoadEditingToolsAsync);
        }
        ResumeView(restoreFocus: true);
        QueueRender();
        viewLoaded.TrySetResult();
        owner?.UpdateTabDragAvailability();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        ResetPresentationMetrics();
        if (observedXamlRoot is { } root)
            root.Changed -= OnXamlRootChanged;
        observedXamlRoot = null;
        if (panelSlide.Animation is not null) FinishChromeSlide(panelSlide);
        if (toolbarSlide.Animation is not null) FinishChromeSlide(toolbarSlide);
        if (closing)
            ClearPage();
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => QueueRender();

    private void RefreshButtons()
    {
        owner?.UpdateTabDragAvailability();
        DirectInput.IsReadOnly = page is { PageCountComplete: false } || closing || picking || documentRequest is not null ||
            (editorBusy && !directQueueRunning);
        // Keep the command surface steady as a sequence of edits or preedits
        // moves through the worker. Event handlers still use the live guards.
        if (directQueueRunning || HasActiveComposition)
            return;

        bool available = DocumentActionsAvailable;
        NewButton.IsEnabled = ViewActionsAvailable;
        OpenButton.IsEnabled = ViewActionsAvailable;
        RecentDocumentsMenu.IsEnabled = ViewActionsAvailable && recentDocumentPaths.Length > 0;
        SaveButton.IsEnabled = available && SaveTarget is not null;
        DocumentHistoryMenu.IsEnabled = available && page is not null;
        SaveCopyButton.IsEnabled = SaveButton.IsEnabled;
        RefreshPdfActions(available);
        RefreshMarkupExportActions(available);
        FileExportMenu.IsEnabled = ExportPdfButton.IsEnabled || ExportDocumentPdfMenuItem.IsEnabled ||
            ExportDocxDocumentMenuItem.IsEnabled || ExportWordDocumentMenuItem.IsEnabled || ExportHtmlDocumentMenuItem.IsEnabled;
        RefreshPrintAction(available);
        CloseButton.IsEnabled = ViewActionsAvailable && fileName is not null;
        PreviousPageMenuItem.IsEnabled = ViewActionsAvailable && page is { Page: > 0 };
        NextPageMenuItem.IsEnabled = ViewActionsAvailable && page is PageInfo current && current.Page + 1 < current.PageCount;
        ViewPageNavigationMenu.IsEnabled = PreviousPageMenuItem.IsEnabled || NextPageMenuItem.IsEnabled;
        PagePositionButton.IsEnabled = DocumentSectionButton.IsEnabled = ViewAccess.CanJumpByNumber;
        ZoomValueButton.IsEnabled = ViewAccess.CanZoom;
        ZoomOutButton.IsEnabled = ViewAccess.CanZoom && ViewZoom > MinZoom;
        ZoomInButton.IsEnabled = ViewAccess.CanZoom && ViewZoom < MaxZoom;
        RefreshFitZoomActions(ViewAccess.CanZoom);
        UndoButton.IsEnabled = available && page is not null && editorInfo?.CanUndo == true;
        RedoButton.IsEnabled = available && page is not null && editorInfo?.CanRedo == true;
        RefreshDocumentStatusBar(page);
        RefreshSearchActions();
        RefreshClipboardActions(available);
        RefreshLocalAgentActions(available);
        RefreshFormattingActions();
        RefreshInsertActions();
        RefreshPageSetupAction();
        RefreshHeaderFooterActions();
        RefreshStoryActions();
        RefreshEditorViewMarks(available);
        RefreshEditorMenuActions(available);
    }

    private void RefreshDocumentStatusBar(PageInfo? shown)
    {
        if (shown is { } current)
            shown = continuousPages?.Measured(current, current.Page) ?? current;

        string pages = shown?.PageLabel ?? "";
        string section = shown is { Section: uint index, SectionCount: uint total }
            ? $"구역 {index + 1} / {total}" : "";
        string mode = shown is null ? "" :
            groupedObjects.Count > 0 ? "개체 여러 개 선택" :
            selectedPicture is not null ? "그림 선택" :
            selectedEquation is not null ? "수식 선택" :
            selectedShape is not null ? "도형 선택" :
            selectedTable is not null ? "표 선택" :
            selectedTableCells is not null || (directEditing && InTableCell(editorInfo?.Selection?.Focus)) ? "표 편집" :
            directEditing && activeStory is { } story ? story.Label + " 편집" :
            directEditing ? "편집" : "보기";
        if (directEditing && overwriteTyping && shown is not null)
            mode += " · 덮어쓰기";
        SetStatusNumber(PagePositionButton, pages);
        SetStatusNumber(DocumentSectionButton, section);
        SetStatusNumber(ZoomValueButton, shown is null ? "" : $"{(int)Math.Round(ViewZoom * 100)}%");
        SetStatusBarText(DocumentModeText, mode);
        DeleteObjectMenuItem.IsEnabled = DocumentActionsAvailable && SelectionAllowsObjectDeletion;
    }

    private static void SetStatusBarText(TextBlock control, string text)
    {
        if (control.Text != text)
            control.Text = text;
        Visibility visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (control.Visibility != visibility)
            control.Visibility = visibility;
    }

    internal bool NeedsVisibleClosePrompt => editorInfo?.IsDirty == true || PendingWorkspaceDirty;

    internal async Task<bool> CanCloseAsync(bool keepUnopenedWorkspace = false)
    {
        if (confirmingClose || closing || picking || documentRequest is not null)
            return false;
        if (printPreview is { } preview)
        {
            preview.Hide();
            return false;
        }
        if (localAgentDialog is { } agentDialog)
        {
            agentDialog.Hide();
            return false;
        }

        await RestorePendingWorkspaceAsync();
        discardedOnClose = false;
        confirmingClose = true;
        try
        {
            // Return the canceled native closing event before opening a modal
            // prompt or destroying the window in a new dispatcher turn.
            await Task.Yield();
            if (HasPendingWorkspace)
            {
                if (keepUnopenedWorkspace || !PendingWorkspaceDirty) return true;
                discardedOnClose = await ConfirmDiscardUnopenedWorkspaceAsync();
                return discardedOnClose;
            }
            UnsavedDecision decision = await ResolveUnsavedChangesAsync(closingWindow: true);
            if (decision == UnsavedDecision.Cancel)
                return false;
            discardedOnClose = decision == UnsavedDecision.Discard;
        }
        finally
        {
            confirmingClose = false;
        }

        return true;
    }

    internal async Task FinishCloseAsync()
    {
        updateRequest?.Cancel();
        ForgetDownloadedUpdate();
        closing = true;
        viewportLayoutRequest?.Cancel();
        if (backgroundAutoSave is { } saving) await saving.Task;
        await PersistAgentConversationAsync();
        ResetPresentationMetrics();
        FinishOpeningProgress();
        currentWork?.Dispose();
        try
        {
            Task agentCleanup = StopLocalAgentAsync();
            StopOriginalAutoSave();
            historyWindow?.Cancel();
            recoveryTimer.Stop();
            documentRequest?.Cancel();
            printCancellation?.Cancel();
            pdfCancellation?.Cancel();
            markupExport?.Operation.Cancel();
            renderRequest?.Cancel();
#if RHWP_D3D_TILES
            StopTileProducer(repaint: false);
            agentCleanup = Task.WhenAll(agentCleanup, tileShutdown, activePagePaint);
#endif
            automationRequest?.Cancel();
            renderTimer.Stop();

            // The worker owns its native handles. Give it time to close and
            // release them on its own thread while the remaining cleanup runs.
            await Task.WhenAll(worker.CloseAsync(), ClearRecoveryAsync(), agentCleanup)
                .WaitAsync(WindowCloseTimeout);
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
        }
    }
}
