using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Globalization;
using System.Text.Json.Nodes;
using Windows.UI;
using Colors = Microsoft.UI.Colors;

namespace Rhwp.WinUI;

internal sealed class TextShapeDialog
{
    private readonly FrameworkElement owner;
    private readonly JsonObject values;
    private readonly bool paragraph;
    private readonly ContentDialog dialog;
    private readonly StackPanel sections = new() { Spacing = 12 };
    private readonly StackPanel fields = new() { Spacing = 12 };
    private readonly ComboBox navigation = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ScrollViewer scroll;
    private readonly List<(string Name, StackPanel Panel)> pages = [];
    private readonly JsonObject changes = [];
    private readonly List<Func<bool>> validate = [];
    private Action? completeChoices;
    private Action? clearLanguageDraft;
    private Action? changed;
    private static readonly string[] DecorationLines = ["실선", "긴 점선", "점선", "일점쇄선", "이점쇄선", "긴 파선",
        "원형 점선", "이중선", "가는 선 + 굵은 선", "굵은 선 + 가는 선", "삼중선"];
    private static readonly string[] BorderLines = ["없음", "실선", "파선", "점선", "일점쇄선", "이점쇄선", "긴 파선",
        "원형 점선", "이중선", "가는 선 + 굵은 선", "굵은 선 + 가는 선", "삼중선", "물결선", "이중 물결선",
        "굵은 입체선", "가는 입체선", "입체선"];
    private static readonly string[] Widths = ["0.1", "0.12", "0.15", "0.2", "0.25", "0.3", "0.4", "0.5",
        "0.6", "0.7", "1", "1.5", "2", "3", "4", "5"];

    public TextShapeDialog(FrameworkElement owner, JsonObject values, bool paragraph, bool editable,
        bool languages, Func<Task<string[]>>? loadFonts)
    {
        this.owner = owner;
        this.values = values;
        this.paragraph = paragraph;
        scroll = new() { Content = new ContentControl { Content = fields, IsEnabled = editable,
            HorizontalContentAlignment = HorizontalAlignment.Stretch }, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        dialog = new() { XamlRoot = owner.XamlRoot, RequestedTheme = owner.ActualTheme,
            Title = paragraph ? "문단 모양" : "글자 모양", Content = sections,
            CloseButtonText = "닫기" };
        AutomationProperties.SetAutomationId(dialog, paragraph ? "ParagraphShapeDialog" : "CharacterShapeDialog");
        AutomationProperties.SetName(navigation, "설정 영역");
        AutomationProperties.SetAutomationId(navigation, "TextShapeSections");
        sections.Children.Add(navigation);
        sections.Children.Add(scroll);
        if (paragraph) ParagraphPages();
        else { CharacterPages(); LanguagePage(loadFonts); }
        AppearancePage();
        foreach ((string name, _) in pages) navigation.Items.Add(name);
        navigation.SelectionChanged += (_, _) =>
        {
            if (navigation.SelectedIndex < 0) return;
            fields.Children.Clear();
            fields.Children.Add(pages[navigation.SelectedIndex].Panel);
            scroll.ChangeView(null, 0, null, true);
        };
        navigation.SelectedIndex = languages && !paragraph ? pages.FindIndex(p => p.Name == "언어별 글꼴 · 장평") : 0;
    }

    public JsonObject? TakeChanges()
    {
        if (validate.Any(commit => !commit())) return null;
        completeChoices?.Invoke();
        if (changes.Count == 0) return null;
        var patch = changes.DeepClone().AsObject();
        TextShapePatch.Advance(values, patch);
        changes.Clear();
        clearLanguageDraft?.Invoke();
        return patch;
    }

    public void Close() => dialog.Hide();

    public async Task ShowAsync(Func<Task> apply)
    {
        var inputs = new LivePropertyInputs(owner, apply);
        foreach (var (_, panel) in pages) inputs.Watch(panel);
        changed = inputs.Changed;
        XamlRoot root = owner.XamlRoot;
        void Fit(XamlRoot _, XamlRootChangedEventArgs __) => FitToWindow();
        void FitToWindow()
        {
            sections.Width = Math.Max(1, Math.Min(440, root.Size.Width - 104));
            // Keep the category and action buttons accessible as the host window is resized.
            scroll.MaxHeight = Math.Max(1, root.Size.Height - 260);
        }
        FitToWindow();
        root.Changed += Fit;
        try { await dialog.ShowAsync(); }
        finally { root.Changed -= Fit; await inputs.FinishAsync(); changed = null; }
    }

    private StackPanel Page(string name)
    {
        var panel = new StackPanel { Spacing = 10 };
        pages.Add((name, panel));
        return panel;
    }

    private JsonNode? Initial(string path)
    {
        string[] keys = path.Split('.');
        JsonNode? value = values[keys[0]];
        if (keys.Length == 1) return value;
        return value is JsonArray a && int.TryParse(keys[1], out int index) ? a[index] : (value as JsonObject)?[keys[1]];
    }

    private void Put(string path, JsonNode? value)
    {
        string[] keys = path.Split('.');
        bool unchanged = JsonNode.DeepEquals(Initial(path), value);
        if (keys.Length == 1)
        {
            if (unchanged) changes.Remove(path);
            else changes[path] = value;
        }
        else if (int.TryParse(keys[1], out int index))
        {
            var members = changes[keys[0]] as JsonArray ?? new JsonArray(null, null, null, null);
            members[index] = unchanged ? null : value;
            if (members.All(entry => entry is null)) changes.Remove(keys[0]);
            else if (members.Parent is null) changes[keys[0]] = members;
        }
        else
        {
            var members = changes[keys[0]] as JsonObject ?? new JsonObject();
            if (unchanged) members.Remove(keys[1]); else members[keys[1]] = value;
            if (members.Count == 0) changes.Remove(keys[0]);
            else if (members.Parent is null) changes[keys[0]] = members;
        }
    }

    private static void Identify(FrameworkElement control, string key, string name)
    {
        AutomationProperties.SetName(control, name);
        AutomationProperties.SetAutomationId(control, "TextShape_" + key.Replace('.', '_'));
    }

    private ComboBox Choice(StackPanel panel, string key, string label, string[] names, string[]? tokens = null)
    {
        var choice = new ComboBox { Header = label, PlaceholderText = "혼합", HorizontalAlignment = HorizontalAlignment.Stretch };
        Identify(choice, key, label);
        foreach (string name in names) choice.Items.Add(name);
        JsonNode? original = Initial(key);
        int index = original is null ? -1 : tokens is null ? original.GetValue<int>() : Array.IndexOf(tokens, original.GetValue<string>());
        choice.SelectedIndex = index >= 0 && index < names.Length ? index : -1;
        choice.SelectionChanged += (_, _) =>
        {
            int i = choice.SelectedIndex;
            if (i >= 0) Put(key, tokens is null ? JsonValue.Create(i) : JsonValue.Create(tokens[i]));
        };
        panel.Children.Add(choice);
        return choice;
    }

    private NumberBox Number(StackPanel panel, string key, string label, double units = 1, double min = -10000,
        double max = 10000, Func<double>? readUnits = null)
    {
        var box = new NumberBox { Header = label, Minimum = min, Maximum = max, PlaceholderText = "혼합",
            SmallChange = units > 1 ? 0.1 : 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        Identify(box, key, label);
        double scale() => readUnits?.Invoke() ?? units;
        if (Initial(key) is { } value) box.Value = value.GetValue<double>() / scale();
        string originalText = box.Text;
        bool touched = false;
        box.ValueChanged += (_, _) => touched = true;
        // Read the final textbox edit without rounding an untouched document value.

        bool Commit()
        {
            if (!touched && (box.FocusState == FocusState.Unfocused || box.Text == originalText)) return true;
            if (string.IsNullOrWhiteSpace(box.Text)) { Put(key, Initial(key)?.DeepClone()); return true; }
            if (!double.TryParse(box.Text, NumberStyles.Float | NumberStyles.AllowThousands,
                CultureInfo.CurrentCulture, out double input) || !double.IsFinite(input) || input < box.Minimum || input > box.Maximum)
            { box.Focus(FocusState.Programmatic); return false; }
            Put(key, JsonValue.Create(checked((int)Math.Round(input * scale(), MidpointRounding.AwayFromZero))));
            touched = false;
            return true;
        }
        validate.Add(Commit);
        panel.Children.Add(box);
        return box;
    }

    private void Flag(StackPanel panel, string key, string label)
    {
        bool? first = Initial(key)?.GetValue<bool>();
        var box = new CheckBox { Content = label, IsThreeState = first is null, IsChecked = first };
        Identify(box, key, label);
        box.Checked += (_, _) => Put(key, JsonValue.Create(true));
        box.Unchecked += (_, _) => Put(key, JsonValue.Create(false));
        box.Indeterminate += (_, _) => Put(key, null);
        panel.Children.Add(box);
    }

    private void Colour(StackPanel panel, string key, string label)
    {
        string? original = Initial(key)?.GetValue<string>();
        Color initial = Colors.Black;
        if (original is { Length: 7 } && uint.TryParse(original.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
            initial = Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        var picker = new ColorPicker { Color = initial, IsAlphaEnabled = false, IsHexInputVisible = true,
            IsMoreButtonVisible = false, IsColorChannelTextInputVisible = false };
        var swatch = new Border { CornerRadius = new CornerRadius(2), Width = 16, Height = 16,
            Background = original is null ? null : new SolidColorBrush(initial) };
        var hex = new TextBlock { Text = original ?? "혼합" };
        var flyout = new Flyout { Content = picker };
        var button = new DropDownButton { Flyout = flyout, HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel { Spacing = 8, Orientation = Orientation.Horizontal,
                Children = { new TextBlock { Text = label }, swatch, hex } } };
        Identify(button, key, label);
        PropertyColourPicker.Connect(flyout, picker, color =>
        {
            hex.Text = DocumentEditor.FormatCharacterColor(color);
            swatch.Background = new SolidColorBrush(color);
            Put(key, JsonValue.Create(hex.Text));
            changed?.Invoke();
        }, () => hex.Text == "혼합");
        panel.Children.Add(button);
    }

    private void ParagraphPages()
    {
        var basic = Page("기본");
        Choice(basic, "alignment", "정렬", ["양쪽", "왼쪽", "오른쪽", "가운데", "배분", "나눔"],
            ["justify", "left", "right", "center", "distribute", "split"]);
        Number(basic, "marginLeft", "왼쪽 여백 (pt)", 200);
        Number(basic, "marginRight", "오른쪽 여백 (pt)", 200);
        Number(basic, "indent", "첫 줄 (pt, 양수는 들여쓰기 · 음수는 내어쓰기)", 200);
        Number(basic, "spacingBefore", "문단 위 간격 (pt)", 100);
        Number(basic, "spacingAfter", "문단 아래 간격 (pt)", 100);
        var kind = Choice(basic, "lineSpacingType", "줄 간격 종류", ["글자에 따라", "고정 값", "여백만 지정", "최소"],
            ["Percent", "Fixed", "SpaceOnly", "Minimum"]);
        bool Percent() => kind.SelectedIndex == 0;
        var spacing = Number(basic, "lineSpacing", Percent() ? "줄 간격 (%)" : "줄 간격 (pt)", 1, 0, 10000,
            () => Percent() ? 1 : 100);
        spacing.IsEnabled = kind.SelectedIndex >= 0;
        bool wasPercent = Percent();
        kind.SelectionChanged += (_, _) =>
        {
            spacing.IsEnabled = true;
            bool percent = Percent();
            spacing.Header = percent ? "줄 간격 (%)" : "줄 간격 (pt)";
            if (wasPercent != percent || Initial("lineSpacingType") is null)
                spacing.Value = percent ? 160 : kind.SelectedIndex == 2 ? 0 : 12;
            wasPercent = percent;
        };

        var flow = Page("줄 나눔 · 문단 배치");
        Choice(flow, "koreanBreakUnit", "한글 줄 나눔", ["어절", "글자"]);
        Choice(flow, "englishBreakUnit", "영어 줄 나눔", ["단어", "하이픈", "글자"]);
        Choice(flow, "verticalAlign", "세로 정렬", ["글꼴 기준", "위쪽", "가운데", "아래쪽"]);
        Flag(flow, "widowOrphan", "외톨이줄 보호");
        Flag(flow, "keepWithNext", "다음 문단과 함께");
        Flag(flow, "keepLines", "문단 보호");
        Flag(flow, "pageBreakBefore", "문단 앞에서 항상 쪽 나눔");
        Flag(flow, "fontLineHeight", "글꼴에 어울리는 줄 높이");
        Flag(flow, "singleLine", "한 줄로 입력");
        Flag(flow, "autoSpaceKrEn", "한글과 영어 사이 자동 간격");
        Flag(flow, "autoSpaceKrNum", "한글과 숫자 사이 자동 간격");
        Choice(flow, "headType", "문단 종류", ["일반", "개요", "문단 번호", "글머리표"], ["None", "Outline", "Number", "Bullet"]);
        Choice(flow, "paraLevel", "문단 수준", ["1수준", "2수준", "3수준", "4수준", "5수준", "6수준", "7수준", "8수준"]);
        TabsPage();
    }

    private void CharacterPages()
    {
        var basic = Page("글꼴 · 색");
        Number(basic, "fontSize", "기준 크기 (pt)", 100, 1, 4096);
        Flag(basic, "bold", "진하게");
        Flag(basic, "italic", "기울임");
        Colour(basic, "textColor", "글자색");
        Colour(basic, "shadeColor", "음영색");
        var script = new ComboBox { Header = "첨자", PlaceholderText = "혼합", HorizontalAlignment = HorizontalAlignment.Stretch,
            Items = { "보통", "위첨자", "아래첨자" } };
        Identify(script, "script", "첨자");
        bool? up = Initial("superscript")?.GetValue<bool>(), down = Initial("subscript")?.GetValue<bool>();
        script.SelectedIndex = up == true ? 1 : down == true ? 2 : up == false && down == false ? 0 : -1;
        script.SelectionChanged += (_, _) =>
        {
            if (script.SelectedIndex < 0) return;
            Put("superscript", JsonValue.Create(script.SelectedIndex == 1));
            Put("subscript", JsonValue.Create(script.SelectedIndex == 2));
        };
        basic.Children.Add(script);
        Flag(basic, "kerning", "커닝");
        var lines = Page("밑줄 · 취소선");
        var position = Choice(lines, "underlineType", "밑줄 위치", ["없음", "아래", "위"], ["None", "Bottom", "Top"]);
        Choice(lines, "underlineShape", "밑줄 모양", DecorationLines);
        Colour(lines, "underlineColor", "밑줄 색");
        Flag(lines, "strikethrough", "취소선");
        Choice(lines, "strikeShape", "취소선 모양", DecorationLines);
        Colour(lines, "strikeColor", "취소선 색");
        completeChoices = () =>
        {
            if ((changes.ContainsKey("underlineShape") || changes.ContainsKey("underlineColor")) &&
                !changes.ContainsKey("underlineType") && position.SelectedIndex == 0)
                Put("underlineType", JsonValue.Create("Bottom"));
            if ((changes.ContainsKey("strikeShape") || changes.ContainsKey("strikeColor")) &&
                !changes.ContainsKey("strikethrough") && Initial("strikethrough")?.GetValue<bool>() == false)
                Put("strikethrough", JsonValue.Create(true));
        };
        var effects = Page("외곽선 · 그림자");
        Choice(effects, "outlineType", "외곽선", ["없음", "실선", "점선", "굵은 선", "파선", "일점쇄선", "이점쇄선"]);
        Choice(effects, "emphasisDot", "강조점", ["없음", "검정 동그라미", "속 빈 동그라미"]);
        Choice(effects, "shadowType", "그림자", ["없음", "비연속", "연속"]);
        Colour(effects, "shadowColor", "그림자 색");
        Number(effects, "shadowOffsetX", "그림자 가로 위치 (%)", 1, -100, 100);
        Number(effects, "shadowOffsetY", "그림자 세로 위치 (%)", 1, -100, 100);
    }

    private void LanguagePage(Func<Task<string[]>>? loadFonts)
    {
        var panel = Page("언어별 글꼴 · 장평");
        var language = new ComboBox { Header = "적용 언어", HorizontalAlignment = HorizontalAlignment.Stretch,
            Items = { "대표 (모든 언어)", "한글", "영문", "한자", "일어", "외국어", "기호", "사용자" }, SelectedIndex = 0 };
        var family = new ComboBox { Header = "글꼴", IsEditable = true, PlaceholderText = "혼합",
            HorizontalAlignment = HorizontalAlignment.Stretch, IsTextSearchEnabled = true };
        Identify(language, "language", "적용 언어");
        Identify(family, "fontSlotNames", "글꼴");
        panel.Children.Add(language); panel.Children.Add(family);
        // A null slot keeps the original font. Metrics are individual sparse objects for each language.
        var fontPatch = new JsonArray(Enumerable.Range(0, 7).Select(_ => (JsonNode?)null).ToArray());
        var metricPatch = new JsonArray(Enumerable.Range(0, 7).Select(_ => (JsonNode)new JsonObject()).ToArray());
        (string Field, string Array, string Label, int Min, int Max)[] specs = [
            ("ratio", "ratios", "장평 (%)", 50, 200), ("spacing", "spacings", "자간 (%)", -50, 50),
            ("relativeSize", "relativeSizes", "상대 크기 (%)", 10, 250), ("offset", "charOffsets", "글자 위치 (%)", -100, 100)];
        NumberBox[] boxes = specs.Select(spec =>
        {
            var box = new NumberBox { Header = spec.Label, PlaceholderText = "혼합", SmallChange = 1,
                Minimum = spec.Min, Maximum = spec.Max, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            Identify(box, spec.Field, spec.Label); panel.Children.Add(box); return box;
        }).ToArray();
        int scope = 0;
        int[] Slots() => scope == 0 ? [0, 1, 2, 3, 4, 5, 6] : [scope - 1];
        string originalFont = "";
        double[] previous = new double[specs.Length];
        bool painting = false, fontTouched = false;
        bool[] numberTouched = new bool[specs.Length];

        void Display()
        {
            painting = true;
            int[] slots = Slots();
            string? Name(int i) => (fontPatch[i] ?? values["fontFamilies"]?[i])?.GetValue<string>();
            string? name = Name(slots[0]);
            originalFont = slots.All(i => Name(i) == name) ? name ?? "" : "";
            family.SelectedItem = null; family.Text = originalFont; fontTouched = false;
            for (int n = 0; n < specs.Length; ++n)
            {
                var spec = specs[n];
                double Read(int i) => (metricPatch[i]?[spec.Field] ?? values[spec.Array]?[i])?.GetValue<int>() ?? double.NaN;
                double first = Read(slots[0]);
                previous[n] = slots.All(i => first.Equals(Read(i))) ? first : double.NaN;
                boxes[n].Value = previous[n]; numberTouched[n] = false;
            }
            painting = false;
        }

        bool SaveDraft()
        {
            string name = family.Text.Trim();
            if (name.Length > 0 && (fontTouched || name != originalFont))
            {
                if (name.Length > 64 || name.Any(char.IsControl)) { family.Focus(FocusState.Programmatic); return false; }
                foreach (int i in Slots()) fontPatch[i] = values["fontFamilies"]?[i]?.GetValue<string>() == name ? null : JsonValue.Create(name);
            }
            for (int n = 0; n < specs.Length; ++n)
            {
                var spec = specs[n]; var box = boxes[n];
                if (!numberTouched[n] && box.FocusState == FocusState.Unfocused || string.IsNullOrWhiteSpace(box.Text)) continue;
                if (!int.TryParse(box.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out int current) ||
                    current < spec.Min || current > spec.Max) { box.Focus(FocusState.Programmatic); return false; }
                if (current == previous[n]) continue;
                foreach (int i in Slots())
                {
                    var patch = metricPatch[i]!.AsObject();
                    if (values[spec.Array]?[i]?.GetValue<int>() == current) patch.Remove(spec.Field);
                    else patch[spec.Field] = current;
                }
            }
            if (fontPatch.Any(v => v is not null)) changes["fontSlotNames"] = fontPatch.DeepClone();
            else changes.Remove("fontSlotNames");
            if (metricPatch.Any(v => v!.AsObject().Count > 0)) changes["metricSlots"] = metricPatch.DeepClone();
            else changes.Remove("metricSlots");
            return true;
        }

        for (int n = 0; n < boxes.Length; ++n)
        {
            int index = n;
            boxes[n].ValueChanged += (_, _) => { if (!painting) numberTouched[index] = true; };
        }
        family.SelectionChanged += (_, _) => { if (!painting) fontTouched = true; };
        language.SelectionChanged += (_, _) =>
        {
            if (painting || language.SelectedIndex == scope) return;
            if (!SaveDraft()) { painting = true; language.SelectedIndex = scope; painting = false; return; }
            scope = language.SelectedIndex; Display();
        };
        bool loaded = false;
        family.DropDownOpened += async (_, _) =>
        {
            if (loaded || loadFonts is null) return;
            loaded = true;
            try {
                var fonts = await loadFonts();
                string typed = family.Text;
                painting = true; family.ItemsSource = fonts; family.Text = typed; painting = false;
            }
            catch (Exception error) { Debug.WriteLine(error); loaded = false; painting = false; }
        };
        Display();
        validate.Add(SaveDraft);
        clearLanguageDraft = () =>
        {
            for (int i = 0; i < 7; i++) { fontPatch[i] = null; metricPatch[i]!.AsObject().Clear(); }
            originalFont = family.Text.Trim();
            fontTouched = false;
            for (int i = 0; i < boxes.Length; i++) { previous[i] = boxes[i].Value; numberTouched[i] = false; }
        };
    }

    private void AppearancePage()
    {
        var panel = Page("테두리 · 배경");
        foreach ((string side, string label) in new[] { ("Left", "왼쪽"), ("Right", "오른쪽"), ("Top", "위"), ("Bottom", "아래") })
        {
            var content = new StackPanel { Spacing = 8 };
            string path = "border" + side;
            Choice(content, path + ".type", "선 종류", BorderLines);
            Choice(content, path + ".width", "선 굵기 (mm)", Widths);
            Colour(content, path + ".color", "선 색");
            panel.Children.Add(new Expander { Header = label + " 테두리", Content = content, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch });
        }
        if (paragraph)
        {
            var gaps = new StackPanel { Spacing = 8 };
            string[] sides = ["왼쪽", "오른쪽", "위", "아래"];
            for (int i = 0; i < sides.Length; ++i)
                Number(gaps, $"borderSpacing.{i}", sides[i] + " 간격 (mm)", 7200 / 25.4, -115, 115);
            Flag(gaps, "borderConnect", "같은 테두리 연결");
            Flag(gaps, "borderIgnoreMargin", "문단 여백 무시");
            panel.Children.Add(new Expander { Header = "테두리 간격", Content = gaps, HorizontalAlignment = HorizontalAlignment.Stretch });
        }
        var fill = Choice(panel, "fillType", "배경", ["없음", "색 채우기"], ["none", "solid"]);
        if (Initial("fillType")?.GetValue<string>() is "image" or "gradient") fill.PlaceholderText = "기존 채우기 유지";
        Colour(panel, "fillColor", "면 색");
        Colour(panel, "patternColor", "무늬 색");
        var pattern = new ComboBox { Header = "무늬", PlaceholderText = "혼합", HorizontalAlignment = HorizontalAlignment.Stretch,
            Items = { "없음", "가로", "세로", "하향 대각선", "상향 대각선", "십자", "대각선 십자" } };
        Identify(pattern, "patternType", "배경 무늬");
        pattern.SelectedIndex = Initial("patternType")?.GetValue<int>() + 1 ?? -1;
        pattern.SelectionChanged += (_, _) => { if (pattern.SelectedIndex >= 0) Put("patternType", JsonValue.Create(pattern.SelectedIndex - 1)); };
        panel.Children.Add(pattern);
    }

    private void TabsPage()
    {
        var panel = Page("탭 설정");
        Flag(panel, "tabAutoLeft", "문단 왼쪽 끝에 자동 탭");
        Flag(panel, "tabAutoRight", "문단 오른쪽 끝에 자동 탭");
        string[] alignments = ["왼쪽", "오른쪽", "가운데", "소수점"];
        var stops = (Initial("tabStops") as JsonArray)?.DeepClone().AsArray() ?? [];
        if (Initial("tabStops") is null)
            panel.Children.Add(new TextBlock { Text = "선택 영역의 탭 목록이 서로 다릅니다. 목록을 편집하면 선택한 문단에 함께 적용됩니다.", TextWrapping = TextWrapping.Wrap });
        var list = new ListView { SelectionMode = ListViewSelectionMode.Single };
        Identify(list, "tabStops", "탭 목록");
        var position = new NumberBox { Header = "탭 위치 (pt)", Minimum = 0, Maximum = 20000, Value = 0, SmallChange = 1 };
        var alignment = new ComboBox { Header = "종류", HorizontalAlignment = HorizontalAlignment.Stretch };
        var leader = new ComboBox { Header = "채움 모양", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (string name in alignments) alignment.Items.Add(name);
        foreach (string name in BorderLines) leader.Items.Add(name);
        alignment.SelectedIndex = 0;
        leader.SelectedIndex = 0;
        void Display()
        {
            list.Items.Clear();
            foreach (var stop in stops)
            {
                var data = stop!.AsObject();
                string a = alignments.ElementAtOrDefault(data["type"]!.GetValue<int>()) ?? "기타";
                string fill = BorderLines.ElementAtOrDefault(data["fill"]!.GetValue<int>()) ?? "기타";
                list.Items.Add($"{data["position"]!.GetValue<int>() / 100d:0.##} pt    {a}    {fill}");
            }
        }
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedIndex < 0 || list.SelectedIndex >= stops.Count) return;
            var stop = stops[list.SelectedIndex]!;
            position.Value = stop["position"]!.GetValue<int>() / 100d;
            alignment.SelectedIndex = stop["type"]!.GetValue<int>();
            leader.SelectedIndex = stop["fill"]!.GetValue<int>();
        };
        var add = new Button { Content = "추가 · 변경" };
        var remove = new Button { Content = "삭제" };
        var clear = new Button { Content = "전체 삭제" };
        void Changed() { Display(); Put("tabStops", stops.DeepClone()); changed?.Invoke(); }
        add.Click += (_, _) =>
        {
            if (!double.IsFinite(position.Value) || alignment.SelectedIndex < 0 || leader.SelectedIndex < 0) return;
            int raw = (int)Math.Round(position.Value * 100);
            int i = 0;
            while (i < stops.Count && stops[i]!["position"]!.GetValue<int>() < raw) ++i;
            var entry = new JsonObject { ["position"] = raw, ["type"] = alignment.SelectedIndex, ["fill"] = leader.SelectedIndex };
            if (i < stops.Count && stops[i]!["position"]!.GetValue<int>() == raw) stops[i] = entry;
            else if (stops.Count < 256) stops.Insert(i, entry);
            Changed();
        };
        remove.Click += (_, _) => { if (list.SelectedIndex >= 0) { stops.RemoveAt(list.SelectedIndex); Changed(); } };
        clear.Click += (_, _) => { stops.Clear(); Changed(); };
        Display();
        panel.Children.Add(list); panel.Children.Add(position); panel.Children.Add(alignment); panel.Children.Add(leader);
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { add, remove, clear } });
    }
}
