using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    internal Guid WorkspaceId { get; private set; } = Guid.NewGuid();
    private WorkspaceTab? pendingWorkspaceTab;
    private WorkspaceTab? lastWorkspaceTab;
    private DocumentTarget? workspaceSnapshotTarget;
    private bool restoringWorkspaceTab;
    private Task? workspaceRestore;
    internal bool CanCheckpointWorkspace => !restoringWorkspaceTab && !confirmingClose &&
        (pendingWorkspaceTab is not null || DocumentActionsAvailable || CanUsePartialFile) &&
        Environment.TickCount64 - lastWorkspaceInput > 1000;
    private long lastWorkspaceInput;

    internal bool HasPendingWorkspace => pendingWorkspaceTab is not null;
    internal bool PendingWorkspaceDirty => pendingWorkspaceTab?.Dirty == true;
    internal bool KeepsUnopenedSnapshotOnClose => PendingWorkspaceDirty && !discardedOnClose;
    private bool discardedOnClose;

    internal void SetPendingWorkspace(WorkspaceTab tab)
    {
        WorkspaceId = tab.Id;
        pendingWorkspaceTab = lastWorkspaceTab = tab;
        UpdateTitle();
    }

    internal async Task<WorkspaceTab?> CaptureWorkspaceAsync(WorkspaceStore store, bool forClose)
    {
        if (pendingWorkspaceTab is { } pending) return forClose && discardedOnClose ? null : pending;
        if (!HasDocument || page is not { } current) return null;
        if (restoringWorkspaceTab || (!DocumentActionsAvailable && !CanUsePartialFile)) return lastWorkspaceTab;

        bool discard = forClose && discardedOnClose;
        DocumentFileLocation? location = saveLocation?.Location;
        if (discard && location is null) return null;
        bool dirty = !discard && editorInfo?.IsDirty == true;
        WorkspaceSnapshot? snapshot = dirty ? lastWorkspaceTab?.Snapshot : null;
        if (dirty && (workspaceSnapshotTarget != current.Target || snapshot is null))
        {
            DocumentSnapshot document = await worker.CaptureSnapshotAsync(current.Target, CancellationToken.None);
            if (page?.Target != current.Target || HasActiveComposition) return lastWorkspaceTab;
            snapshot = await store.SaveSnapshotAsync(document);
            workspaceSnapshotTarget = current.Target;
        }

        double top = PageScroll.VerticalOffset / ViewZoom;
        PagePlacement? placement = current.PageCount > 0 ? continuousPages?.AtOffset(top, current.Page) : null;
        uint index = placement?.Index ?? current.Page;
        WorkspaceCells? cells = selectedTableCells is { } block && IsCurrentTablePage(block.Sheet)
            ? new(block.Sheet.Page, block.Phase.ToString(), new(block.Selection.Anchor, block.Selection.Focus), ExplicitCells(block))
            : null;
        var view = new WorkspaceView(ViewZoom, index, Math.Max(0, PageScroll.HorizontalOffset / ViewZoom),
            Math.Max(0, top - (placement?.Top ?? 0)), editorInfo?.Selection,
            openSidePanels.Select(panel => panel.ToString()).ToArray(), activeSidePanel?.ToString(),
            propertyPresentation?.Title, cells is null ? CaptureWorkspaceObject() : null, cells);
        return lastWorkspaceTab = new(WorkspaceId, fileName ?? UntitledDocumentName, location, snapshot, dirty, view);
    }

    private WorkspaceObject? CaptureWorkspaceObject()
    {
        if (selectedTable is { Context: var table })
            return new("table", table.Page.Page, table.Position, null, 0, 0);
        if (selectedPicture is { } image)
        {
            var box = image.Picture.Bounds;
            return new("image", image.Page.Page, null, image.Picture.Address, box.X + box.Width / 2, box.Y + box.Height / 2);
        }
        if (selectedShape is { } shape)
        {
            var box = shape.Shape.Bounds;
            var address = shape.Shape.Address;
            return new("shape", shape.Page.Page, null,
                new(address.Section, address.Paragraph, address.Control, address.CellPath), box.X + box.Width / 2, box.Y + box.Height / 2);
        }
        return null;
    }

    internal Task RestorePendingWorkspaceAsync()
    {
        if (workspaceRestore is { IsCompleted: false } current) return current;
        return pendingWorkspaceTab is null ? Task.CompletedTask : workspaceRestore = RestoreWorkspaceTabAsync();
    }

    private async void OnRetryWorkspaceRestoreClicked(object sender, RoutedEventArgs args) =>
        await RestorePendingWorkspaceAsync();

    private async Task<bool> ConfirmDiscardUnopenedWorkspaceAsync()
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "복원하지 못한 문서를 닫을까요?",
            Content = "저장 안함을 선택하면 작업공간에 보관한 미저장 사본이 삭제됩니다.",
            SecondaryButtonText = "저장 안함",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Secondary;
    }

    private async Task RestoreWorkspaceTabAsync()
    {
        if (pendingWorkspaceTab is not { } tab || restoringWorkspaceTab || owner is null) return;
        // Closing a sibling tab can save the workspace while this document is still opening.
        // Keep its saved record (and therefore its snapshot file) until the handoff finishes.
        restoringWorkspaceTab = true;
        WorkspaceRestoreNotice.IsOpen = false;
        bool opened = false;
        try
        {
            await WaitForLoadedAsync();
            if (tab.Snapshot is { } snapshot)
            {
                DocumentSnapshot bytes = await OwnerWindow.LoadWorkspaceSnapshotAsync(snapshot);
                opened = await OpenSnapshotInEditorAsync(bytes, tab.Title, tab.Location);
            }
            else if (tab.Location is { } file)
            {
                await OpenFileInEditorAsync(file.Path, pdfEditable: file.PdfLayout == PdfOpenLayout.Editable);
                opened = page is not null;
            }
            else
            {
                await OpenNewDocumentAtStartupAsync();
                opened = page is not null;
            }
            if (!opened) throw new IOException("이전 문서를 열 수 없습니다. " + tab.Title);
            workspaceSnapshotTarget = page!.Target;
            lastWorkspaceTab = tab;
            await RestoreWorkspaceViewAsync(tab.View);
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            if (opened)
                StatusText.Text = "문서는 열었지만 이전 보기 설정을 복원하지 못했습니다. " + error.Message;
            else
            {
                WorkspaceRestoreNotice.Message = error.Message;
                WorkspaceRestoreNotice.IsOpen = true;
                StatusText.Text = "작업공간에 문서의 복원 기록을 보관했습니다.";
            }
        }
        finally
        {
            if (opened) pendingWorkspaceTab = null;
            restoringWorkspaceTab = false;
            UpdateTitle();
        }
    }

    private async Task RestoreWorkspaceViewAsync(WorkspaceView view)
    {
        if (page is not { } current) return;
        ResetDocumentZoom(Math.Clamp(view.Zoom, MinZoom, MaxZoom));
        if (continuousPages is { } layout)
        {
            layout.SetAvailableWidth(PageScroll.ViewportWidth / ViewZoom);
            UpdatePageExtent(layout);
        }
        PageScroll.UpdateLayout();
        uint index = Math.Min(view.Page, current.PageCount - 1);
        PagePlacement? placement = await EnsurePagePlacementAsync(current, index, CancellationToken.None);
        if (view.Selection is { } selected)
        {
            try
            {
                editorInfo = await worker.BeginEditAsync(current.Target, selected, CancellationToken.None);
                directEditing = true;
                await UpdateDirectGeometryAsync(followCaret: false);
            }
            catch (NativeRequestException error) { Debug.WriteLine(error); }
        }
        if (view.Cells is { } cells) await RestoreWorkspaceCellsAsync(current, cells);
        else if (view.Object is { } selectedObject) await RestoreWorkspaceObjectAsync(current, selectedObject);
        if (placement is { } target)
        {
            PreferViewportPage(current, target);
            double top = (target.Top + Math.Min(view.Top, target.Height)) * ViewZoom;
            double left = Math.Min(target.ScrollLeft(view.Left * ViewZoom, PageScroll.ViewportWidth, ViewZoom),
                PageScroll.ScrollableWidth);
            PageScroll.ChangeView(left, Math.Min(top, PageScroll.ScrollableHeight), null, disableAnimation: true);
        }
        if (view.Panels.Contains(nameof(EditorSidePanel.Chat))) ShowLocalAgentChat(focusInstruction: false);
        if (view.PropertyTitle is { } title && view.Panels.Contains(nameof(EditorSidePanel.Properties)))
            _ = RestoreWorkspacePropertiesAsync(title, view.ActivePanel, current with { Page = index });
        if (view.ActivePanel == nameof(EditorSidePanel.Chat)) SelectEditorSidePanel(EditorSidePanel.Chat);
        RefreshDocumentStatusBar(page);
        QueueRender(priorityPage: index);
    }

    private async Task RestoreWorkspaceCellsAsync(PageInfo current, WorkspaceCells saved)
    {
        if (!Enum.TryParse<CellSelectionPhase>(saved.Phase, out var phase)) return;
        try
        {
            var sheet = current with { Page = Math.Min(saved.Page, current.PageCount - 1) };
            var cells = await worker.SelectTableCellsAsync(sheet, CancellationToken.None, anchor: saved.Selection.Anchor,
                focus: saved.Selection.Focus, all: phase == CellSelectionPhase.WholeTable, cells: saved.Indices);
            if (cells is not null) SetTableCellBlock(sheet, cells, phase);
        }
        catch (NativeRequestException error) { Debug.WriteLine(error); }
    }

    private async Task RestoreWorkspaceObjectAsync(PageInfo current, WorkspaceObject value)
    {
        try
        {
            var sheet = current with { Page = Math.Min(value.Page, current.PageCount - 1) };
            if (value.Kind == "table" && value.Table is { } position)
            {
                var table = await worker.GetTableObjectAsync(sheet, position, CancellationToken.None);
                await SelectTableObjectAsync(new(sheet, position, table));
            }
            else if (value.Drawing is { } expected)
            {
                var hit = await worker.GetDrawingObjectAtAsync(sheet, value.X, value.Y, true, CancellationToken.None);
                if (value.Kind == "image" && hit?.Picture is { } picture && picture.Address.Matches(expected))
                    SelectPictureObject(new(sheet, picture));
                else if (value.Kind == "shape" && hit?.Shape is { } shape &&
                    shape.Address.Section == expected.Section && shape.Address.Paragraph == expected.Paragraph &&
                    shape.Address.Control == expected.Control && (shape.Address.CellPath ?? []).SequenceEqual(expected.CellPath ?? []))
                    SelectShapeObject(new(sheet, shape), preservePointer: false);
            }
        }
        catch (NativeRequestException error) { Debug.WriteLine(error); }
    }

    private string? workspaceBackgroundProperty;

    private async Task RestoreWorkspacePropertiesAsync(string title, string? activePanel, PageInfo sheet)
    {
        workspaceBackgroundProperty = activePanel == nameof(EditorSidePanel.Chat) ? title : null;
        try
        {
            await (title switch
            {
                "표 속성" or "표 크기" when selectedTable is { Context: var table } => ShowTableObjectDialogAsync(table, title == "표 크기"),
                "그림 속성" when selectedPicture is { } image => ShowPicturePropertiesAsync(image),
                PictureTransformTitle when selectedPicture is { } image => ShowPictureTransformsAsync(image),
                "도형 속성" when selectedShape is { } shape => ShowShapePropertiesAsync(shape),
                "셀 속성" or "표 전체 속성" => ShowCellAppearanceAsync("cell", title.StartsWith("표 전체", StringComparison.Ordinal)),
                "셀 테두리" or "표 전체 테두리" => ShowCellAppearanceAsync("borders", title.StartsWith("표 전체", StringComparison.Ordinal)),
                "셀 배경" or "표 전체 배경" => ShowCellAppearanceAsync("fill", title.StartsWith("표 전체", StringComparison.Ordinal)),
                "쪽 설정" => ShowPageSetupAsync(sheet),
                "쪽 테두리/배경" => ShowPageBorderFillAsync(sheet),
                "다단 설정" => ShowPageColumnsAsync(null, sheet),
                "언어별 장평·자간" => ShowCharacterMetricsAsync(),
                _ => Task.CompletedTask,
            });
        }
        catch (Exception error) { Debug.WriteLine(error); }
        finally { if (workspaceBackgroundProperty == title) workspaceBackgroundProperty = null; }
    }
}
