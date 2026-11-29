using Microsoft.UI.Xaml;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private const string UntitledDocumentName = "새 문서";

    internal async Task OpenNewDocumentAtStartupAsync()
    {
        if (page is not null)
            return;

        string? openError = documentError;
        await CreateNewDocumentAsync(discardChanges: false);
        if (openError is not null && page is not null)
        {
            documentError = openError;
            StatusText.Text = openError;
        }
    }

    private async void OnNewDocumentClicked(object sender, RoutedEventArgs args) =>
        await OwnerWindow.OpenDocumentAsync(path: null);

    internal async Task ReplaceWithNewDocumentAsync()
    {
        UnsavedDecision decision = await ResolveUnsavedChangesAsync();
        if (decision != UnsavedDecision.Cancel)
            await CreateNewDocumentAsync(discardChanges: decision == UnsavedDecision.Discard);
    }

    private async Task CreateNewDocumentAsync(bool discardChanges)
    {
        bool opened = await ChangeDocumentAsync(
            async (token, _) => await worker.NewAsync(token, discardChanges),
            UntitledDocumentName,
            resetZoom: true,
            onCommitted: async result =>
            {
                AdoptSaveLocation(result, null);
                await ClearRecoveryAsync();
            });
        if (!opened || page is not PageInfo current)
            return;

        await EnqueueDirectEdit(async () =>
        {
            var caret = new TextPosition(0, 0, 0, []);
            editorInfo = await worker.BeginEditAsync(current.Target, new TextSelection(caret, caret),
                CancellationToken.None);
            directEditing = true;
            await UpdateDirectGeometryAsync(followCaret: false, focus: true);
        });
    }
}
