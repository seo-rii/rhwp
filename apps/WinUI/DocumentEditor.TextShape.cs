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
        try
        {
            if (isBlock && editorInfo is not { Editing: true })
            {
                var focus = requested.Selection.Focus;
                editorInfo = await worker.BeginEditAsync(context.Target, new(focus, focus), token);
            }
            var (values, editable) = await worker.ReadTextShapeAsync(context.Target, requested.Selection, isBlock, token,
                ExplicitCells(requested.Block));
            var form = new TextShapeDialog(Root, values[key]!.AsObject(), paragraph, editable, languages,
                systemFontChooserAvailable ? () => worker.GetSystemFontFamiliesAsync(context.Target, token) : null);
            bool Current() => TextShapeTarget() is { } live && context.Matches(live.Page, live.Selection, live.Block);
            if (!Current()) return;
            await form.ShowAsync(() => QueuePropertyEditAsync(Current, async () =>
            {
                if (!editable || TextShapeTarget() is not { } active || form.TakeChanges() is not { Count: > 0 } patch) return;
                EditResult edit;
                try { edit = await worker.FormatTextShapeAsync(active.Page.Target, active.Selection, isBlock, paragraph, patch, token,
                    ExplicitCells(active.Block)); }
                catch { form.Close(); throw; }
                formattingRead?.Cancel();
                lastFormattingContext = null;
                if (edit.Outcome.DocumentChanged)
                {
                    await RefreshEditedPageAsync(active.Page, edit);
                    if (active.Block is { } selected)
                        await RestoreFormattedCellBlockAsync(selected, edit.Target);
                    else await UpdateDirectGeometryAsync(followCaret: false, focus: false);
                }
                if (TextShapeTarget() is { } updated && updated.Page.Target == edit.Target &&
                    SamePosition(updated.Selection.Anchor, active.Selection.Anchor) && SamePosition(updated.Selection.Focus, active.Selection.Focus))
                    context = new(updated.Page.Target, updated.Page.FontGeneration, updated.Selection, updated.Block);
                RefreshFormattingActions();
            }));
        }
        catch (Exception error) { if (!closing) StatusText.Text = "서식을 편집할 수 없습니다. " + error.Message; }
        finally { if (!closing) RefreshButtons(); }
    }
}
