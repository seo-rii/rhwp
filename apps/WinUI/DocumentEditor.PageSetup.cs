using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private bool pageSetupAvailable;
    private bool pageLayoutCommandsAvailable;
    private bool pageBorderFillAvailable;

    private async Task LoadPageSetupCapabilityAsync()
    {
        try
        {
            pageSetupAvailable = await worker.SupportsPageSetupAsync(CancellationToken.None);
            pageLayoutCommandsAvailable = await worker.SupportsPageLayoutCommandsAsync(CancellationToken.None);
            pageBorderFillAvailable = await worker.SupportsPageBorderFillAsync(CancellationToken.None);
            if (!closing && pageSetupAvailable)
            {
                PageMenu.Visibility = Visibility.Visible;
                RefreshPageSetupAction();
            }
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
        }
    }

    private void RefreshPageSetupAction()
    {
        if (PageSetupMenuItem is not null)
            PageSetupMenuItem.IsEnabled = pageSetupAvailable && DocumentActionsAvailable && page is not null;
        if (PageBorderFillMenuItem is not null)
        {
            PageBorderFillMenuItem.Visibility = pageBorderFillAvailable ? Visibility.Visible : Visibility.Collapsed;
            PageBorderFillMenuItem.IsEnabled = pageBorderFillAvailable && DocumentActionsAvailable && page is not null;
        }
        if (PageBreakMenuItem is null)
            return;
        Visibility visibility = pageLayoutCommandsAvailable ? Visibility.Visible : Visibility.Collapsed;
        PageBreakMenuItem.Visibility = ColumnBreakMenuItem.Visibility = PageColumnsMenu.Visibility = visibility;
        PageBreakMenuItem.IsEnabled = ColumnBreakMenuItem.IsEnabled =
            DocumentActionsAvailable && CanInsertLayoutBreak;
        PageColumnsMenu.IsEnabled = DocumentActionsAvailable && page is not null;
    }

    private bool CanInsertLayoutBreak => pageLayoutCommandsAvailable && directEditing &&
        editorInfo is { Editing: true, Selection.Focus.CellPath.Length: 0 } && page?.Target == editorInfo.Target;

    private async void OnLayoutBreakClicked(object sender, RoutedEventArgs args)
    {
        await SettleDirectInputAsync();
        if (DocumentActionsAvailable && CanInsertLayoutBreak)
            await QueueLayoutBreakAsync(ReferenceEquals(sender, ColumnBreakMenuItem));
    }

    private Task QueueLayoutBreakAsync(bool column) => EnqueueDirectEdit(async () =>
    {
        if (!CanInsertLayoutBreak || page is not { } active)
            return;

        EditResult edit = await worker.InsertLayoutBreakAsync(active.Target, column, CancellationToken.None);
        await RefreshEditedPageAsync(active, edit);
        await UpdateDirectGeometryAsync(followCaret: true);
    });

    private async void OnPageColumnsClicked(object sender, RoutedEventArgs args)
    {
        await SettleDirectInputAsync();
        if (!pageLayoutCommandsAvailable || !DocumentActionsAvailable || page is not { } requested)
            return;

        editorBusy = true;
        RefreshButtons();
        try
        {
            CancellationToken token = CancellationToken.None;
            NativePageSetup setup = await worker.GetPageSetupAsync(requested, token);
            NativePageColumns original = setup.Columns ??
                throw new InvalidDataException("Native 단 설정을 읽을 수 없습니다.");
            NativePageColumns? columns = sender is FrameworkElement { Tag: string preset } &&
                int.TryParse(preset, out int count)
                ? new NativePageColumns(count, 0, true, 2268)
                : await ChoosePageColumnsAsync(original);
            if (columns is null || columns == original || closing ||
                page is not { } active || active.Target != requested.Target)
                return;
            if (editorInfo is not { Editing: true } info || info.Target != requested.Target)
            {
                if (setup.StartPosition is not { } start)
                    throw new InvalidOperationException("현재 구역에 편집할 본문 위치가 없습니다.");
                editorInfo = await worker.BeginEditAsync(requested.Target, new TextSelection(start, start), token);
            }
            EditResult edit = await worker.SetPageColumnsAsync(active.Target, setup.Section, columns, token);
            await RefreshEditedPageAsync(active, edit);
            await UpdateDirectGeometryAsync(followCaret: false, focus: directEditing);
        }
        catch (Exception error)
        {
            StatusText.Text = "다단 설정을 적용할 수 없습니다. " + error.Message;
        }
        finally
        {
            editorBusy = false;
            RefreshButtons();
        }
    }

    private async Task<NativePageColumns?> ChoosePageColumnsAsync(NativePageColumns initial)
    {
        const double unitsPerMillimeter = 7200 / 25.4;
        var count = new NumberBox { Header = "단 수", Minimum = 1, Maximum = 8,
            Value = Math.Clamp(initial.Count, 1, 8), SmallChange = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        var gap = new NumberBox { Header = "단 간격(mm)", Minimum = 0, Maximum = short.MaxValue / unitsPerMillimeter,
            Value = Math.Round(initial.Gap / unitsPerMillimeter, 2),
            SmallChange = 0.5, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        var kind = new ComboBox { Header = "단 종류", HorizontalAlignment = HorizontalAlignment.Stretch,
            Items = { "일반", "배분", "평행" }, SelectedIndex = initial.Kind };
        var same = new CheckBox { Content = "모든 단을 같은 너비로", IsChecked = initial.SameWidth };
        var panel = new StackPanel { Spacing = 12, Children = { count, kind, gap, same } };
        AutomationProperties.SetAutomationId(count, "PageColumnsCount");
        AutomationProperties.SetAutomationId(gap, "PageColumnsGap");
        var dialog = new ContentDialog { Title = "다단 설정", Content = panel, XamlRoot = Root.XamlRoot,
            PrimaryButtonText = "적용", CloseButtonText = "취소", DefaultButton = ContentDialogButton.Primary };
        dialog.PrimaryButtonClick += (_, args) => args.Cancel =
            !double.IsFinite(count.Value) || count.Value != Math.Truncate(count.Value) ||
            !double.IsFinite(gap.Value) || kind.SelectedIndex < 0;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return null;
        return new NativePageColumns((int)count.Value, kind.SelectedIndex, same.IsChecked == true,
            (int)Math.Round(gap.Value * unitsPerMillimeter));
    }

    private async void OnPageBorderFillClicked(object sender, RoutedEventArgs args)
    {
        await SettleDirectInputAsync();
        if (!pageBorderFillAvailable || !DocumentActionsAvailable || page is not { } requested)
            return;
        editorBusy = true;
        RefreshButtons();
        try
        {
            CancellationToken token = CancellationToken.None;
            NativePageBorderFill original = await worker.GetPageBorderFillAsync(requested, token);
            var dialog = new PageBorderFillDialog(original);
            if (!await PropertyWindow.ShowAsync(OwnerWindow, "쪽 테두리/배경", dialog, dialog.TryApply, height: 660) ||
                dialog.Changes.Count == 0 || closing || page is not { } active || active.Target != requested.Target)
                return;
            if (editorInfo is not { Editing: true } editing || editing.Target != active.Target)
            {
                if (original.StartPosition is not { } start)
                    throw new InvalidOperationException("현재 구역에 편집할 본문 위치가 없습니다.");
                editorInfo = await worker.BeginEditAsync(active.Target, new TextSelection(start, start), token);
            }
            EditResult edit = await worker.SetPageBorderFillAsync(active.Target, original.Section, dialog.Changes, token);
            await RefreshEditedPageAsync(active, edit);
            await UpdateDirectGeometryAsync(followCaret: false, focus: directEditing);
        }
        catch (Exception error)
        {
            StatusText.Text = "쪽 테두리/배경을 적용할 수 없습니다. " + error.Message;
        }
        finally
        {
            editorBusy = false;
            RefreshButtons();
        }
    }

    private async void OnPageSetupClicked(object sender, RoutedEventArgs args)
    {
        await SettleDirectInputAsync();
        if (!pageSetupAvailable || !DocumentActionsAvailable || page is not { } current)
            return;

        editorBusy = true;
        RefreshButtons();
        try
        {
            CancellationToken token = CancellationToken.None;
            NativePageSetup setup = await worker.GetPageSetupAsync(current, token);
            var dialog = new PageSetupDialog(setup.Settings);
            if (!await PropertyWindow.ShowAsync(OwnerWindow, "쪽 설정", dialog, dialog.TryApply, height: 560) ||
                dialog.Result is not { } settings || settings == setup.Settings || closing ||
                page is not { } active || active.Target != current.Target || active.FontGeneration != current.FontGeneration)
                return;

            if (editorInfo is not { Editing: true } info || info.Target != current.Target)
            {
                if (setup.StartPosition is not { } start)
                {
                    StatusText.Text = "현재 구역에서 편집할 수 있는 본문 위치를 찾지 못했습니다.";
                    return;
                }
                editorInfo = await worker.BeginEditAsync(current.Target, new TextSelection(start, start), token);
            }

            EditResult edit = await worker.SetPageSetupAsync(current.Target, setup.Section, settings, token);
            await RefreshEditedPageAsync(active, edit);
            await UpdateDirectGeometryAsync(followCaret: false, focus: directEditing);
        }
        catch (Exception error)
        {
            StatusText.Text = "쪽 설정을 적용할 수 없습니다. " + error.Message;
        }
        finally
        {
            editorBusy = false;
            RefreshButtons();
        }
    }
}
