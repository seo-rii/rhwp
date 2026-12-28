using System.Buffers;
using System.Globalization;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

internal sealed class SymbolPicker
{
    private static readonly (string Name, string Symbols)[] Categories =
    [
        ("자주 쓰는 문자", "※·…―§¶†‡©®™℃℉₩€¥°±×÷≠≤≥①②③④⑤㉠㉡㉢○●□■△▲☆★✓→"),
        ("한글 자모", "ㄱㄲㄳㄴㄵㄶㄷㄸㄹㄺㄻㄼㄽㄾㄿㅀㅁㅂㅃㅄㅅㅆㅇㅈㅉㅊㅋㅌㅍㅎㅏㅐㅑㅒㅓㅔㅕㅖㅗㅘㅙㅚㅛㅜㅝㅞㅟㅠㅡㅢㅣㆍㆎ"),
        ("문장 부호", "‘’“”「」『』〈〉《》〔〕【】〖〗〘〙·…‥―—–«»、。※§¶†‡"),
        ("숫자와 단위", "①②③④⑤⑥⑦⑧⑨⑩⑪⑫⑬⑭⑮㉠㉡㉢㉣㉤㉥㉦㉧㉨㉩ⓐⓑⓒⓓ㏂㏘℃℉㎜㎝㎞㎡㎥㎎㎏㎖ℓ‰₩€¥¢£"),
        ("수학", "±∓×÷∗·∕⁄≠≈≡≃≤≥≪≫∝∞√∛∑∏∫∬∮∂∆∇∠⊥∥∈∉∋∅∪∩⊂⊆⊃⊇∀∃¬∧∨⇒⇔αβγδεζηθλμπρσφψωΓΔΘΛΠΣΦΨΩ"),
        ("화살표와 도형", "←↑→↓↔↕↖↗↘↙↩↪⇒⇐⇔⇧⇨○●◎◉□■◇◆△▲▽▼☆★♡♥♠♣♧♢✓✔☐☑☒"),
    ];

    private readonly ComboBox category = new() { Header = "문자 범위", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox search = new() { Header = "문자 검색", PlaceholderText = "문자 또는 U+ 코드", MaxLength = 16 };
    private readonly GridView symbols = new() { Height = 208, SelectionMode = ListViewSelectionMode.Single };
    private readonly TextBlock preview = new() { MinHeight = 34, FontSize = 22 };
    private readonly ContentDialog dialog;

    internal SymbolPicker(XamlRoot root)
    {
        foreach (var group in Categories)
            category.Items.Add(group.Name);
        category.SelectedIndex = 0;

        AutomationProperties.SetAutomationId(category, "SymbolCategory");
        AutomationProperties.SetAutomationId(search, "SymbolSearch");
        AutomationProperties.SetAutomationId(symbols, "SymbolResults");
        AutomationProperties.SetName(symbols, "문자 목록");
        AutomationProperties.SetAutomationId(preview, "SymbolPreview");
        AutomationProperties.SetLiveSetting(preview, AutomationLiveSetting.Polite);
        dialog = new ContentDialog
        {
            Title = "문자표", XamlRoot = root,
            Content = new StackPanel { Spacing = 10, Children = { search, category, symbols, preview } },
            PrimaryButtonText = "삽입", CloseButtonText = "취소", DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        AutomationProperties.SetAutomationId(dialog, "SymbolPicker");
        dialog.Opened += (_, _) => search.Focus(FocusState.Programmatic);
        category.SelectionChanged += (_, _) =>
        {
            if (search.Text.Length != 0)
                search.Text = "";
            else
                RefreshResults();
        };
        search.TextChanged += (_, _) => RefreshResults();
        symbols.SelectionChanged += (_, _) => RefreshPreview();
        RefreshResults();
    }

    internal async Task<string?> ShowAsync() => await dialog.ShowAsync() == ContentDialogResult.Primary &&
        SelectedSymbol is Rune selected ? selected.ToString() : null;

    private Rune? SelectedSymbol => symbols.SelectedItem is GridViewItem { Tag: Rune rune } ? rune : null;

    private void RefreshResults()
    {
        symbols.Items.Clear();
        string query = search.Text.Trim();
        if (query.Length != 0)
        {
            if (FindSymbol(query) is Rune match)
            {
                AddSymbol(match);
                symbols.SelectedIndex = 0;
            }
        }
        else if (category.SelectedIndex >= 0)
        {
            foreach (Rune rune in Categories[category.SelectedIndex].Symbols.EnumerateRunes())
                AddSymbol(rune);
        }
        RefreshPreview();
    }

    private void AddSymbol(Rune rune)
    {
        string display = Display(rune);
        string code = Code(rune);
        var item = new GridViewItem
        {
            Tag = rune, MinWidth = 42, MinHeight = 40, Padding = new Thickness(4),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Content = new TextBlock { Text = display, FontSize = 20 },
        };
        AutomationProperties.SetName(item, $"{display} {code}");
        AutomationProperties.SetAutomationId(item, $"Symbol{rune.Value:X4}");
        ToolTipService.SetToolTip(item, code);
        symbols.Items.Add(item);
    }

    private void RefreshPreview()
    {
        Rune? selected = SelectedSymbol;
        dialog.IsPrimaryButtonEnabled = selected is not null;
        preview.Text = selected is Rune rune ? $"{Display(rune)}   {Code(rune)}" :
            symbols.Items.Count == 0 ? "일치하는 문자가 없습니다." : "";
    }

    private static Rune? FindSymbol(string query)
    {
        ReadOnlySpan<char> digits = query.AsSpan();
        bool hasPrefix = digits.StartsWith("U+", StringComparison.OrdinalIgnoreCase) ||
            digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (hasPrefix)
            digits = digits[2..].Trim();

        Rune match;
        if (hasPrefix || digits.Length is >= 4 and <= 6)
        {
            if (digits.Length is < 1 or > 6 ||
                !int.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int codepoint) ||
                !Rune.TryCreate(codepoint, out match))
                return null;
        }
        else if (Rune.DecodeFromUtf16(digits, out match, out int consumed) != OperationStatus.Done || consumed != digits.Length)
        {
            return null;
        }

        return Rune.GetUnicodeCategory(match) is UnicodeCategory.Control or UnicodeCategory.Format or
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.OtherNotAssigned
            ? null : match;
    }

    private static string Code(Rune rune) => $"U+{rune.Value:X4}";

    private static string Display(Rune rune) => Rune.GetUnicodeCategory(rune) switch
    {
        UnicodeCategory.SpaceSeparator => "공백",
        UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark =>
            "◌" + rune,
        _ => rune.ToString(),
    };
}
