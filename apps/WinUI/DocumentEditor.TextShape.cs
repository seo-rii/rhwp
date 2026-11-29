using Microsoft.UI.Xaml;
using System.Text.Json.Nodes;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private bool textShapeAvailable;

    private (PageInfo Page, TextSelection Selection, TableCellBlock? Block)? TextShapeTarget()
    {
        if (!textShapeAvailable || closing || HasActiveComposition || selectedTable is not null ||
            page is not { } current || dragPointer is not null)
            return null;
        if (selectedTableCells is { } block && IsCurrentTablePage(block.Sheet))
            return (block.Sheet, new(block.Selection.Anchor, block.Selection.Focus), block);
        if (directEditing && editorInfo is { Editing: true, Selection: { } selected } info &&
            info.Target == current.Target && info.FontGeneration == current.FontGeneration)
            return (current, selected, null);
        return null;
    }

    private void RefreshTextShapeActions()
    {
        if (TextCharacterShapeMenu is not null && TextParagraphShapeMenu is not null)
            TextCharacterShapeMenu.IsEnabled = TextParagraphShapeMenu.IsEnabled =
                DocumentActionsAvailable && TextShapeTarget() is not null;
    }

    private async void OnTextCharacterShape(object sender, RoutedEventArgs args) => await ShowTextShapeAsync(false);
    private async void OnTextParagraphShape(object sender, RoutedEventArgs args) => await ShowTextShapeAsync(true);

    private async Task ShowTextShapeAsync(bool paragraph, bool languages = false)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || TextShapeTarget() is not { } requested)
            return;
        var context = new FormattingContext(requested.Page.Target, requested.Page.FontGeneration, requested.Selection, requested.Block);
        bool isBlock = requested.Block is not null;
        string key = paragraph ? "paragraph" : "character";
        var token = CancellationToken.None;
        editorBusy = true;
        RefreshButtons();
        JsonObject? patch;
        try
        {
            if (isBlock && editorInfo is not { Editing: true })
            {
                var focus = requested.Selection.Focus;
                editorInfo = await worker.BeginEditAsync(context.Target, new(focus, focus), token);
            }
            var (values, editable) = await worker.ReadTextShapeAsync(context.Target, requested.Selection, isBlock, token);
            patch = await new TextShapeDialog(Root, values[key]!.AsObject(), paragraph, editable, languages,
                systemFontChooserAvailable ? () => worker.GetSystemFontFamiliesAsync(context.Target, token) : null).ShowAsync();
        }
        catch (Exception error)
        {
            StatusText.Text = "서식을 열 수 없습니다. " + error.Message;
            return;
        }
        finally
        {
            editorBusy = false;
            RefreshButtons();
        }
        if (patch is not { Count: > 0 })
            return;

        await EnqueueDirectEdit(async () =>
        {
            if (TextShapeTarget() is not { } active || !ReferenceEquals(active.Block, requested.Block) ||
                !context.Matches(active.Page, active.Selection, active.Block))
                return;
            EditResult edit = await worker.FormatTextShapeAsync(active.Page.Target, active.Selection, isBlock, paragraph, patch, token);
            formattingRead?.Cancel();
            lastFormattingContext = null;
            if (edit.Outcome.DocumentChanged)
            {
                await RefreshEditedPageAsync(active.Page, edit);
                if (active.Block is { } selected && page is { } updated)
                {
                    updated = updated with { Page = Math.Min(active.Page.Page, updated.PageCount - 1) };
                    if (await worker.SelectTableCellsAsync(updated, token, anchor: active.Selection.Anchor,
                        focus: active.Selection.Focus, all: selected.Phase == CellSelectionPhase.WholeTable) is { } cells)
                        SetTableCellBlock(updated, cells, selected.Phase);
                }
                else
                {
                    await UpdateDirectGeometryAsync(followCaret: false, focus: true);
                }
            }
            else if (!isBlock)
                RestorePageEditFocus();
            RefreshFormattingActions();
        });
    }
}
