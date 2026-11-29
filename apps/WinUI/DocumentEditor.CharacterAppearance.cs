using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private const string NoHighlightColor = "#FFFFFF";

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
        if (!supported || !DocumentActionsAvailable || dragPointer is not null ||
            !TryGetFormattingSelection(!typingFormattingAvailable, out PageInfo? requested, out TextSelection? original))
            return;

        var context = new FormattingContext(requested.Target, requested.FontGeneration, original, selectedTableCells);
        int? language = SelectedFontLanguage;
        string? color = null;
        FontChoice? font = null;
        editorBusy = true;
        RefreshButtons();
        try
        {
            NativeSelectionFormatting? current = await worker.GetSelectionFormattingAsync(requested.Target,
                requested.FontGeneration, original, CancellationToken.None, CurrentCellFormatTarget);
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
            editorBusy = false;
            RefreshButtons();
        }

        if (font is null && color is null)
        {
            RestorePageEditFocus();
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
        }, context);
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
        var recent = new ComboBox { PlaceholderText = "최근 사용 글꼴", MaxWidth = 180, ItemsSource = recentFonts };
        var sets = new ComboBox { PlaceholderText = "대표 글꼴", MaxWidth = 180, ItemsSource = fontSets.Select(set => set.Name).ToArray() };
        AutomationProperties.SetName(recent, "최근 사용 글꼴");
        AutomationProperties.SetAutomationId(recent, "RecentFontFamilies");
        AutomationProperties.SetName(sets, "대표 글꼴");
        AutomationProperties.SetAutomationId(sets, "ApplyFontSet");
        var shortcuts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (recentFonts.Length > 0)
            shortcuts.Children.Add(recent);
        if (fontSets.Length > 0)
            shortcuts.Children.Add(sets);

        var preview = new TextBlock { FontSize = 20, Text = "한글 Aa 123" };
        var panel = new StackPanel { Spacing = 10, Children = { search, families, preview } };
        if (shortcuts.Children.Count > 0)
            panel.Children.Insert(0, shortcuts);
        var dialog = new ContentDialog
        {
            Title = "글꼴", XamlRoot = Root.XamlRoot, Content = panel,
            PrimaryButtonText = "적용", CloseButtonText = "취소", IsPrimaryButtonEnabled = false,
        };
        FontChoice? choice = null;
        void UpdatePreview()
        {
            var set = sets.SelectedIndex >= 0 ? fontSets[sets.SelectedIndex] : null;
            var family = recent.SelectedItem as string ?? families.SelectedItem as string;
            choice = set is not null ? new FontChoice(Set: set) : family is not null ? new FontChoice(Family: family) : null;
            if ((set?.Families[0] ?? family) is { } previewFamily)
                preview.FontFamily = new FontFamily(previewFamily);
            else
                preview.ClearValue(TextBlock.FontFamilyProperty);
            dialog.IsPrimaryButtonEnabled = choice is not null;
        }
        families.SelectionChanged += (_, _) =>
        {
            if (families.SelectedIndex >= 0)
            {
                recent.SelectedIndex = -1;
                sets.SelectedIndex = -1;
            }
            UpdatePreview();
        };
        recent.SelectionChanged += (_, _) =>
        {
            if (recent.SelectedIndex >= 0)
            {
                families.SelectedIndex = -1;
                sets.SelectedIndex = -1;
            }
            UpdatePreview();
        };
        sets.SelectionChanged += (_, _) =>
        {
            if (sets.SelectedIndex >= 0)
            {
                families.SelectedIndex = -1;
                recent.SelectedIndex = -1;
            }
            UpdatePreview();
        };
        families.SelectedItem = installed.FirstOrDefault(name => string.Equals(name, current, StringComparison.OrdinalIgnoreCase));
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? choice : null;
    }

    private async Task<string?> ShowCharacterColorAsync(NativeFormattingValue<string?>? formatting, bool highlight)
    {
        string? current = formatting is { Kind: "uniform", Value: string value } ? value : null;
        uint rgb = highlight ? 0xFFFF00u : 0;
        if (current is { Length: 7 } && current[0] == '#')
            uint.TryParse(current.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rgb);
        var picker = new ColorPicker
        {
            Color = Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb),
            IsAlphaEnabled = false, IsHexInputVisible = false,
            IsMoreButtonVisible = false, IsColorChannelTextInputVisible = false,
        };
        AutomationProperties.SetAutomationId(picker, highlight ? "HighlightColorPicker" : "TextColorPicker");
        var hex = new TextBox
        {
            Header = "16진수 색상", Text = FormatCharacterColor(picker.Color), MaxLength = 7,
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
        };
        AutomationProperties.SetAutomationId(hex, "HexTextBox");
        var panel = new StackPanel { Spacing = 8, Children = { picker, hex } };
        var dialog = new ContentDialog
        {
            Title = highlight ? "형광펜" : "글자색", XamlRoot = Root.XamlRoot, Content = panel,
            PrimaryButtonText = "적용", SecondaryButtonText = highlight ? "색 없음" : "", CloseButtonText = "취소",
        };
        picker.ColorChanged += (_, args) =>
        {
            if (!TryParseCharacterColor(hex.Text, out Color typed) || typed != args.NewColor)
                hex.Text = FormatCharacterColor(args.NewColor);
        };
        hex.TextChanged += (_, _) =>
        {
            bool valid = TryParseCharacterColor(hex.Text, out Color typed);
            dialog.IsPrimaryButtonEnabled = valid;
            if (valid && picker.Color != typed)
                picker.Color = typed;
        };

        string? selected = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            // Read the current text even when Apply is clicked while this field has focus.
            if (TryParseCharacterColor(hex.Text, out Color typed))
                selected = FormatCharacterColor(typed);
            else
                args.Cancel = true;
        };
        ContentDialogResult result = await dialog.ShowAsync();
        if (highlight && result == ContentDialogResult.Secondary)
            return NoHighlightColor;
        if (result != ContentDialogResult.Primary)
            return null;
        return highlight && string.Equals(current, selected, StringComparison.OrdinalIgnoreCase)
            ? NoHighlightColor : selected;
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
