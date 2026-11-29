using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private const string NoHighlightColor = "#FFFFFF";
    private bool appearancePickerOpen;

    private int? SelectedFontLanguage =>
        FontLanguageScope is { Visibility: Visibility.Visible, SelectedIndex: > 0 } scope
            ? scope.SelectedIndex - 1 : null;

    private sealed record FontChoice(string? Family = null, EditorFontSet? Set = null);

    private enum CharacterAppearance
    {
        Font,
        TextColor,
        Highlight,
    }

    private async void OnFormattingFontClicked(object sender, RoutedEventArgs args) =>
        await ChooseCharacterAppearanceAsync(CharacterAppearance.Font);

    private async void OnFormattingTextColorClicked(object sender, RoutedEventArgs args) =>
        await ChooseCharacterAppearanceAsync(CharacterAppearance.TextColor);

    private async void OnFormattingHighlightClicked(object sender, RoutedEventArgs args) =>
        await ChooseCharacterAppearanceAsync(CharacterAppearance.Highlight);

    private void OnFontLanguageChanged(object sender, SelectionChangedEventArgs args)
    {
        if (FormattingFontLabel is not null)
            DisplayFormattingFont(displayedFormatting);
    }

    private async Task ChooseCharacterAppearanceAsync(CharacterAppearance appearance)
    {
        await SettleDirectInputAsync();
        bool supported = appearance switch
        {
            CharacterAppearance.Font => appearanceFormattingAvailable && systemFontChooserAvailable,
            CharacterAppearance.TextColor => appearanceFormattingAvailable,
            CharacterAppearance.Highlight => highlightFormattingAvailable,
            _ => false,
        };
        if (appearancePickerOpen || !supported || !DocumentActionsAvailable || dragPointer is not null ||
            !TryGetFormattingSelection(!typingFormattingAvailable, out PageInfo? requested, out TextSelection? original, allowCharacterRange: true))
            return;

        var context = new FormattingContext(requested.Target, requested.FontGeneration, original, selectedTableCells);
        int? language = SelectedFontLanguage;
        string? color = null;
        FontChoice? font = null;
        appearancePickerOpen = true;
        try
        {
            // The picker edits the captured range. Reading a sample for its initial color
            // must not prevent a valid edit, for example when a selection has mixed formatting.
            NativeSelectionFormatting? current = null;
            if (formattingInspectionAvailable)
            {
                try
                {
                    current = await worker.GetSelectionFormattingAsync(requested.Target, requested.FontGeneration,
                        original, CancellationToken.None, CurrentCellFormatTarget);
                }
                catch (InvalidOperationException error) { Debug.WriteLine(error); }
                catch (InvalidDataException error) { Debug.WriteLine(error); }
            }
            if (appearance == CharacterAppearance.Font)
                font = await ShowFontChooserAsync(requested.Target, current, language);
            else
                color = await ShowCharacterColorAsync(appearance == CharacterAppearance.TextColor ? current?.TextColor :
                    current?.ShadeColor, highlight: appearance == CharacterAppearance.Highlight);
        }
        catch (Exception error)
        {
            StatusText.Text = "글자 모양을 변경할 수 없습니다. " + error.Message;
            return;
        }
        finally
        {
            appearancePickerOpen = false;
        }

        if (font is null && color is null)
        {
            RestorePageEditFocus();
            return;
        }

        if (!TryGetFormattingSelection(!typingFormattingAvailable, out PageInfo? at, out TextSelection? range, allowCharacterRange: true) ||
            !context.Matches(at, range, selectedTableCells))
        {
            if (!closing) StatusText.Text = "문서의 선택 영역이 바뀌었습니다. 색이나 글꼴을 적용할 텍스트를 다시 선택하세요.";
            return;
        }
        await QueueFormattingAsync(!typingFormattingAvailable, async (current, _, cells) =>
        {
            if (font?.Set is { } set)
                return await worker.FormatFontSetAsync(current.Target, set.Families, CancellationToken.None, cells);
            if (font?.Family is { } family)
            {
                EditResult edit = await worker.FormatCharacterAppearanceAsync(current.Target, family, textColor: null,
                    CancellationToken.None, language, cells);
                await RememberFontAsync(family);
                return edit;
            }
            return appearance == CharacterAppearance.TextColor
                ? await worker.FormatCharacterAppearanceAsync(current.Target, fontName: null, color, CancellationToken.None, cells: cells)
                : await worker.SetCharacterHighlightAsync(current.Target, color!, CancellationToken.None, cells);
        }, context, allowCharacterRange: true);
    }

    private async Task RememberFontAsync(string family)
    {
        if (string.Equals(preferences.RecentFonts.FirstOrDefault(), family, StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            await OwnerWindow.SavePreferencesAsync(current => current with
            {
                RecentFonts = current.RecentFonts.Prepend(family).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(EditorPreferences.MaxRecentFonts).ToArray(),
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine(error);
        }
    }

    private async Task<FontChoice?> ShowFontChooserAsync(DocumentTarget document, NativeSelectionFormatting? formatting,
        int? language)
    {
        string[] installed = await worker.GetSystemFontFamiliesAsync(document, CancellationToken.None);
        if (closing || Visibility != Visibility.Visible || Root.XamlRoot is null || page?.Target != document) return null;
        bool showFontSets = language is null && FontLanguageScope.Visibility == Visibility.Visible;
        EditorFontSet[] fontSets = showFontSets ? EditorFontSet.BuiltIn.Concat(preferences.FontSets).ToArray() : [];
        if (installed.Length == 0 && fontSets.Length == 0)
            throw new InvalidOperationException("사용 가능한 시스템 글꼴이 없습니다.");

        int slot = language ?? 0;
        string? current = formatting?.FontNames is { } names && slot < names.Length &&
            names[slot] is { Kind: "uniform" } name ? name.Value : null;
        var (search, families) = CreateFontSearch(installed, "FontFamilySearch", "SystemFontFamilies");
        string[] recentFonts = preferences.ShowRecentFonts
            ? preferences.RecentFonts.Where(family => installed.Contains(family, StringComparer.OrdinalIgnoreCase))
                .Take(preferences.RecentFontCount).ToArray()
            : [];
        var recent = new ComboBox { PlaceholderText = "최근 사용 글꼴", HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = recentFonts };
        var sets = new ComboBox { PlaceholderText = "대표 글꼴", HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = fontSets.Select(set => set.Name).ToArray() };
        AutomationProperties.SetName(recent, "최근 사용 글꼴");
        AutomationProperties.SetAutomationId(recent, "RecentFontFamilies");
        AutomationProperties.SetName(sets, "대표 글꼴");
        AutomationProperties.SetAutomationId(sets, "ApplyFontSet");
        var shortcuts = new Grid { ColumnSpacing = 6 };
        foreach (var shortcut in new[] { recent, sets })
        {
            if (shortcut.Items.Count == 0) continue;
            Grid.SetColumn(shortcut, shortcuts.ColumnDefinitions.Count);
            shortcuts.ColumnDefinitions.Add(new ColumnDefinition());
            shortcuts.Children.Add(shortcut);
        }

        var panel = new StackPanel
        {
            Spacing = 8, Width = Math.Clamp(Root.XamlRoot.Size.Width - 48, 100, 292),
            Children = { search, families },
        };
        if (shortcuts.Children.Count > 0) panel.Children.Insert(0, shortcuts);
        families.MaxHeight = Math.Clamp(Root.XamlRoot.Size.Height - 175, 56, 192);
        AutomationProperties.SetName(panel, "글꼴");
        AutomationProperties.SetAutomationId(panel, "FontChooserPopup");
        var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var result = new TaskCompletionSource<FontChoice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        FontChoice? choice = null;
        void Choose(FontChoice value)
        {
            choice = value;
            flyout.Hide();
        }
        search.KeyDown += (_, args) =>
        {
            if (args.Key is not (VirtualKey.Enter or VirtualKey.Down) || families.Items.Count == 0) return;
            args.Handled = true;
            if (families.SelectedItem is not string) families.SelectedIndex = 0;
            if (args.Key == VirtualKey.Enter) Choose(new FontChoice(Family: (string)families.SelectedItem));
            else families.Focus(FocusState.Keyboard);
        };
        families.SelectedItem = installed.FirstOrDefault(name => string.Equals(name, current, StringComparison.OrdinalIgnoreCase));
        families.IsItemClickEnabled = true;
        families.ItemClick += (_, args) => Choose(new FontChoice(Family: (string)args.ClickedItem));
        families.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter || families.SelectedItem is not string family) return;
            args.Handled = true;
            Choose(new FontChoice(Family: family));
        };
        recent.SelectionChanged += (_, _) =>
        {
            if (recent.SelectedItem is string family) Choose(new FontChoice(Family: family));
        };
        sets.SelectionChanged += (_, _) =>
        {
            if (sets.SelectedIndex >= 0) Choose(new FontChoice(Set: fontSets[sets.SelectedIndex]));
        };
        flyout.Closed += (_, _) => result.TrySetResult(choice);
        flyout.ShowAt(ToolbarRows.Visibility == Visibility.Visible && FormattingFontButton.Visibility == Visibility.Visible
            ? FormattingFontButton : ToolbarFoldButton);
        return await result.Task;
    }

    private async Task<string?> ShowCharacterColorAsync(NativeFormattingValue<string?>? formatting, bool highlight)
    {
        Color initial = highlight ? Microsoft.UI.Colors.Yellow : Microsoft.UI.Colors.Black;
        if (formatting is { Kind: "uniform", Value: string value } && TryParseCharacterColor(value, out var current))
            initial = current;
        var picker = new ColorPicker
        {
            Color = initial, IsAlphaEnabled = false, IsHexInputVisible = false,
            IsMoreButtonVisible = false, IsColorChannelTextInputVisible = false,
        };
        AutomationProperties.SetAutomationId(picker, highlight ? "HighlightColorPicker" : "TextColorPicker");
        var hex = new TextBox
        {
            Header = "16진수 색상", Text = FormatCharacterColor(initial), MaxLength = 7,
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
        };
        AutomationProperties.SetAutomationId(hex, "HexTextBox");
        var palette = new Grid { RowSpacing = 4, ColumnSpacing = 4 };
        var custom = new Expander
        {
            Header = "사용자 지정 색", HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel { Spacing = 8, Children = { picker, hex } },
        };
        AutomationProperties.SetAutomationId(custom, "CustomCharacterColor");
        var panel = new StackPanel { Spacing = 10, Children = { palette, custom } };
        string title = highlight ? "형광펜" : "글자색";
        var flyout = new Flyout { Content = panel };
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? selected = null;
        bool completed = false;
        void Choose(string color)
        {
            if (completed) return;
            completed = true;
            selected = color;
            flyout.Hide();
        }

        (string Name, string Rgb)[] colors =
        [
            ("검정", "#000000"), ("회색", "#707070"), ("흰색", "#FFFFFF"), ("빨강", "#C00000"),
            ("주황", "#ED7D31"), ("노랑", "#FFFF00"), ("초록", "#008000"), ("파랑", "#0070C0"),
            ("남색", "#002060"), ("보라", "#7030A0"), ("분홍", "#FF66A3"), ("청록", "#008080"),
        ];
        const int columns = 6;
        for (int i = 0; i < columns; i++) palette.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int i = 0; i < colors.Length; i++)
        {
            int row = i / columns;
            if (i % columns == 0) palette.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var (name, rgb) = colors[i];
            TryParseCharacterColor(rgb, out Color swatch);
            var chip = new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(swatch), BorderThickness = new Thickness(1),
                BorderBrush = FormattingTextColorButton.Foreground,
            };
            var button = new Button { Content = chip, Width = 34, Height = 34, Padding = new Thickness(3) };
            AutomationProperties.SetName(button, name + " " + rgb);
            AutomationProperties.SetAutomationId(button, (highlight ? "HighlightSwatch" : "TextColorSwatch") + rgb[1..]);
            ToolTipService.SetToolTip(button, name);
            button.Click += (_, _) => Choose(rgb);
            Grid.SetColumn(button, i % columns);
            Grid.SetRow(button, row);
            palette.Children.Add(button);
        }
        if (highlight)
        {
            var none = new Button { Content = "색 없음" };
            none.Click += (_, _) => Choose(NoHighlightColor);
            panel.Children.Insert(1, none);
        }
        // A spectrum drag selects one document color on release and creates one undo step.
        // Leave keyboard users on the spectrum until they commit a color with Enter.
        bool pickerChanged = false;
        bool typedHex = false;
        bool updatingHex = false;
        picker.ColorChanged += (_, args) =>
        {
            pickerChanged = true;
            updatingHex = true;
            hex.Text = FormatCharacterColor(args.NewColor);
            updatingHex = false;
        };
        picker.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) =>
        {
            if (pickerChanged)
                DispatcherQueue.TryEnqueue(() => Choose(FormatCharacterColor(picker.Color)));
        }), true);
        picker.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            args.Handled = true;
            Choose(FormatCharacterColor(picker.Color));
        }), true);
        hex.TextChanged += (_, _) => { if (!updatingHex) typedHex = true; };
        hex.GotFocus += (_, _) => hex.SelectAll();
        hex.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            args.Handled = true;
            if (TryParseCharacterColor(hex.Text, out Color color))
                Choose(FormatCharacterColor(color));
        };
        bool cancel = false;
        hex.LostFocus += (_, _) =>
        {
            if (!typedHex || !TryParseCharacterColor(hex.Text, out Color color)) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!completed && !cancel && result.Task.IsCompleted == false) Choose(FormatCharacterColor(color));
            });
        };
        panel.PreviewKeyDown += (_, args) => { if (args.Key == VirtualKey.Escape) cancel = true; };
        flyout.Closed += (_, _) =>
        {
            if (!completed && !cancel && typedHex && TryParseCharacterColor(hex.Text, out Color color))
                selected = FormatCharacterColor(color);
            result.TrySetResult(selected);
        };
        flyout.ShowAt(ToolbarRows.Visibility == Visibility.Visible
            ? highlight ? FormattingHighlightButton : FormattingTextColorButton : ToolbarFoldButton);
        return await result.Task;
    }

    internal static bool TryParseCharacterColor(string text, out Color color)
    {
        ReadOnlySpan<char> digits = text.AsSpan().Trim();
        if (!digits.IsEmpty && digits[0] == '#')
            digits = digits[1..];

        if (digits.Length == 6 &&
            uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint rgb))
        {
            color = Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            return true;
        }
        color = default;
        return false;
    }

    internal static string FormatCharacterColor(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
}
