using Microsoft.UI.Xaml;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private NativeEquationLimits? equationLimits;
    private sealed record EquationContext(PageInfo Page, NativeEquationObject Equation);
    private EquationContext? selectedEquation;

    private bool IsCurrentEquation(EquationContext context) => !closing && page is { } current &&
        current.Target == context.Page.Target && current.FontGeneration == context.Page.FontGeneration;

    private bool CanEditEquation(EquationContext context) => IsCurrentEquation(context) &&
        context.Equation is { Editable: true, Properties.Script: not null } &&
        equationLimits is { } limits && context.Equation.Properties.FontSize >= limits.MinimumSize &&
        context.Equation.Properties.FontSize <= limits.MaximumSize;

    private void SelectEquation(EquationContext context, bool preservePointer)
    {
        if (!IsCurrentEquation(context) || HasActiveComposition)
            return;
        ClearPictureObjectSelection();
        DismissDirectEditor(preservePointer);
        selectedEquation = context;
        DrawShapeObjectSelection();
        StatusText.Text = "수식 선택됨";
        RefreshDocumentStatusBar(page);
        RestorePageEditFocus();
    }

    private async Task EditSelectedEquationAsync(EquationContext context)
    {
        await SettleDirectInputAsync();
        if (!ReferenceEquals(context, selectedEquation) || !CanEditEquation(context) ||
            !DocumentActionsAvailable || equationLimits is not { } limits)
            return;

        var properties = context.Equation.Properties;
        var existing = new EquationInput(properties.Script!, (int)properties.FontSize, null);
        var input = await ShowEquationDialogAsync(limits, existing);
        if (input is null || input == existing)
        {
            RestorePageEditFocus();
            return;
        }

        await EnqueueDirectEdit(async () =>
        {
            if (!ReferenceEquals(context, selectedEquation) || !CanEditEquation(context))
                return;
            var token = CancellationToken.None;
            if (editorInfo is not { Editing: true } active || active.Target != context.Page.Target)
            {
                var start = (await worker.GetPageSetupAsync(context.Page, token)).StartPosition
                    ?? throw new InvalidOperationException("수식 편집을 시작할 수 있는 문서 위치가 없습니다.");
                editorInfo = await worker.BeginEditAsync(context.Page.Target, new TextSelection(start, start), token);
            }
            var edit = await worker.UpdateEquationAsync(context.Page.Target, context.Equation.Address,
                input.Script, input.FontSize, token);
            await RefreshEditedPageAsync(context.Page, edit);
            RestorePageEditFocus();
        });
    }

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
                equation.Color, CancellationToken.None, inline: limits.SupportsInline);
            await RefreshEditedPageAsync(current, edit);
            await UpdateDirectGeometryAsync(followCaret: true, focus: true);
        });
    }

    private async Task<EquationInput?> ShowEquationDialogAsync(NativeEquationLimits limits, EquationInput? existing = null)
    {
        editorBusy = true;
        RefreshButtons();
        try
        {
            return await new EquationDialog(Root.XamlRoot, DispatcherQueue, worker, limits, existing).ShowAsync();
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
