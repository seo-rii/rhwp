using System.Globalization;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private void RefreshEditorMenuActions(bool available)
    {
        bool objectSelected = selectedPicture is { } picture && IsCurrentPicture(picture) ||
            selectedTable is { } table && IsSelectedTable(table.Context) && IsCurrentTablePage(table.Context.Page);
        FormatObjectPropertiesMenuItem.IsEnabled = InsertObjectPropertiesMenuItem.IsEnabled = available && (objectSelected ||
            selectedEquation is { } eq && CanEditEquation(eq) ||
            (worker.ShapePropertiesAvailable && selectedShape is { } shape && IsCurrentShape(shape)));
        DeleteObjectMenuItem.IsEnabled = available && (objectSelected ||
            selectedTableCells is { Phase: CellSelectionPhase.WholeTable } cells && IsCurrentTablePage(cells.Sheet));
        SymbolMenuItem.IsEnabled = available && directEditing && editorInfo?.Selection is not null;

        bool canChangeSize = available && formattingInspectionAvailable && ApplyBoldButton.IsEnabled;
        IncreaseFontSizeMenuItem.IsEnabled = DecreaseFontSizeMenuItem.IsEnabled = canChangeSize;
        FullScreenMenuItem.IsChecked = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
    }

    private async void OnMenuToggleBoldClicked(object sender, RoutedEventArgs args) => await ToggleBoldAsync();

    private async void OnRelativeFontSizeClicked(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuFlyoutItem { Tag: "Increase" or "Decrease" } item)
            return;

        int step = Equals(item.Tag, "Increase") ? 100 : -100;
        await QueueFormattingAsync(requireSelectedText: !typingFormattingAvailable, async (current, selection, cells) =>
        {
            NativeSelectionFormatting? currentFormatting = await worker.GetSelectionFormattingAsync(current.Target,
                current.FontGeneration, selection, CancellationToken.None, cells);
            if (currentFormatting?.FontSize is not { Kind: "uniform", Value: int units })
                throw new InvalidOperationException("글자 크기가 혼합되어 있습니다. 크기 입력란에서 새 크기를 지정하세요.");
            return await worker.FormatCharactersAsync(current.Target, bold: null,
                fontSize: Math.Clamp(units + step, 1, 409600), CancellationToken.None, cells);
        }, allowCharacterRange: true);
    }

    private async void OnSelectedObjectPropertiesClicked(object sender, RoutedEventArgs args)
    {
        if (!DocumentActionsAvailable)
            return;

        if (selectedEquation is { } equation)
            await EditSelectedEquationAsync(equation);
        else if (selectedShape is { } shape)
            await ShowShapePropertiesAsync(shape);
        else if (selectedPicture is { } picture)
            await ShowPicturePropertiesAsync(picture);
        else if (selectedTable is { } table)
            await ShowTableObjectDialogAsync(table.Context, resize: false);
    }

    private void OnDeleteSelectedObjectClicked(object sender, RoutedEventArgs args)
    {
        if (DocumentActionsAvailable)
            QueueSelectedObjectDeletion();
    }

    private void OnZoomPresetClicked(object sender, RoutedEventArgs args)
    {
        if (sender is MenuFlyoutItem { Tag: string label } &&
            int.TryParse(label, NumberStyles.None, CultureInfo.InvariantCulture, out int percent))
            ZoomTo(percent / 100.0);
    }

    private async void OnCustomZoomClicked(object sender, RoutedEventArgs args)
    {
        if (!DocumentActionsAvailable || page is not { } current)
            return;

        double min = MinZoom * 100;
        double max = MaxZoom * 100;
        var input = new TextBox
        {
            Header = $"확대 비율 (%) · {min:0}–{max:0}",
            Text = (ViewZoom * 100).ToString("0.##", CultureInfo.CurrentCulture),
            InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Number) } },
        };
        AutomationProperties.SetAutomationId(input, "CustomZoomValue");

        double requested = ViewZoom;
        bool apply = false;
        editorBusy = true;
        RefreshButtons();
        try
        {
            apply = await PropertyWindow.ShowAsync(OwnerWindow, "화면 확대/축소", input, () =>
            {
                if (!double.TryParse(input.Text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite |
                    NumberStyles.AllowTrailingWhite, CultureInfo.CurrentCulture, out double percent) ||
                    !double.IsFinite(percent) || percent < min || percent > max)
                    return false;

                requested = percent / 100;
                return true;
            }, height: 148);
        }
        catch (Exception error)
        {
            if (!closing)
                StatusText.Text = "확대 비율을 변경할 수 없습니다. " + error.Message;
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

        if (apply && page?.Target == current.Target)
            ZoomTo(requested);
    }

    private void OnFullScreenClicked(object sender, RoutedEventArgs args) => ToggleFullScreen();

    private void OnFullScreenAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!DocumentActionsAvailable)
            return;
        args.Handled = true;
        ToggleFullScreen();
    }

    private void ToggleFullScreen()
    {
        try
        {
            if (DocumentActionsAvailable)
            {
                AppWindowPresenterKind target = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen
                    ? AppWindowPresenterKind.Default : AppWindowPresenterKind.FullScreen;
                AppWindow.SetPresenter(target);
            }
        }
        catch (Exception error)
        {
            StatusText.Text = "전체 화면을 전환할 수 없습니다. " + error.Message;
        }
        FullScreenMenuItem.IsChecked = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
    }
}
