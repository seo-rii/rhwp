using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private bool CanUseParagraphStyle(TextSelection selection) =>
        CurrentCellFormatTarget is not null || selection.Focus.CellPath.Length <= 1 || nestedCellParagraphStyles;

    private async void OnParagraphStyleFlyoutOpened(object sender, object args)
    {
        if (sender is not MenuFlyout flyout)
            return;

        flyout.Items.Clear();
        var placeholder = new MenuFlyoutItem { Text = "문단 양식 불러오는 중…", IsEnabled = false };
        flyout.Items.Add(placeholder);
        try
        {
            await SettleDirectInputAsync();
            if (!DocumentActionsAvailable || dragPointer is not null ||
                !TryGetFormattingSelection(false, out PageInfo? requested, out TextSelection? selection) ||
                !CanUseParagraphStyle(selection))
                return;

            var context = new FormattingContext(requested.Target, requested.FontGeneration, selection, selectedTableCells);
            NativeParagraphStyleCatalog catalog = CurrentCellFormatTarget is { } cells
                ? (await worker.ReadCellAppearanceAsync(requested.Target, cells, CancellationToken.None)).StyleCatalog
                : await worker.GetParagraphStylesAsync(requested.Target, selection, CancellationToken.None);
            if (!flyout.IsOpen || !flyout.Items.Contains(placeholder) ||
                !TryGetFormattingSelection(false, out PageInfo? current, out TextSelection? active) ||
                !context.Matches(current, active, selectedTableCells))
                return;

            if (catalog.Styles.Length == 0)
            {
                placeholder.Text = "사용할 수 있는 문단 양식이 없습니다.";
                return;
            }
            foreach (NativeParagraphStyle style in catalog.Styles)
            {
                var item = new ToggleMenuFlyoutItem
                {
                    Text = style.DisplayName,
                    IsChecked = style.Id == catalog.CurrentStyleId,
                };
                AutomationProperties.SetAutomationId(item, $"ParagraphStyleOption-{style.Id}");
                item.Click += async (_, _) => await QueueFormattingAsync(false, (page, _, blockCells) =>
                    worker.ApplyParagraphStyleAsync(page.Target, style.Id, CancellationToken.None, blockCells), context);
                flyout.Items.Add(item);
            }
            flyout.Items.Remove(placeholder);
        }
        catch (Exception error)
        {
            placeholder.Text = "문단 양식을 불러올 수 없습니다.";
            StatusText.Text = placeholder.Text + " " + error.Message;
        }
    }

    private async void OnParagraphStyleClicked(object sender, RoutedEventArgs args)
    {
        await SettleDirectInputAsync();
        if (ParagraphStyleButton.Visibility != Visibility.Visible || !DocumentActionsAvailable ||
            dragPointer is not null ||
            !TryGetFormattingSelection(false, out PageInfo? requested, out TextSelection? selection) ||
            !CanUseParagraphStyle(selection))
            return;

        var context = new FormattingContext(requested.Target, requested.FontGeneration, selection, selectedTableCells);
        byte? styleId;
        editorBusy = true;
        RefreshButtons();
        try
        {
            NativeParagraphStyleCatalog catalog = CurrentCellFormatTarget is { } cells
                ? (await worker.ReadCellAppearanceAsync(requested.Target, cells, CancellationToken.None)).StyleCatalog
                : await worker.GetParagraphStylesAsync(requested.Target, selection, CancellationToken.None);
            if (catalog.Styles.Length == 0)
            {
                StatusText.Text = "이 문서에서 적용할 수 있는 문단 양식이 없습니다.";
                return;
            }
            styleId = await ShowParagraphStyleDialogAsync(catalog);
        }
        catch (Exception error)
        {
            StatusText.Text = "문단 양식을 불러올 수 없습니다. " + error.Message;
            return;
        }
        finally
        {
            editorBusy = false;
            RefreshButtons();
        }

        if (styleId is byte chosen)
        {
            await QueueFormattingAsync(false, (current, _, cells) => worker.ApplyParagraphStyleAsync(current.Target,
                chosen, CancellationToken.None, cells), context);
        }
    }

    private async Task<byte?> ShowParagraphStyleDialogAsync(NativeParagraphStyleCatalog catalog)
    {
        var styles = new ListView
        {
            ItemsSource = catalog.Styles.Select(style => new ListViewItem { Content = style.DisplayName, Tag = style.Id }).ToArray(),
            SelectionMode = ListViewSelectionMode.Single,
            Height = 240,
        };
        AutomationProperties.SetName(styles, "문단 양식");
        AutomationProperties.SetAutomationId(styles, "ParagraphStyleList");
        var dialog = new ContentDialog
        {
            Title = "문단 양식",
            XamlRoot = Root.XamlRoot,
            Content = styles,
            CloseButtonText = "닫기",
        };
        styles.SelectedIndex = Array.FindIndex(catalog.Styles, style => style.Id == catalog.CurrentStyleId);
        byte? picked = null;
        styles.IsItemClickEnabled = true;
        styles.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is ListViewItem { Tag: byte id }) { picked = id; dialog.Hide(); }
        };
        styles.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter && styles.SelectedIndex >= 0)
            { picked = catalog.Styles[styles.SelectedIndex].Id; e.Handled = true; dialog.Hide(); }
        };
        styles.Loaded += (_, _) =>
        {
            if (styles.SelectedItem is ListViewItem selected)
                styles.ScrollIntoView(selected);
            styles.Focus(FocusState.Programmatic);
        };
        await dialog.ShowAsync();
        return picked;
    }
}
