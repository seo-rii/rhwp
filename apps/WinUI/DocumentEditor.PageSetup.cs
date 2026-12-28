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

    private async void OnPageColumnsClicked(object sender, RoutedEventArgs args) => await ShowPageColumnsAsync((sender as FrameworkElement)?.Tag as string);

    private async Task ShowPageColumnsAsync(string? preset, PageInfo? restorePage = null)
    {
        await SettleDirectInputAsync();
        if (!pageLayoutCommandsAvailable || !DocumentActionsAvailable || (restorePage ?? page) is not { } requested)
            return;

        try
        {
            var token = CancellationToken.None;
            NativePageSetup setup = await worker.GetPageSetupAsync(requested, token);
            if (page?.Target != requested.Target || setup.Columns is not { } original) return;
            if (int.TryParse(preset, out int count))
            {
                var columns = new NativePageColumns(count, 0, true, 2268);
                if (columns != original)
                    await QueuePropertyEditAsync(() => page?.Target == requested.Target, async () =>
                    {
                        await EnsureSectionEditAsync(requested, setup.StartPosition);
                        var edit = await worker.SetPageColumnsAsync(requested.Target, setup.Section, columns, token);
                        await RefreshEditedPageAsync(requested, edit);
                    });
                return;
            }
            const double unitsPerMm = 7200 / 25.4;
            var number = new NumberBox { Header = "단 수", Minimum = 1, Maximum = 8, Value = original.Count,
                SmallChange = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
            var gap = new NumberBox { Header = "단 간격 (mm)", Minimum = 0, Maximum = short.MaxValue / unitsPerMm,
                Value = Math.Round(original.Gap / unitsPerMm, 2), SmallChange = .5, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
            var kind = new ComboBox { Header = "단 종류", HorizontalAlignment = HorizontalAlignment.Stretch,
                Items = { "일반", "배분", "평행" }, SelectedIndex = original.Kind };
            var same = new CheckBox { Content = "모든 단을 같은 너비로", IsChecked = original.SameWidth };
            var fields = new StackPanel { Spacing = 12, Children = { number, kind, gap, same } };
            AutomationProperties.SetAutomationId(number, "PageColumnsCount");
            AutomationProperties.SetAutomationId(gap, "PageColumnsGap");
            var last = original;
            await ShowLiveSectionAsync("다단 설정", fields, 340, requested, setup.Section, setup.StartPosition, async active =>
            {
                if (!double.IsFinite(number.Value) || number.Value != Math.Truncate(number.Value) ||
                    !double.IsFinite(gap.Value) || kind.SelectedIndex < 0) return null;
                int units = gap.Value == Math.Round(original.Gap / unitsPerMm, 2) ? original.Gap : (int)Math.Round(gap.Value * unitsPerMm);
                var next = new NativePageColumns((int)number.Value, kind.SelectedIndex, same.IsChecked == true, units);
                if (next == last) return null;
                var edit = await worker.SetPageColumnsAsync(active.Target, setup.Section, next, token);
                last = next;
                return edit;
            });
        }
        catch (Exception error) { if (!closing) StatusText.Text = "다단 설정을 열 수 없습니다. " + error.Message; }
    }

    private async void OnPageBorderFillClicked(object sender, RoutedEventArgs args) => await ShowPageBorderFillAsync();

    private async Task ShowPageBorderFillAsync(PageInfo? restorePage = null)
    {
        await SettleDirectInputAsync();
        if (!pageBorderFillAvailable || !DocumentActionsAvailable || (restorePage ?? page) is not { } requested) return;
        try
        {
            var token = CancellationToken.None;
            var original = await worker.GetPageBorderFillAsync(requested, token);
            var form = new PageBorderFillDialog(original);
            var previous = original.Properties;
            await ShowLiveSectionAsync("쪽 테두리/배경", form, 660, requested, original.Section, original.StartPosition, async active =>
            {
                if (!form.TryApply(previous) || form.Changes.Count == 0) return null;
                var result = await worker.SetPageBorderFillAsync(active.Target, original.Section, form.Changes, token);
                if (result.Outcome.DocumentChanged)
                    previous = (await worker.GetPageBorderFillAsync(active with { Target = result.Target }, token)).Properties;
                return result;
            }, form.Bind);
        }
        catch (Exception error) { if (!closing) StatusText.Text = "쪽 테두리/배경을 열 수 없습니다. " + error.Message; }
    }

    private async void OnPageSetupClicked(object sender, RoutedEventArgs args) => await ShowPageSetupAsync();

    private async Task ShowPageSetupAsync(PageInfo? restorePage = null)
    {
        await SettleDirectInputAsync();
        if (!pageSetupAvailable || !DocumentActionsAvailable || (restorePage ?? page) is not { } requested) return;
        try
        {
            var token = CancellationToken.None;
            var setup = await worker.GetPageSetupAsync(requested, token);
            var form = new PageSetupDialog(setup.Settings);
            var last = setup.Settings;
            await ShowLiveSectionAsync("쪽 설정", form, 560, requested, setup.Section, setup.StartPosition, async active =>
            {
                if (!form.TryApply() || form.Result is not { } next || next == last) return null;
                var result = await worker.SetPageSetupAsync(active.Target, setup.Section, next, token);
                last = next;
                return result;
            });
        }
        catch (Exception error) { if (!closing) StatusText.Text = "쪽 설정을 열 수 없습니다. " + error.Message; }
    }

    private async Task ShowLiveSectionAsync(string title, FrameworkElement fields, int height, PageInfo requested, uint section,
        TextPosition? start, Func<PageInfo, Task<EditResult?>> commit, Action<LivePropertyInputs>? bind = null)
    {
        var expected = requested.Target;
        bool Current() => page is { } active && active.Target == expected && active.FontGeneration == requested.FontGeneration &&
            (active.Section is null || active.Section == section);
        await ShowLiveObjectPropertiesAsync(title, fields, height, true, Current, async () =>
        {
            if (page is not { } current) return;
            await EnsureSectionEditAsync(current, start);
            if (await commit(current) is not { } edit || !edit.Outcome.DocumentChanged) return;
            await RefreshEditedPageAsync(current, edit);
            await UpdateDirectGeometryAsync(followCaret: false, focus: false);
            expected = edit.Target;
        }, bind, window: true);
    }

    private async Task EnsureSectionEditAsync(PageInfo current, TextPosition? start)
    {
        if (editorInfo is { Editing: true } info && info.Target == current.Target) return;
        if (start is null) throw new InvalidOperationException("현재 구역에 편집할 본문 위치가 없습니다.");
        editorInfo = await worker.BeginEditAsync(current.Target, new TextSelection(start, start), CancellationToken.None);
    }
}
