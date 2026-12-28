using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

/// <summary>구역 설정과 각주·미주 모양.</summary>
public sealed partial class DocumentEditor
{
    private MenuFlyoutItem[] sectionItems = [];

    private void AddSectionMenu()
    {
        sectionItems =
        [
            StoryMenuItem("구역 설정…", "SectionSettings", EditSectionSettingsAsync),
            StoryMenuItem("각주 모양…", "FootnoteShape", () => EditNoteShapeAsync(endnote: false)),
            StoryMenuItem("미주 모양…", "EndnoteShape", () => EditNoteShapeAsync(endnote: true)),
        ];
        InsertAfter(PageMenu.Items, PageSetupMenuItem, sectionItems);
        PageMenu.Visibility = Visibility.Visible;
    }

    private void RefreshSectionMenu(bool available)
    {
        foreach (MenuFlyoutItem item in sectionItems)
            item.IsEnabled = available;
    }

    /// <summary>커서가 있는 구역. 편집하지 않을 때는 보고 있는 쪽의 구역이다.</summary>
    private uint CurrentSection(PageInfo current) =>
        directEditing && editorInfo is { Selection.Focus: { } focus } ? focus.Section : current.Section ?? 0;

    private static RadioButtons SectionScope(string id)
    {
        var scope = new RadioButtons { Header = "적용 범위", MaxColumns = 2, Items = { "현재 구역", "문서 전체" }, SelectedIndex = 0 };
        AutomationProperties.SetAutomationId(scope, id);
        return scope;
    }

    private async Task EditSectionSettingsAsync()
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || page is not { } current)
            return;
        DocumentTarget target = current.Target;
        uint section = CurrentSection(current);
        if (await TryReadAsync(async () => await worker.GetSectionSettingsAsync(target, section, CancellationToken.None)) is not { } values)
        {
            StatusText.Text = "구역 설정을 읽을 수 없습니다.";
            return;
        }
        if (await RunReferenceDialogAsync(root => ShowSectionDialogAsync(root, new PropertyDraft(values), section)) is { } action)
            await ApplyToolEditAsync(target, live => worker.EditSectionAsync(live, action, CancellationToken.None));
    }

    private static async Task<object?> ShowSectionDialogAsync(XamlRoot root, PropertyDraft draft, uint section)
    {
        // 엔진은 직접 정한 쪽 번호와 이어서·홀수·짝수를 따로 지닌다.
        int page = draft.Number("pageNum"), type = draft.Number("pageNumType");
        ComboBox start = ToolChoice("시작 쪽 번호", "SectionPageStart", ["앞 구역에 이어서", "홀수 쪽", "짝수 쪽", "직접 정하기"], page > 0 ? 3 : Math.Clamp(type, 0, 2));
        NumberBox number = ToolNumberBox("쪽 번호", "SectionPageNumber", Math.Max(1, page), 1, 65535);
        NumberBox picture = ToolNumberBox("그림 시작 번호", "SectionPictureNumber", draft.Number("pictureNum"), 0, 65535);
        NumberBox table = ToolNumberBox("표 시작 번호", "SectionTableNumber", draft.Number("tableNum"), 0, 65535);
        NumberBox equation = ToolNumberBox("수식 시작 번호", "SectionEquationNumber", draft.Number("equationNum"), 0, 65535);
        NumberBox gap = ToolNumberBox("단 사이 간격 (mm)", "SectionColumnSpacing", Millimeters(draft.Number("columnSpacing")), 0, 100, 0.5);
        NumberBox tab = ToolNumberBox("기본 탭 간격 (mm)", "SectionTabSpacing", Millimeters(draft.Number("defaultTabSpacing")), 0, 1000, 0.5);
        (string Label, string[] Keys)[] hidden =
        [
            ("첫 쪽에만 머리말 감추기", ["hideHeader"]), ("첫 쪽에만 꼬리말 감추기", ["hideFooter"]),
            ("첫 쪽에만 바탕쪽 감추기", ["hideMasterPage"]), ("첫 쪽에만 테두리 감추기", ["hideBorder"]),
            ("첫 쪽에만 배경 감추기", ["hideFill"]), ("빈 줄 감추기", ["hideEmptyLine"]),
        ];
        CheckBox[] checks = [.. hidden.Select(item => ToolCheck(item.Label, "Section-" + item.Keys[0], draft.Flag(item.Keys[0])))];
        RadioButtons scope = SectionScope("SectionScope");
        var fields = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                TwoColumns(start, number, picture, table, equation, gap, tab),
                new TextBlock { Text = "개체 시작 번호가 0이면 앞 구역에 이어서 매깁니다.", TextWrapping = TextWrapping.Wrap },
            },
        };
        var toggles = new StackPanel();
        foreach (CheckBox check in checks)
            toggles.Children.Add(check);
        fields.Children.Add(toggles);
        fields.Children.Add(scope);
        ContentDialog dialog = PropertyDialog(root, "구역 설정", fields);
        void Refresh()
        {
            number.IsEnabled = start.SelectedIndex == 3;
            dialog.IsPrimaryButtonEnabled = IsNumber(picture, table, equation, gap, tab) && (start.SelectedIndex != 3 || IsNumber(number));
        }
        start.SelectionChanged += (_, _) => Refresh();
        foreach (NumberBox box in new[] { number, picture, table, equation, gap, tab })
            box.ValueChanged += (_, _) => Refresh();
        Refresh();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return null;
        draft.Set("pageNum", start.SelectedIndex == 3 ? (int)number.Value : 0);
        draft.Set("pageNumType", start.SelectedIndex is 1 or 2 ? start.SelectedIndex : 0);
        draft.Set("pictureNum", (int)picture.Value);
        draft.Set("tableNum", (int)table.Value);
        draft.Set("equationNum", (int)equation.Value);
        draft.SetLength("columnSpacing", gap.Value);
        draft.SetLength("defaultTabSpacing", tab.Value);
        for (int at = 0; at < checks.Length; at++)
            draft.Set(hidden[at].Keys[0], checks[at].IsChecked == true);
        return draft.Changes.Count == 0 ? null
            : new { kind = "setSection", section = scope.SelectedIndex == 0 ? section : (uint?)null, properties = draft.Changes };
    }

    private async Task EditNoteShapeAsync(bool endnote)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || page is not { } current)
            return;
        DocumentTarget target = current.Target;
        uint section = CurrentSection(current);
        if (await TryReadAsync(async () => await worker.GetNoteShapeAsync(target, section, endnote, CancellationToken.None)) is not { } values)
        {
            StatusText.Text = endnote ? "미주 모양을 읽을 수 없습니다." : "각주 모양을 읽을 수 없습니다.";
            return;
        }
        if (await RunReferenceDialogAsync(root => ShowNoteShapeDialogAsync(root, new PropertyDraft(values), section, endnote)) is { } action)
            await ApplyToolEditAsync(target, live => worker.EditSectionAsync(live, action, CancellationToken.None));
    }

    private static readonly (string Label, string Value)[] NoteNumberFormats =
    [
        ("1, 2, 3", "digit"), ("①, ②, ③", "circledDigit"), ("I, II, III", "upperRoman"), ("i, ii, iii", "lowerRoman"),
        ("A, B, C", "upperAlpha"), ("a, b, c", "lowerAlpha"), ("Ⓐ, Ⓑ, Ⓒ", "circledUpperAlpha"), ("ⓐ, ⓑ, ⓒ", "circledLowerAlpha"),
        ("가, 나, 다", "hangulSyllable"), ("㉮, ㉯, ㉰", "circledHangulSyllable"), ("ㄱ, ㄴ, ㄷ", "hangulJamo"), ("㉠, ㉡, ㉢", "circledHangulJamo"),
        ("일, 이, 삼", "hangulDigit"), ("一, 二, 三", "hanjaDigit"), ("㊀, ㊁, ㊂", "circledHanjaDigit"), ("갑, 을, 병", "hanjaGapEul"),
        ("甲, 乙, 丙", "hanjaGapEulHanja"), ("*, †, ‡, § 되풀이", "fourSymbol"), ("직접 정한 문자", "userChar"),
    ];

    private static async Task<object?> ShowNoteShapeDialogAsync(XamlRoot root, PropertyDraft draft, uint section, bool endnote)
    {
        static int Find((string Label, string Value)[] choices, string value) => Array.FindIndex(choices, item => item.Value == value);
        ComboBox format = ToolChoice("번호 모양", "NoteNumberFormat", NoteNumberFormats.Select(item => item.Label), Find(NoteNumberFormats, draft.Text("numberFormat")));
        TextBox custom = ToolText("직접 정한 문자", "NoteUserChar", draft.Text("userChar"), 1);
        TextBox prefix = ToolText("앞 장식 문자", "NotePrefix", draft.Text("prefixChar"), 1);
        TextBox suffix = ToolText("뒤 장식 문자", "NoteSuffix", draft.Text("suffixChar"), 1);
        (string Label, string Value)[] numberings = endnote
            ? [("앞 구역에 이어서", "continue"), ("현재 구역부터 새로 시작", "restartSection")]
            : [("앞 구역에 이어서", "continue"), ("현재 구역부터 새로 시작", "restartSection"), ("쪽마다 새로 시작", "restartPage")];
        ComboBox numbering = ToolChoice("번호 매기기", "NoteNumbering", numberings.Select(item => item.Label), Find(numberings, draft.Text("numbering")));
        NumberBox start = ToolNumberBox("시작 번호", "NoteStartNumber", draft.Number("startNumber"), 1, 65535);
        (string Label, string Value)[] places = endnote
            ? [("문서의 끝", "documentEnd"), ("구역의 끝", "sectionEnd")]
            : [("각 단의 아래", "eachColumn"), ("단을 합쳐 쪽 아래", "mergedColumn"), ("가장 오른쪽 단의 아래", "rightColumn")];
        ComboBox place = ToolChoice(endnote ? "미주 위치" : "각주 위치", "NotePlacement", places.Select(item => item.Label), Find(places, draft.Text("placement")));
        CheckBox separator = ToolCheck("구분선 넣기", "NoteSeparator", draft.Flag("separatorEnabled"));
        NumberBox length = ToolNumberBox("구분선 길이 (mm)", "NoteSeparatorLength", Millimeters(draft.Number("separatorLength")), 0, 300, 0.5);
        ComboBox line = ToolChoice("구분선 종류", "NoteSeparatorType", LineTypeChoices.Select(item => item.Label),
            Array.FindIndex(LineTypeChoices, item => item.Code == draft.Number("separatorLineType")));
        ComboBox thickness = ToolChoice("구분선 굵기 (mm)", "NoteSeparatorWidth", LineWidthLabels, Math.Clamp(draft.Number("separatorLineWidth"), 0, LineWidthLabels.Length - 1));
        (UIElement Field, Func<string> Value) color = ToolColor("구분선 색", "NoteSeparatorColor", draft.Text("separatorColor"));
        NumberBox above = ToolNumberBox("구분선 위 여백 (mm)", "NoteMarginTop", Millimeters(draft.Number("separatorMarginTop")), 0, 100, 0.5);
        NumberBox below = ToolNumberBox("구분선 아래 여백 (mm)", "NoteMarginBottom", Millimeters(draft.Number("separatorMarginBottom")), 0, 100, 0.5);
        NumberBox between = ToolNumberBox(endnote ? "미주 사이 여백 (mm)" : "각주 사이 여백 (mm)", "NoteSpacing", Millimeters(draft.Number("noteSpacing")), 0, 100, 0.5);
        CheckBox small = ToolCheck("주석 안 번호를 작게 위로 올리기", "NoteSuperscript", draft.Flag("numberCodeSuperscript"));
        CheckBox inline = ToolCheck("본문 바로 아래에 이어서 놓기", "NoteInline", draft.Flag("printInlineAfterText"));
        inline.Visibility = endnote ? Visibility.Collapsed : Visibility.Visible;
        RadioButtons scope = SectionScope("NoteScope");
        ContentDialog dialog = PropertyDialog(root, endnote ? "미주 모양" : "각주 모양", new StackPanel
        {
            Spacing = 12,
            Children =
            {
                TwoColumns(format, custom, prefix, suffix, numbering, start, place), small, inline, separator,
                TwoColumns(length, line, thickness, (FrameworkElement)color.Field, above, below, between), scope,
            },
        });
        void Refresh()
        {
            custom.IsEnabled = format.SelectedIndex >= 0 && NoteNumberFormats[format.SelectedIndex].Value == "userChar";
            start.IsEnabled = numbering.SelectedIndex == 1;
            length.IsEnabled = line.IsEnabled = thickness.IsEnabled = separator.IsChecked == true;
            dialog.IsPrimaryButtonEnabled = IsNumber(start, length, above, below, between) && (!custom.IsEnabled || custom.Text.Length == 1);
        }
        format.SelectionChanged += (_, _) => Refresh();
        numbering.SelectionChanged += (_, _) => Refresh();
        custom.TextChanged += (_, _) => Refresh();
        separator.Click += (_, _) =>
        {
            // 길이가 0인 구분선은 보이지 않으므로 처음 켤 때 한컴 기본 길이를 채운다.
            if (separator.IsChecked == true && length.Value == 0)
                length.Value = 50;
            Refresh();
        };
        foreach (NumberBox box in new[] { start, length, above, below, between })
            box.ValueChanged += (_, _) => Refresh();
        Refresh();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return null;
        if (format.SelectedIndex >= 0)
            draft.Set("numberFormat", NoteNumberFormats[format.SelectedIndex].Value);
        if (custom.IsEnabled)
            draft.Set("userChar", custom.Text);
        draft.Set("prefixChar", prefix.Text);
        draft.Set("suffixChar", suffix.Text);
        if (numbering.SelectedIndex >= 0)
            draft.Set("numbering", numberings[numbering.SelectedIndex].Value);
        if (start.IsEnabled)
            draft.Set("startNumber", (int)start.Value);
        if (place.SelectedIndex >= 0)
            draft.Set("placement", places[place.SelectedIndex].Value);
        draft.Set("separatorEnabled", separator.IsChecked == true);
        draft.SetLength("separatorLength", length.Value);
        if (line.SelectedIndex >= 0)
            draft.Set("separatorLineType", LineTypeChoices[line.SelectedIndex].Code);
        draft.Set("separatorLineWidth", thickness.SelectedIndex);
        draft.Set("separatorColor", color.Value());
        draft.SetLength("separatorMarginTop", above.Value);
        draft.SetLength("separatorMarginBottom", below.Value);
        draft.SetLength("noteSpacing", between.Value);
        draft.Set("numberCodeSuperscript", small.IsChecked == true);
        if (!endnote)
            draft.Set("printInlineAfterText", inline.IsChecked == true);
        return draft.Changes.Count == 0 ? null
            : new { kind = "setNoteShape", section = scope.SelectedIndex == 0 ? section : (uint?)null, endnote, properties = draft.Changes };
    }

    private static ContentDialog PropertyDialog(XamlRoot root, string title, UIElement fields)
    {
        ContentDialog dialog = CreateReferenceDialog(root, title, new ScrollViewer
        {
            MaxHeight = 560, MinWidth = 420, Padding = new Thickness(0, 0, 12, 0), Content = fields,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        }, "적용");
        dialog.Resources["ContentDialogMaxWidth"] = 640d;
        return dialog;
    }

    private static Grid TwoColumns(params FrameworkElement[] fields)
    {
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 12, ColumnDefinitions = { new(), new() } };
        for (int at = 0; at < fields.Length; at++)
        {
            if (at % 2 == 0)
                grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(fields[at], at / 2);
            Grid.SetColumn(fields[at], at % 2);
            grid.Children.Add(fields[at]);
        }
        return grid;
    }
}
