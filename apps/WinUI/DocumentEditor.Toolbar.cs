using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private AppBarButton[]? quickActionButtons;
    private string[]? displayedQuickActions;
    private bool customizingQuickActions;

    private void UpdateEditorToolbar(EditorPreferences settings)
    {
        SetChromeVisible(toolbarSlide, !settings.ToolbarCollapsed);
        ShowToolbarMenu.IsChecked = !settings.ToolbarCollapsed;
        ToolbarFoldIcon.Glyph = settings.ToolbarCollapsed ? "\uE70D" : "\uE70E";
        string label = settings.ToolbarCollapsed ? "도구 모음 펼치기" : "도구 모음 접기";
        AutomationProperties.SetName(ToolbarFoldButton, label);
        ToolTipService.SetToolTip(ToolbarFoldButton, label + " (Ctrl+F1)");

        quickActionButtons ??= [NewButton, OpenButton, SaveButton, UndoButton, RedoButton, QuickCut, QuickCopy,
            QuickPaste, FindToolbarButton, SaveCopyButton, ExportPdfButton, CloseButton];
        if (displayedQuickActions?.SequenceEqual(settings.QuickActions) == true)
            return;
        displayedQuickActions = settings.QuickActions;
        var byName = quickActionButtons.ToDictionary(button => button.Name);
        DocumentCommandBar.IsOpen = false;
        DocumentCommandBar.PrimaryCommands.Clear();
        DocumentCommandBar.SecondaryCommands.Clear();
        foreach (string name in settings.QuickActions)
            if (byName.Remove(name, out var button))
                DocumentCommandBar.PrimaryCommands.Add(button);
        foreach (var button in quickActionButtons)
            if (byName.ContainsKey(button.Name))
                DocumentCommandBar.SecondaryCommands.Add(button);
    }

    private void OnFormattingStripSizeChanged(object sender, SizeChangedEventArgs args) => UpdateFormattingScrollButtons();

    private void OnFormattingScrolled(object sender, ScrollViewerViewChangedEventArgs args) => UpdateFormattingScrollButtons();

    private void UpdateFormattingScrollButtons()
    {
        if (FormattingLater is null || FormattingStrip.ActualWidth <= 0) return;
        bool overflow = FormattingCommands.ActualWidth > FormattingStrip.ActualWidth + 0.5;
        FormattingEarlier.Visibility = FormattingLater.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        FormattingEarlier.IsEnabled = FormattingScroll.HorizontalOffset > 0.5;
        FormattingLater.IsEnabled = FormattingScroll.HorizontalOffset + 0.5 < FormattingScroll.ScrollableWidth;
    }

    private void OnScrollFormattingCommands(object sender, RoutedEventArgs args)
    {
        double offset = FormattingScroll.HorizontalOffset;
        double viewport = FormattingScroll.ViewportWidth;
        bool forward = sender == FormattingLater;
        var commands = FormattingCommands.Children.OfType<Control>().Where(item => item.Visibility == Visibility.Visible);
        foreach (var item in forward ? commands : commands.Reverse())
        {
            double left = item.TransformToVisual(FormattingCommands).TransformPoint(new Windows.Foundation.Point()).X;
            if (forward ? left + item.ActualWidth > offset + viewport - 2 : left < offset + 2)
            {
                double target = forward ? left - 2 : left + item.ActualWidth + 2 - viewport;
                if (forward ? target <= offset + .5 : target >= offset - .5)
                    target = offset + (forward ? 1 : -1) * Math.Max(1, viewport - 4);
                target = Math.Clamp(target, 0, FormattingScroll.ScrollableWidth);
                FormattingScroll.ChangeView(target, null, null, disableAnimation: !motionSettings.AnimationsEnabled);
                break;
            }
        }
    }

    private async void OnToggleEditorToolbar(object sender, RoutedEventArgs args) =>
        await SaveEditorPreferenceAsync(current => current with { ToolbarCollapsed = !current.ToolbarCollapsed });

    private void OnQuickActionAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        bool shift = sender.Modifiers.HasFlag(VirtualKeyModifiers.Shift);
        if (sender.Key == VirtualKey.F1)
        {
            args.Handled = true;
            OnToggleEditorToolbar(ToolbarFoldButton, new RoutedEventArgs());
            return;
        }
        (AppBarButton Button, RoutedEventHandler Invoke) action = sender.Key switch
        {
            VirtualKey.N => (NewButton, OnNewDocumentClicked),
            VirtualKey.O => (OpenButton, OnOpenClicked),
            VirtualKey.S when shift => (SaveCopyButton, OnSaveCopyClicked),
            VirtualKey.S => (SaveButton, OnSaveClicked),
            VirtualKey.Z when !shift => (UndoButton, OnUndoClicked),
            _ => (RedoButton, OnRedoClicked),
        };
        if (!action.Button.IsEnabled || ((sender.Key is VirtualKey.Z or VirtualKey.Y) &&
            FocusManager.GetFocusedElement(Root.XamlRoot) is TextBox field && field != DirectInput))
            return;
        args.Handled = true;
        action.Invoke(action.Button, new RoutedEventArgs());
    }

    private async void OnCustomizeQuickActions(object sender, RoutedEventArgs args)
    {
        if (customizingQuickActions || owner is null || quickActionButtons is null) return;
        customizingQuickActions = true;
        var buttons = quickActionButtons.ToDictionary(button => button.Name);
        var pinned = preferences.QuickActions.Where(buttons.ContainsKey).ToList();
        var rows = new StackPanel { Spacing = 2 };
        var reset = new Button { Content = "기본값 복원", HorizontalAlignment = HorizontalAlignment.Left };
        var content = new StackPanel { Spacing = 10, Children = { rows, reset } };

        void RenderRows()
        {
            rows.Children.Clear();
            foreach (string name in pinned.Concat(buttons.Keys.Except(pinned)))
            {
                int index = pinned.IndexOf(name);
                string label = buttons[name].Label;
                var show = new CheckBox { Content = label, IsChecked = index >= 0, MinWidth = 0 };
                AutomationProperties.SetAutomationId(show, "Pin" + name);
                var row = new Grid { ColumnSpacing = 4 };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(show);
                async void PinChanged(object sender, RoutedEventArgs args)
                {
                    if (show.IsChecked == true) pinned.Add(name);
                    else pinned.Remove(name);
                    await CommitAsync();
                }
                show.Checked += PinChanged;
                show.Unchecked += PinChanged;
                void AddMoveButton(int direction, int column, string glyph)
                {
                    var move = new Button
                    {
                        Content = new FontIcon { Glyph = glyph, FontSize = 12 },
                        Style = (Style)Root.Resources["ToolbarIconButtonStyle"],
                        IsEnabled = index >= 0 && index + direction >= 0 && index + direction < pinned.Count,
                    };
                    string title = label + (direction < 0 ? " 위로 이동" : " 아래로 이동");
                    AutomationProperties.SetName(move, title);
                    ToolTipService.SetToolTip(move, title);
                    Grid.SetColumn(move, column);
                    row.Children.Add(move);
                    move.Click += async (_, _) =>
                    {
                        pinned.RemoveAt(index);
                        pinned.Insert(index + direction, name);
                        await CommitAsync();
                    };
                }
                AddMoveButton(-1, 1, "\uE70E");
                AddMoveButton(1, 2, "\uE70D");
                rows.Children.Add(row);
            }
        }
        async Task CommitAsync()
        {
            string[] value = pinned.ToArray();
            RenderRows();
            await SaveEditorPreferenceAsync(current => current with { QuickActions = value });
        }
        reset.Click += async (_, _) =>
        {
            pinned.Clear();
            pinned.AddRange(EditorPreferences.DefaultQuickActions);
            await CommitAsync();
        };
        try
        {
            RenderRows();
            await PropertyWindow.ShowAsync(owner, "빠른 실행 도구 모음", ScrollSettings(content), apply: null, height: 500);
        }
        finally
        {
            customizingQuickActions = false;
        }
    }
}
