using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private bool studioShortcutsInitialized;
    private string? installedShortcutMap;
    private Dictionary<ShortcutGesture, string> userShortcuts = [];

    private void InitializeStudioShortcuts()
    {
        if (!studioShortcutsInitialized)
        {
            studioShortcutsInitialized = true;
            Root.PreviewKeyDown += OnUserShortcutPreviewKeyDown;
            TextCharacterShapeMenu.KeyboardAccelerators.Clear();
            TextParagraphShapeMenu.KeyboardAccelerators.Clear();
            SymbolMenuItem.KeyboardAccelerators.Clear();
            PageSetupMenuItem.KeyboardAccelerators.Clear();
        }
        string signature = string.Join("|", preferences.ShortcutOverrides.OrderBy(item => item.Key)
            .Select(item => item.Key + "=" + item.Value));
        if (installedShortcutMap == signature) return;
        installedShortcutMap = signature;
        userShortcuts = EditorShortcutRegistry.Resolve(preferences.ShortcutOverrides)
            .ToDictionary(binding => binding.Gesture, binding => binding.Command.Id);
        Root.KeyboardAccelerators.Clear();
        foreach ((ShortcutGesture gesture, string command) in userShortcuts)
        {
            var accelerator = new KeyboardAccelerator
            {
                Key = (VirtualKey)gesture.Key,
                Modifiers = ToWindowsModifiers(gesture.Modifiers),
                IsEnabled = suspendedView is null,
            };
            accelerator.Invoked += (_, args) => args.Handled = TryInvokeUserShortcut(command);
            Root.KeyboardAccelerators.Add(accelerator);
        }
        UpdateShortcutHints();
    }

    private static VirtualKeyModifiers ToWindowsModifiers(ShortcutModifiers value) =>
        (value.HasFlag(ShortcutModifiers.Control) ? VirtualKeyModifiers.Control : VirtualKeyModifiers.None) |
        (value.HasFlag(ShortcutModifiers.Alt) ? VirtualKeyModifiers.Menu : VirtualKeyModifiers.None) |
        (value.HasFlag(ShortcutModifiers.Shift) ? VirtualKeyModifiers.Shift : VirtualKeyModifiers.None);

    private static ShortcutGesture CurrentShortcut(VirtualKey key) => new((int)key,
        (IsKeyPressed(VirtualKey.Control) ? ShortcutModifiers.Control : ShortcutModifiers.None) |
        (IsKeyPressed(VirtualKey.Menu) ? ShortcutModifiers.Alt : ShortcutModifiers.None) |
        (IsKeyPressed(VirtualKey.Shift) ? ShortcutModifiers.Shift : ShortcutModifiers.None));

    private bool EditingUtilityText => Root.XamlRoot is { } root &&
        FocusManager.GetFocusedElement(root) is TextBox focused && focused != DirectInput;

    private void OnUserShortcutPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || HasActiveComposition || suspendedView is not null ||
            IsKeyPressed(VirtualKey.LeftWindows) || IsKeyPressed(VirtualKey.RightWindows)) return;
        if (pageAreaEdit is not null)
        {
            HandlePageAreaEditKey(args);
            return;
        }
        ShortcutGesture gesture = CurrentShortcut(args.Key);
        // 셀 블록에서는 Ctrl+Shift+S가 다른 이름으로 저장이 아니라 블록 합계다.
        if (gesture.Modifiers == (ShortcutModifiers.Control | ShortcutModifiers.Shift) && !EditingUtilityText &&
            TryHandleTableToolKey(args.Key, control: true, shift: true))
        {
            args.Handled = true;
            return;
        }
        if (userShortcuts.TryGetValue(gesture, out string? command))
        {
            if (IsWordMovementKey(args.Key) && command.StartsWith("view.zoom", StringComparison.Ordinal))
                return;
            args.Handled = TryInvokeUserShortcut(command);
            return;
        }
        // The direct input host also interprets a few legacy key combinations.
        // Suppress only those whose command has been rebound or disabled, while
        // preserving ordinary TextBox selection, copy and undo behavior.
        if (!EditingUtilityText && EditorShortcutRegistry.DefaultGestures.Contains(gesture)) args.Handled = true;
    }

    private bool TryInvokeUserShortcut(string command)
    {
        if (closing || updateSuspended || suspendedView is not null || HasActiveComposition || owner is null || !Root.IsLoaded) return false;
        bool utility = EditingUtilityText;
        if (utility && (command.StartsWith("edit.", StringComparison.Ordinal) ||
            command.StartsWith("format.", StringComparison.Ordinal) || command.StartsWith("page.", StringComparison.Ordinal) ||
            command.StartsWith("insert.", StringComparison.Ordinal) || command.StartsWith("view.zoom", StringComparison.Ordinal) ||
            command == "view.actual")) return false;
        var routed = new RoutedEventArgs();
        switch (command)
        {
            case "file.new" when CanSwitchAway: OnNewDocumentClicked(NewButton, routed); return true;
            case "file.open" when CanSwitchAway: OnOpenClicked(OpenButton, routed); return true;
            case "file.save" when CanSwitchAway && HasDocument: OnSaveClicked(SaveButton, routed); return true;
            case "file.saveAs" when CanSwitchAway && HasDocument: OnSaveCopyClicked(SaveCopyButton, routed); return true;
            case "file.close" when CanSwitchAway: OnCloseClicked(CloseButton, routed); return true;
            case "file.print" when PrintMenuItem.IsEnabled: OnPrintClicked(PrintMenuItem, routed); return true;
            case "edit.undo" or "edit.redo" when CanQueueDirectEdit && page is not null:
                EmptyInputControl();
                _ = EnqueueDirectEdit(() => EditHistoryAsync(command == "edit.redo")); return true;
            case "edit.cut" or "edit.copy" when CanQueueDirectEdit && (directEditing || selectedPicture is not null ||
                selectedTable is not null || selectedTableCells is { Phase: CellSelectionPhase.WholeTable }):
            case "edit.paste" when CanQueueDirectEdit && directEditing:
                if (command != "edit.copy") EmptyInputControl();
                EnqueueClipboardAction(command == "edit.cut" ? VirtualKey.X : command == "edit.copy" ? VirtualKey.C : VirtualKey.V);
                return true;
            case "edit.formatCopy" when copyFormatItem is { IsEnabled: true }:
                _ = CopyOrPasteFormatAsync(); return true;
            case "edit.selectAll" when CanQueueDirectEdit && directEditing:
                EmptyInputControl();
                ulong? viewport = CaptureCaretViewport();
                _ = EnqueueDirectEdit(() => ApplyDirectKeyAsync(NativeEditKey.SelectAll, false, viewport)); return true;
            case "edit.find" or "edit.replace" when FindToolbarButton.IsEnabled:
                _ = ShowSearchPanelAsync(command == "edit.replace"); return true;
            case "edit.history" when DocumentActionsAvailable: OnHistoryClicked(DocumentHistoryMenu, routed); return true;
            case "format.bold" when CanInvokeFormattingAccelerator(ApplyBoldButton): _ = ToggleBoldAsync(); return true;
            case "format.italic" when CanInvokeFormattingAccelerator(ApplyItalicButton):
                _ = ToggleCharacterDecorationAsync(NativeCharacterDecoration.Italic); return true;
            case "format.underline" when CanInvokeFormattingAccelerator(ApplyUnderlineButton):
                _ = ToggleCharacterDecorationAsync(NativeCharacterDecoration.Underline); return true;
            case "format.grow" when IncreaseFontSizeMenuItem.IsEnabled:
                OnRelativeFontSizeClicked(IncreaseFontSizeMenuItem, routed); return true;
            case "format.shrink" when DecreaseFontSizeMenuItem.IsEnabled:
                OnRelativeFontSizeClicked(DecreaseFontSizeMenuItem, routed); return true;
            case "format.style" when CanInvokeFormattingAccelerator(ParagraphStyleButton):
                OnParagraphStyleClicked(ParagraphStyleButton, routed); return true;
            case "format.character" when TextCharacterShapeMenu.IsEnabled: OnTextCharacterShape(TextCharacterShapeMenu, routed); return true;
            case "format.paragraph" when TextParagraphShapeMenu.IsEnabled: OnTextParagraphShape(TextParagraphShapeMenu, routed); return true;
            case "insert.symbol" when SymbolMenuItem.IsEnabled: OnInsertSymbolClicked(SymbolMenuItem, routed); return true;
            case "page.setup" when PageSetupMenuItem.IsEnabled: OnPageSetupClicked(PageSetupMenuItem, routed); return true;
            case "page.break" when CanInsertLayoutBreak: OnLayoutBreakClicked(PageBreakMenuItem, routed); return true;
            case "page.columnBreak" when CanInsertLayoutBreak: OnLayoutBreakClicked(ColumnBreakMenuItem, routed); return true;
            case "view.toolbar": OnToggleEditorToolbar(ToolbarFoldButton, routed); return true;
            case "view.zoomIn": return TryZoomFromKey(VirtualKey.Up);
            case "view.zoomOut": return TryZoomFromKey(VirtualKey.Down);
            case "view.actual": return TryZoomFromKey(VirtualKey.Number0);
            case "view.fullscreen": ToggleFullScreen(); return true;
            default: return false;
        }
    }

    private void UpdateShortcutHints()
    {
        void Visit(IEnumerable<MenuFlyoutItemBase> items)
        {
            foreach (var item in items)
                if (item is MenuFlyoutSubItem nested) Visit(nested.Items);
                else if (item is MenuFlyoutItem menu)
                {
                    string label = menu.Text.TrimEnd('…', '.');
                    string? id = EditorShortcutRegistry.Commands.FirstOrDefault(command => command.Label == label)?.Id;
                    id ??= label == "편집 용지" ? "page.setup" : null;
                    if (id is not null) menu.KeyboardAcceleratorTextOverride = EditorShortcutRegistry.Label(id, preferences.ShortcutOverrides);
                }
        }
        foreach (MenuBarItem menu in DocumentMenuBar.Items) Visit(menu.Items);
        IncreaseFontSizeMenuItem.KeyboardAcceleratorTextOverride = EditorShortcutRegistry.Label("format.grow", preferences.ShortcutOverrides);
        DecreaseFontSizeMenuItem.KeyboardAcceleratorTextOverride = EditorShortcutRegistry.Label("format.shrink", preferences.ShortcutOverrides);
        ShowToolbarMenu.KeyboardAcceleratorTextOverride = EditorShortcutRegistry.Label("view.toolbar", preferences.ShortcutOverrides);
        FullScreenMenuItem.KeyboardAcceleratorTextOverride = EditorShortcutRegistry.Label("view.fullscreen", preferences.ShortcutOverrides);
    }

    private Grid CreateShortcutSettings()
    {
        var search = new TextBox { PlaceholderText = "명령 또는 키 조합 검색" };
        AutomationProperties.SetName(search, "단축키 검색");
        AutomationProperties.SetAutomationId(search, "ShortcutSearch");
        var resetAll = new Button { Content = "모든 기본값 복원", HorizontalAlignment = HorizontalAlignment.Right };
        AutomationProperties.SetAutomationId(resetAll, "ShortcutResetAll");
        var rows = new StackPanel { Spacing = 8 };
        ScrollViewer list = ScrollSettings(rows);
        AutomationProperties.SetName(list, "단축키 목록");
        AutomationProperties.SetAutomationId(list, "ShortcutList");
        var note = new TextBlock { Text = "키를 입력한 뒤 Enter를 누르거나 다른 항목으로 이동하면 저장됩니다. 빈칸은 단축키를 해제합니다.", TextWrapping = TextWrapping.Wrap };
        var panel = new Grid { RowSpacing = 8, Children = { search, note, resetAll, list } };
        for (int i = 0; i < 3; i++) panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition());
        Grid.SetRow(note, 1); Grid.SetRow(resetAll, 2); Grid.SetRow(list, 3);

        void Filter()
        {
            string query = search.Text.Trim();
            rows.Children.Clear();
            string? category = null;
            foreach (EditorShortcutCommand command in EditorShortcutRegistry.Commands)
            {
                string label = EditorShortcutRegistry.Label(command.Id, preferences.ShortcutOverrides);
                if (!(command.Category + command.Label + label).Contains(query, StringComparison.CurrentCultureIgnoreCase)) continue;
                if (command.Category != category)
                {
                    rows.Children.Add(SettingsHeading(command.Category));
                    category = command.Category;
                }
                string value = preferences.ShortcutOverrides.TryGetValue(command.Id, out string? custom) ? custom : command.Defaults[0];
                var input = new TextBox { Text = value, PlaceholderText = "지정 안 함", MinWidth = 150, MaxWidth = 220 };
                AutomationProperties.SetName(input, command.Label + " 단축키");
                AutomationProperties.SetAutomationId(input, "ShortcutBinding_" + command.Id);
                var reset = new Button { Content = "기본값", VerticalAlignment = VerticalAlignment.Top };
                AutomationProperties.SetAutomationId(reset, "ShortcutReset_" + command.Id);
                var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
                AutomationProperties.SetAutomationId(error, "ShortcutConflict_" + command.Id);
                var keys = new StackPanel { Spacing = 4, Children = { input,
                    new TextBlock { Text = "기본: " + string.Join(" / ", command.Defaults), TextWrapping = TextWrapping.Wrap }, error } };
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock { Text = command.Label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 8, 0, 0) });
                row.Children.Add(keys); Grid.SetColumn(keys, 1);
                row.Children.Add(reset); Grid.SetColumn(reset, 2);
                rows.Children.Add(row);
                var rowWrite = new SemaphoreSlim(1);
                async Task CommitAsync(bool restore)
                {
                    await rowWrite.WaitAsync();
                    try
                    {
                        if (!restore && input.Text.Trim() == value) return;
                        string? requested = restore ? null : input.Text;
                        await OwnerWindow.SavePreferencesAsync(current =>
                        {
                            if (!EditorShortcutRegistry.TryChange(current.ShortcutOverrides, command.Id, requested,
                                out var updated, out string? conflict)) throw new InvalidOperationException(conflict);
                            return current with { ShortcutOverrides = updated };
                        });
                        value = preferences.ShortcutOverrides.TryGetValue(command.Id, out string? saved) ? saved : command.Defaults[0];
                        input.Text = value;
                        error.Visibility = Visibility.Collapsed;
                    }
                    catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidOperationException)
                    { error.Text = failure.Message; error.Visibility = Visibility.Visible; }
                    finally { rowWrite.Release(); }
                }
                input.LostFocus += async (_, _) => await CommitAsync(false);
                input.PreviewKeyDown += async (_, args) =>
                {
                    if (args.Key == VirtualKey.Enter) { args.Handled = true; await CommitAsync(false); }
                    else if (args.Key == VirtualKey.Escape) { args.Handled = true; input.Text = value; error.Visibility = Visibility.Collapsed; }
                };
                reset.Click += async (_, _) => await CommitAsync(true);
            }
            const string navigation = "표 셀 이동: Tab / Shift+Tab · 셀 블록 선택: F5 · 개체 지우기: Delete · 개체에서 본문으로: F2 / Esc · 수식 창 입력 완료: Ctrl+Enter";
            if (navigation.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            {
                rows.Children.Add(SettingsHeading("문맥에 따라 동작하는 키"));
                rows.Children.Add(new TextBlock { Text = navigation, TextWrapping = TextWrapping.Wrap });
            }
            if (rows.Children.Count == 0) rows.Children.Add(new TextBlock { Text = "검색 결과가 없습니다." });
            if (list.IsLoaded) list.ChangeView(null, 0, null, disableAnimation: true);
        }
        search.TextChanged += (_, _) => Filter();
        resetAll.Click += async (_, _) =>
        {
            await SaveEditorPreferenceAsync(current => current with { ShortcutOverrides = new(StringComparer.Ordinal) });
            Filter();
        };
        Filter();
        return panel;
    }
}
