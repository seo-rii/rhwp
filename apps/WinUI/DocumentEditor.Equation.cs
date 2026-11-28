using Microsoft.UI.Xaml;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private NativeEquationLimits? equationLimits;

    private async void OnInsertEquationClicked(object sender, RoutedEventArgs args)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || equationLimits is not { } limits ||
            !TryGetBodyInsertionCaret(out PageInfo? requestedPage, out TextPosition? requestedCaret))
            return;

        if (await ShowEquationDialogAsync(limits) is not { } equation)
        {
            RestorePageEditFocus();
            return;
        }
        if (!DocumentActionsAvailable)
            return;

        await EnqueueDirectEdit(async () =>
        {
            if (!TryGetBodyInsertionCaret(out PageInfo? current, out TextPosition? caret) ||
                current.Target != requestedPage.Target || current.FontGeneration != requestedPage.FontGeneration ||
                !SamePosition(requestedCaret, caret))
                return;

            EditResult edit = await worker.InsertEquationAsync(current.Target, equation.Script, equation.FontSize,
                equation.Color, CancellationToken.None);
            await RefreshEditedPageAsync(current, edit);
            await UpdateDirectGeometryAsync(followCaret: true, focus: true);
        });
    }

    private async Task<EquationInput?> ShowEquationDialogAsync(NativeEquationLimits limits)
    {
        editorBusy = true;
        RefreshButtons();
        try
        {
            return await new EquationDialog(Root.XamlRoot, DispatcherQueue, worker, limits).ShowAsync();
        }
        catch (Exception error)
        {
            StatusText.Text = "수식 입력 창을 열 수 없습니다. " + error.Message;
            return null;
        }
        finally
        {
            editorBusy = false;
            RefreshButtons();
        }
    }
}
