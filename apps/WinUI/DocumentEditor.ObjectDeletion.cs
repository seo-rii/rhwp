using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private bool TryHandleObjectDelete(KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.Back or VirtualKey.Delete) ||
            HasActiveComposition || IsKeyPressed(VirtualKey.Control) || IsKeyPressed(VirtualKey.Menu) || !CanQueueDirectEdit)
            return false;

        return QueueSelectedObjectDeletion();
    }

    private bool SelectionAllowsObjectDeletion
    {
        get
        {
            if (SelectedDrawing is { } drawing)
                return arrangeChoice?.Same(drawing) == true && arrangeState is { CanDelete: true };
            if (!worker.ObjectDeletionAvailable) return false;
            if (selectedPicture is { } picture) return IsCurrentPicture(picture) && picture.Picture.DeletionAllowed;
            if (selectedTable is { } table) return IsCurrentTablePage(table.Context.Page) && table.CanDelete;
            return selectedTableCells is { Phase: CellSelectionPhase.WholeTable, Selection.CanDeleteTable: true } block &&
                IsCurrentTablePage(block.Sheet);
        }
    }

    /// <summary>고른 도형·차트나 수식. 그림과 표는 제 명령으로 지운다.</summary>
    private ObjectChoice? SelectedDrawing => editingTools.Objects && ChosenObject() is
        { Source: ShapeContext or EquationContext } choice ? choice : null;

    private bool QueueSelectedObjectDeletion()
    {
        if (SelectedDrawing is { } drawing)
        {
            _ = EnqueueDirectEdit(() => ChosenObject()?.Same(drawing) == true
                ? ArrangeObjectNowAsync(drawing, new { kind = "delete", @object = drawing.Address }, ObjectResult.Removed)
                : Task.CompletedTask);
            return true;
        }
        if (!SelectionAllowsObjectDeletion)
        {
            // Consume the key over a selected object so it cannot delete the previous text selection.
            return selectedPicture is not null || selectedTable is not null ||
                selectedTableCells is { Phase: CellSelectionPhase.WholeTable };
        }
        if (selectedPicture is { } picture)
        {
            EnqueueDirectEdit(() => ReferenceEquals(selectedPicture, picture)
                ? DeleteSelectedObjectAsync(picture.Page, picture: picture.Picture.Address)
                : Task.CompletedTask);
            return true;
        }

        if (selectedTable is { } table)
        {
            EnqueueDirectEdit(() => ReferenceEquals(selectedTable, table)
                ? DeleteSelectedObjectAsync(table.Context.Page, table: table.Context.Position)
                : Task.CompletedTask);
            return true;
        }

        if (selectedTableCells is { Phase: CellSelectionPhase.WholeTable } block)
        {
            EnqueueDirectEdit(() => ReferenceEquals(selectedTableCells, block)
                ? DeleteSelectedObjectAsync(block.Sheet, table: block.Selection.Anchor)
                : Task.CompletedTask);
            return true;
        }

        return false;
    }

    private async Task DeleteSelectedObjectAsync(PageInfo requested, TextPosition? table = null,
        NativePictureAddress? picture = null)
    {
        if (!IsCurrentTablePage(requested) || page is not PageInfo current)
            return;

        var token = CancellationToken.None;
        if (!await worker.SupportsObjectDeletionAsync(token))
        {
            StatusText.Text = "이 Native 라이브러리는 표와 그림 삭제를 지원하지 않습니다.";
            return;
        }

        if (editorInfo is not { Editing: true } info || info.Target != current.Target)
        {
            TextPosition? start = table ?? (await worker.GetPageSetupAsync(requested, token)).StartPosition;
            if (start is null)
            {
                StatusText.Text = "그림을 삭제할 수 있는 편집 위치를 찾지 못했습니다.";
                return;
            }

            editorInfo = await worker.BeginEditAsync(current.Target, new TextSelection(start, start), token);
        }

        EditResult edit = picture is { } address
            ? await worker.DeletePictureObjectAsync(current.Target, address, token)
            : await worker.DeleteTableObjectAsync(current.Target, table!, token);
        await RefreshEditedPageAsync(current, edit);
        if (!edit.Outcome.DocumentChanged)
            return;

        ClearPictureObjectSelection();
        preferredX = null;
        directEditing = true;
        await UpdateDirectGeometryAsync(followCaret: false, focus: true);
        RestorePageEditFocus();
        StatusText.Text = picture is null ? "표를 삭제했습니다." : "그림을 삭제했습니다.";
    }
}
