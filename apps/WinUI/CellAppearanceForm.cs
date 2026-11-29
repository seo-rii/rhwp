using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;

namespace Rhwp.WinUI;

internal sealed class CellAppearanceForm
{
    private const double UnitsPerMm = 7200.0 / 25.4;
    private static readonly string[] LineStyles = ["없음", "실선", "파선", "점선", "일점쇄선", "이점쇄선", "긴 파선",
        "원형 점선", "이중 실선", "가는 선·굵은 선", "굵은 선·가는 선", "가는 선·굵은 선·가는 선", "물결", "이중 물결",
        "굵은 입체선", "굵은 입체선 반전", "가는 입체선", "가는 입체선 반전"];
    private static readonly string[] LineWidths = ["0.1", "0.12", "0.15", "0.2", "0.25", "0.3", "0.4", "0.5",
        "0.6", "0.7", "1", "1.5", "2", "3", "4", "5"];
    private readonly List<Action<Dictionary<string, object>>> readers = [];
    private readonly JsonElement values;
    private readonly ComboBox scope;
    private readonly TextBlock validation = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    public StackPanel Fields { get; } = new() { Spacing = 8 };
    public Dictionary<string, object> Changes { get; private set; } = [];
    public string BorderScope => new[] { "each", "outer", "inner", "asOne" }[scope.SelectedIndex];

    public CellAppearanceForm(NativeCellAppearance appearance, string opened)
    {
        values = appearance.Values;
        Fields.Children.Add(new TextBlock { Text = $"선택한 셀 {appearance.SelectedCellCount}개" });
        scope = new ComboBox { Header = "테두리·배경 적용 범위", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "각 셀", "선택 영역 바깥쪽", "선택 영역 안쪽", "선택 영역을 한 셀처럼" }, SelectedIndex = 0 };
        Add(Fields, scope, "borderScope");

        StackPanel cell = Section("셀 속성", "CellDimensions", opened == "cell");
        Number(cell, "width", "너비 (mm)", 1, int.MaxValue);
        Number(cell, "height", "높이 (mm)", 1, int.MaxValue);
        Check(cell, "applyInnerMargin", "셀마다 안 여백 지정");
        Number(cell, "paddingLeft", "왼쪽 여백 (mm)", 0, short.MaxValue);
        Number(cell, "paddingRight", "오른쪽 여백 (mm)", 0, short.MaxValue);
        Number(cell, "paddingTop", "위쪽 여백 (mm)", 0, short.MaxValue);
        Number(cell, "paddingBottom", "아래쪽 여백 (mm)", 0, short.MaxValue);
        Options(cell, "verticalAlign", "세로 정렬", ["위", "가운데", "아래"]);
        Options(cell, "textDirection", "글자 방향", ["가로쓰기", "세로쓰기"]);
        Options(cell, "lineWrap", "줄 바꿈", ["어절 단위 줄 바꿈", "자간을 조절해 한 줄 유지", "줄 유지"]);
        Check(cell, "isHeader", "제목 셀");
        Check(cell, "cellProtect", "셀 보호");
        Check(cell, "editableInForm", "양식 모드에서 편집 허용");
        var name = new TextBox { Header = "필드 이름", Text = Value("fieldName") ?? "", MaxLength = 255,
            PlaceholderText = Value("fieldName") is null ? "혼합" : "" };
        Add(cell, name, "fieldName");
        string originalName = name.Text;
        readers.Add(changes => { if (name.Text != originalName) changes["fieldName"] = name.Text; });

        StackPanel fill = Section("배경", "CellFill", opened == "fill");
        Options(fill, "fillType", "채우기", ["없음", "색"], ["none", "solid"]);
        ColorField(fill, "fillColor", "면 색");
        Options(fill, "patternType", "무늬", ["없음", "가로", "세로", "하향 대각선", "상향 대각선", "격자", "대각선 격자"],
            ["-1", "0", "1", "2", "3", "4", "5"], numeric: true);
        ColorField(fill, "patternColor", "무늬 색");

        StackPanel edges = Section("테두리", "CellBorders", opened == "borders");
        foreach (var (key, title) in new[] { ("allBorders", "네 방향 함께"), ("borderLeft", "왼쪽"), ("borderRight", "오른쪽"),
            ("borderTop", "위쪽"), ("borderBottom", "아래쪽") })
        {
            StackPanel side = Section(title, key, false, edges);
            Options(side, key + ".type", "선 종류", LineStyles);
            Options(side, key + ".width", "두께 (mm)", LineWidths);
            ColorField(side, key + ".color", "선 색");
        }
        StackPanel diagonals = Section("대각선과 중심선", "CellDiagonals", false, edges);
        Options(diagonals, "diagonalLine", "선 종류", LineStyles);
        Options(diagonals, "diagonalWidth", "두께 (mm)", LineWidths);
        ColorField(diagonals, "diagonalColor", "선 색");
        foreach (var (key, label) in new[] { ("diagonalSlash", "우상향 대각선"), ("diagonalBackSlash", "우하향 대각선") })
            Options(diagonals, key, label, ["없음", "한 줄", "두 줄", "세 줄"], ["0", "2", "3", "7"], numeric: true);
        Options(diagonals, "centerLine", "중심선", ["없음", "가로", "세로", "십자"], ["NONE", "HORIZONTAL", "VERTICAL", "CROSS"]);
        Fields.Children.Add(validation);
    }

    private StackPanel Section(string title, string id, bool open, StackPanel? parent = null)
    {
        var body = new StackPanel { Spacing = 8 };
        var section = new Expander { Header = title, IsExpanded = open, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = body };
        Add(parent ?? Fields, section, id);
        return body;
    }

    private static void Add(StackPanel panel, Control control, string key)
    {
        AutomationProperties.SetAutomationId(control, "CellAppearance-" + key);
        panel.Children.Add(control);
    }

    private string? Value(string key)
    {
        if (key.StartsWith("allBorders.", StringComparison.Ordinal))
        {
            string suffix = key["allBorders".Length..];
            string? first = Value("borderLeft" + suffix);
            return new[] { "borderRight", "borderTop", "borderBottom" }.All(side => Value(side + suffix) == first) ? first : null;
        }
        JsonElement field = values;
        foreach (string part in key.Split('.'))
            if (field.ValueKind != JsonValueKind.Object || !field.TryGetProperty(part, out field))
                return null;
        return field.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : field.ToString();
    }

    private static void Write(Dictionary<string, object> patch, string key, object value)
    {
        if (key.StartsWith("allBorders.", StringComparison.Ordinal))
        {
            foreach (string side in new[] { "borderLeft", "borderRight", "borderTop", "borderBottom" })
                Write(patch, side + key["allBorders".Length..], value);
            return;
        }
        int dot = key.IndexOf('.');
        if (dot < 0)
            patch[key] = value;
        else
        {
            string side = key[..dot];
            if (!patch.TryGetValue(side, out object? group))
                patch[side] = group = new Dictionary<string, object>();
            ((Dictionary<string, object>)group)[key[(dot + 1)..]] = value;
        }
    }

    private void Options(StackPanel panel, string key, string label, string[] labels, string[]? keys = null, bool numeric = false)
    {
        string[] codes = keys ?? Enumerable.Range(0, labels.Length).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();
        int index = Array.IndexOf(codes, Value(key));
        var input = new ComboBox { Header = label, PlaceholderText = "혼합 또는 기존 값", ItemsSource = labels, SelectedIndex = index,
            HorizontalAlignment = HorizontalAlignment.Stretch };
        Add(panel, input, key);
        readers.Add(patch =>
        {
            int chosen = input.SelectedIndex;
            if (chosen >= 0 && chosen != index)
                Write(patch, key, keys is null || numeric ? int.Parse(codes[chosen], CultureInfo.InvariantCulture) : codes[chosen]);
        });
    }

    private void Number(StackPanel panel, string key, string label, int minimum, int maximum)
    {
        double initial = int.TryParse(Value(key), out int units) ? Math.Round(units / UnitsPerMm, 3) : double.NaN;
        var input = new NumberBox { Header = label, Value = initial, PlaceholderText = "혼합", SmallChange = 0.1,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        Add(panel, input, key);
        readers.Add(patch =>
        {
            if (input.Value.Equals(initial))
                return;
            double changed = Math.Round(input.Value * UnitsPerMm, MidpointRounding.AwayFromZero);
            if (!(changed >= minimum && changed <= maximum))
                throw new FormatException(label + " 값을 확인하세요.");
            patch[key] = (int)changed;
        });
    }

    private void Check(StackPanel panel, string key, string label)
    {
        bool? initial = bool.TryParse(Value(key), out bool state) ? state : null;
        var input = new CheckBox { Content = label, IsThreeState = initial is null, IsChecked = initial };
        Add(panel, input, key);
        readers.Add(patch => { if (input.IsChecked is bool value && value != initial) patch[key] = value; });
    }

    private void ColorField(StackPanel panel, string key, string label)
    {
        string initial = Value(key) ?? "";
        var field = new TextBox { Header = label, Text = initial, PlaceholderText = "혼합", MaxLength = 7,
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
        var button = new Button { Content = "색 선택…", VerticalAlignment = VerticalAlignment.Bottom };
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(field);
        Grid.SetColumn(button, 1);
        row.Children.Add(button);
        panel.Children.Add(row);
        AutomationProperties.SetAutomationId(field, "CellAppearance-" + key);
        AutomationProperties.SetName(button, label + " 선택");
        button.Click += (_, _) =>
        {
            var picker = new ColorPicker { IsAlphaEnabled = false, IsMoreButtonVisible = false };
            if (DocumentEditor.TryParseCharacterColor(field.Text, out Color current))
                picker.Color = current;
            var ok = new Button { Content = "선택" };
            var flyout = new Flyout { Content = new StackPanel { Spacing = 4, Children = { picker, ok } } };
            ok.Click += (_, _) => { field.Text = DocumentEditor.FormatCharacterColor(picker.Color); flyout.Hide(); };
            flyout.ShowAt(button);
        };
        readers.Add(patch =>
        {
            if (string.Equals(initial, field.Text, StringComparison.OrdinalIgnoreCase))
                return;
            if (!DocumentEditor.TryParseCharacterColor(field.Text, out Color value))
                throw new FormatException(label + "에 여섯 자리 색상 값을 입력하세요.");
            Write(patch, key, DocumentEditor.FormatCharacterColor(value));
        });
    }

    public bool TryApply()
    {
        var changes = new Dictionary<string, object>();
        try
        {
            foreach (var read in readers)
                read(changes);
            if (changes.TryGetValue("centerLine", out var center) && !Equals(center, "NONE") &&
                (BorderScope == "asOne" || changes.GetValueOrDefault("diagonalSlash") is int and > 0 ||
                 changes.GetValueOrDefault("diagonalBackSlash") is int and > 0))
                throw new FormatException("중심선은 각 셀에 대각선과 따로 적용하세요.");
            Changes = changes;
            return true;
        }
        catch (FormatException error)
        {
            validation.Text = error.Message;
            validation.Visibility = Visibility.Visible;
            validation.StartBringIntoView();
            return false;
        }
    }
}
