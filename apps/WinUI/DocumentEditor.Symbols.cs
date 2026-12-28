using Microsoft.UI.Xaml;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private async void OnInsertSymbolClicked(object sender, RoutedEventArgs args)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || !directEditing || dragPointer is not null || Root.XamlRoot is not { } root ||
            page is not { } requested || editorInfo is not { Editing: true, Selection: { } original } editor ||
            editor.Target != requested.Target)
            return;

        string? symbol;
        editorBusy = true;
        RefreshButtons();
        try
        {
            symbol = await new SymbolPicker(root).ShowAsync();
        }
        catch (Exception error)
        {
            if (!closing)
                StatusText.Text = "문자표를 열 수 없습니다. " + error.Message;
            return;
        }
        finally
        {
            editorBusy = false;
            if (!closing)
            {
                RefreshButtons();
                RestorePageEditFocus();
            }
        }

        if (symbol is null || !DocumentActionsAvailable)
            return;

        ulong? caretViewport = CaptureCaretViewport();
        await EnqueueDirectEdit(async () =>
        {
            if (!directEditing || HasActiveComposition || page is not { } current ||
                current.Target != requested.Target || current.FontGeneration != requested.FontGeneration ||
                editorInfo is not { Editing: true, Selection: { } active } info || info.Target != current.Target ||
                !SamePosition(active.Anchor, original.Anchor) || !SamePosition(active.Focus, original.Focus))
                return;

            EmptyInputControl();
            await InsertDirectTextAsync(symbol, caretViewport);
        });
    }
}
