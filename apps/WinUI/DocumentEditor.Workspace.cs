using System.Diagnostics;
using Microsoft.UI.Xaml;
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
        (pendingWorkspaceTab is not null || DocumentActionsAvailable) &&
        Environment.TickCount64 - lastWorkspaceInput > 1000;
    private long lastWorkspaceInput;

    internal bool HasPendingWorkspace => pendingWorkspaceTab is not null;
    internal bool PendingWorkspaceDirty => pendingWorkspaceTab?.Dirty == true;
    private bool discardedOnClose;

    internal void SetPendingWorkspace(WorkspaceTab tab)
    {
        WorkspaceId = tab.Id;
        pendingWorkspaceTab = lastWorkspaceTab = tab;
        UpdateTitle();
    }

    internal async Task<WorkspaceTab?> CaptureWorkspaceAsync(WorkspaceStore store, bool forClose)
    {
        if (pendingWorkspaceTab is { } pending) return pending;
        if (!HasDocument || page is not { } current) return null;
        if (!DocumentActionsAvailable || restoringWorkspaceTab) return lastWorkspaceTab;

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
        PagePlacement? placement = continuousPages?.AtOffset(top);
        uint index = placement?.Index ?? current.Page;
        var view = new WorkspaceView(ViewZoom, index, Math.Max(0, PageScroll.HorizontalOffset / ViewZoom),
            Math.Max(0, top - (placement?.Top ?? 0)), editorInfo?.Selection,
            openSidePanels.Select(panel => panel.ToString()).ToArray(), activeSidePanel?.ToString(),
            propertyPresentation?.Title, CaptureWorkspaceObject());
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

    internal Task RestorePendingWorkspaceAsync() => pendingWorkspaceTab is null
        ? workspaceRestore ?? Task.CompletedTask
        : workspaceRestore ??= RestoreWorkspaceTabAsync();

    private async Task RestoreWorkspaceTabAsync()
    {
        if (pendingWorkspaceTab is not { } tab || restoringWorkspaceTab || owner is null) return;
        restoringWorkspaceTab = true;
        pendingWorkspaceTab = null;
        try
        {
            await WaitForLoadedAsync();
            bool opened;
            if (tab.Snapshot is { } snapshot)
            {
                DocumentSnapshot bytes = await OwnerWindow.LoadWorkspaceSnapshotAsync(snapshot);
                opened = await OpenSnapshotInEditorAsync(bytes, tab.Title);
                if (opened) AdoptSaveLocation(page, tab.Location);
            }
            else if (tab.Location is { } file)
            {
                await OpenFileInEditorAsync(file.Path);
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
            await OpenNewDocumentAtStartupAsync();
            StatusText.Text = "작업공간의 문서를 복원할 수 없습니다. " + error.Message;
        }
        finally
        {
            restoringWorkspaceTab = false;
            UpdateTitle();
        }
    }

    private async Task RestoreWorkspaceViewAsync(WorkspaceView view)
    {
        if (page is not { } current) return;
        ResetDocumentZoom(Math.Clamp(view.Zoom, MinZoom, MaxZoom));
        if (continuousPages is { } layout) UpdatePageExtent(layout);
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
        if (placement is { } target)
        {
            double top = (target.Top + Math.Min(view.Top, target.Height)) * ViewZoom;
            double left = Math.Min(view.Left * ViewZoom, PageScroll.ScrollableWidth);
            PageScroll.ChangeView(left, Math.Min(top, PageScroll.ScrollableHeight), null, disableAnimation: true);
        }
        if (view.Object is { } selectedObject)
            await RestoreWorkspaceObjectAsync(current, selectedObject);
        foreach (string panel in view.Panels)
            if (panel == nameof(EditorSidePanel.Chat)) ShowEditorSidePanel(EditorSidePanel.Chat);
        if (view.PropertyTitle is { } title && view.Panels.Contains(nameof(EditorSidePanel.Properties)))
            _ = RestoreWorkspacePropertiesAsync(title, view.ActivePanel);
        if (view.ActivePanel == nameof(EditorSidePanel.Chat)) SelectEditorSidePanel(EditorSidePanel.Chat);
        QueueRender(priorityPage: index);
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

    private async Task RestoreWorkspacePropertiesAsync(string title, string? activePanel)
    {
        try
        {
            Task? form = null;
            if ((title is "표 속성" or "표 크기") && selectedTable is { Context: var table })
                form = ShowTableObjectDialogAsync(table, title == "표 크기");
            else if (title == "그림 속성" && selectedPicture is { } image)
                form = ShowPicturePropertiesAsync(image);
            else if (title == "도형 속성" && selectedShape is { } shape)
                form = ShowShapePropertiesAsync(shape);
            if (form is null) return;
            if (activePanel == nameof(EditorSidePanel.Chat))
            {
                for (int attempt = 0; propertyPresentation is null && !form.IsCompleted && attempt < 100; attempt++)
                    await Task.Delay(10);
                if (propertyPresentation is not null && openSidePanels.Contains(EditorSidePanel.Chat))
                    SelectEditorSidePanel(EditorSidePanel.Chat);
            }
            await form;
        }
        catch (Exception error) { Debug.WriteLine(error); }
    }
}
