using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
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
    private static readonly (string Key, string Name)[] Sides =
        [("borderTop", "위"), ("borderBottom", "아래"), ("borderLeft", "왼쪽"), ("borderRight", "오른쪽")];
    private readonly JsonElement values;
    private readonly bool editable;
    private bool updatingFill;
    private readonly ComboBox scope;
    private readonly Queue<(string Scope, Dictionary<string, object> Patch)> edits = new();
    private Action? changed;
    private Action<JsonElement>? refreshBorders;
    private readonly TextBlock validation = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    public StackPanel Fields { get; } = new() { Spacing = 10 };
    public bool Take(out (string Scope, Dictionary<string, object> Patch) edit) => edits.TryDequeue(out edit);
    public void Bind(LivePropertyInputs inputs) => changed = inputs.Changed;
    public void RefreshBorders(JsonElement updated) => refreshBorders?.Invoke(updated);

    public CellAppearanceForm(NativeCellAppearance appearance, string opened)
    {
        values = appearance.Values;
        editable = appearance.Editable;
        Fields.Children.Add(new TextBlock { Text = $"선택한 셀 {appearance.SelectedCellCount}개" });
        scope = Choice("적용 범위", "borderScope", ["각 셀", "선택 영역의 바깥쪽", "선택 영역의 안쪽", "선택 영역을 한 셀처럼"], 0);
        var borders = Section("테두리", "CellBorders", opened == "borders");
        borders.Children.Add(scope);
        BorderControls(borders);
        var fill = Section("배경", "CellFill", opened == "fill");
        var fillKind = Options(fill, "fillType", "채우기", ["없음", "색"], ["none", "solid"]);
        void SetFillColor(string field, string color)
        {
            updatingFill = true;
            fillKind.SelectedIndex = 1;
            updatingFill = false;
            Queue(new() { ["fillType"] = "solid", [field] = color });
        }
        Colour(fill, "fillColor", "면 색", Value("fillColor"), color => SetFillColor("fillColor", color));
        Options(fill, "patternType", "무늬", ["없음", "가로", "세로", "하향 대각선", "상향 대각선", "격자", "대각선 격자"], offset: -1);
        Colour(fill, "patternColor", "무늬 색", Value("patternColor"), color => SetFillColor("patternColor", color));
        var cell = Section("크기와 셀 속성", "CellDimensions", opened == "cell");
        cell.Children.Add(Pair(Number("width", "너비 (mm)", 1, int.MaxValue), Number("height", "높이 (mm)", 1, int.MaxValue)));
        Check(cell, "applyInnerMargin", "셀마다 안 여백 지정");
        cell.Children.Add(Pair(Number("paddingLeft", "왼쪽 여백 (mm)", 0, short.MaxValue), Number("paddingRight", "오른쪽 여백 (mm)", 0, short.MaxValue)));
        cell.Children.Add(Pair(Number("paddingTop", "위쪽 여백 (mm)", 0, short.MaxValue), Number("paddingBottom", "아래쪽 여백 (mm)", 0, short.MaxValue)));
        Options(cell, "verticalAlign", "세로 정렬", ["위", "가운데", "아래"]);
        Options(cell, "textDirection", "글자 방향", ["가로쓰기", "세로쓰기"]);
        Options(cell, "lineWrap", "줄 바꿈", ["어절 단위 줄 바꿈", "자간을 조절해 한 줄 유지", "줄 유지"]);
        Check(cell, "isHeader", "제목 셀"); Check(cell, "cellProtect", "셀 보호"); Check(cell, "editableInForm", "양식 모드에서 편집 허용");
        string fieldName = Value("fieldName") ?? "";
        var name = new TextBox { Header = "필드 이름", Text = fieldName, MaxLength = 255, IsEnabled = editable, PlaceholderText = "혼합" };
        Identify(name, "fieldName"); cell.Children.Add(name);
        void CommitName() { if (fieldName != name.Text) { fieldName = name.Text; Queue(new() { ["fieldName"] = fieldName }); } }
        name.LostFocus += (_, _) => CommitName();
        name.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) CommitName(); };
        var diagonals = Section("대각선과 중심선", "CellDiagonals", false);
        Options(diagonals, "diagonalLine", "선 종류", LineStyles);
        Options(diagonals, "diagonalWidth", "두께 (mm)", LineWidths);
        Colour(diagonals, "diagonalColor", "선 색", Value("diagonalColor"), v => Queue(new() { ["diagonalColor"] = v }));
        foreach (var (key, title) in new[] { ("diagonalSlash", "우상향 대각선"), ("diagonalBackSlash", "우하향 대각선") })
            Options(diagonals, key, title, ["없음", "한 줄", "두 줄", "세 줄"], ["0", "2", "3", "7"], numeric: true);
        Options(diagonals, "centerLine", "중심선", ["없음", "가로", "세로", "십자"], ["NONE", "HORIZONTAL", "VERTICAL", "CROSS"]);
        Fields.Children.Add(validation);
    }

    private void BorderControls(StackPanel panel)
    {
        JsonElement display = values;
        bool loading = false;
        var edgeButtons = new List<ToggleButton>();
        var edges = new Grid { ColumnSpacing = 4 };
        var styles = Choice("선 종류", "borderStyle", LineStyles, -1);
        var widths = Choice("굵기 (mm)", "borderWidth", LineWidths, -1);
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var preview = new Border { Height = 40, Width = 86, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center };
        var sample = new Grid { Height = 60, Children = { preview } };
        preview.Background = new SolidColorBrush(Microsoft.UI.Colors.White);
        AutomationProperties.SetName(sample, "선택한 셀 테두리 미리 보기");
        panel.Children.Add(sample);
        panel.Children.Add(edges);
        panel.Children.Add(summary);
        panel.Children.Add(Pair(styles, widths));
        var colour = Colour(panel, "borderColor", "선 색", null, c => SetMember("color", c));
        var presets = new Grid { ColumnSpacing = 4 };
        foreach (var (label, target, erase) in new[] { ("전체", "each", false), ("바깥", "outer", false), ("안쪽", "inner", false), ("없음", "each", true) })
        {
            var button = new Button { Content = label, MinWidth = 0, Padding = new Thickness(4), IsEnabled = editable,
                HorizontalAlignment = HorizontalAlignment.Stretch };
            Identify(button, "preset-" + (erase ? "none" : target));
            AutomationProperties.SetName(button, label + " 테두리");
            Place(presets, button);
            button.Click += (_, _) =>
            {
                var stroke = new Dictionary<string, object> { ["type"] = erase ? 0 : Math.Max(1, styles.SelectedIndex) };
                if (!erase && widths.SelectedIndex >= 0) stroke["width"] = widths.SelectedIndex;
                if (!erase && DocumentEditor.TryParseCharacterColor(colour.Text, out Color c)) stroke["color"] = DocumentEditor.FormatCharacterColor(c);
                scope.SelectedIndex = target == "outer" ? 1 : target == "inner" ? 2 : 0;
                Queue(Sides.ToDictionary(side => side.Key, side => (object)stroke), target);
            };
        }
        panel.Children.Add(presets);
        foreach (var (key, label) in Sides)
        {
            var toggle = new ToggleButton { Content = label, IsChecked = true, MinWidth = 0, Padding = new Thickness(3),
                HorizontalAlignment = HorizontalAlignment.Stretch };
            Identify(toggle, key); AutomationProperties.SetName(toggle, label + " 선 편집");
            edgeButtons.Add(toggle); Place(edges, toggle);
            toggle.Click += (_, _) => Paint();
        }
        void Paint()
        {
            loading = true;
            var chosen = Sides.Where((_, i) => edgeButtons[i].IsChecked == true).ToArray();
            string? Common(string key) => chosen.Length > 0 && chosen.All(s => Read(display, s.Key, key) == Read(display, chosen[0].Key, key))
                ? Read(display, chosen[0].Key, key) : null;
            styles.SelectedIndex = int.TryParse(Common("type"), out int type) && type >= 0 && type < LineStyles.Length ? type : -1;
            widths.SelectedIndex = int.TryParse(Common("width"), out int width) && width >= 0 && width < LineWidths.Length ? width : -1;
            colour.Text = Common("color") ?? "";
            summary.Text = chosen.Length == 0 ? "편집할 선을 선택하세요." : "선택한 선  " + string.Join(" · ", chosen.Select(s => s.Name)) +
                (styles.SelectedIndex < 0 || widths.SelectedIndex < 0 || colour.Text.Length == 0 ? "   (혼합)" : "");
            styles.IsEnabled = widths.IsEnabled = colour.IsEnabled = editable && chosen.Length > 0;
            // Draw each physical edge separately including patterned/mixed edges and independent colours.
            preview.Child = new Canvas();
            foreach (var (side, _) in Sides)
            {
                string? line = Read(display, side, "type");
                if (line == "0") continue;
                bool horizontal = side is "borderTop" or "borderBottom";
                double y = side == "borderBottom" ? 39 : 0, x = side == "borderRight" ? 85 : 0;
                var path = new Line { X1 = x, Y1 = y, X2 = horizontal ? 85 : x, Y2 = horizontal ? y : 39,
                    StrokeThickness = int.TryParse(Read(display, side, "width"), out int index) ? 1 + Math.Clamp(index, 0, 15) / 5.0 : 1,
                    Stroke = DocumentEditor.TryParseCharacterColor(Read(display, side, "color") ?? "", out Color value)
                        ? new SolidColorBrush(value) : (Brush)summary.Foreground };
                if (line == null || line is "2" or "3" or "4" or "5" or "6" or "7") path.StrokeDashArray = new DoubleCollection { 3, 2 };
                ((Canvas)preview.Child).Children.Add(path);
            }
            loading = false;
        }
        void Repaint() { preview.Child = null; Paint(); }
        refreshBorders = latest => { display = latest; Repaint(); };
        void SetMember(string member, object value)
        {
            if (loading) return;
            var patch = new Dictionary<string, object>();
            for (int i = 0; i < Sides.Length; i++)
                if (edgeButtons[i].IsChecked == true) patch[Sides[i].Key] = new Dictionary<string, object> { [member] = value };
            if (patch.Count > 0) Queue(patch);
        }
        styles.SelectionChanged += (_, _) => { if (styles.SelectedIndex >= 0) SetMember("type", styles.SelectedIndex); };
        widths.SelectionChanged += (_, _) => { if (widths.SelectedIndex >= 0) SetMember("width", widths.SelectedIndex); };
        Repaint();
    }

    private void Queue(Dictionary<string, object> patch, string? target = null)
    {
        if (!editable || changed is null) return;
        edits.Enqueue((target ?? new[] { "each", "outer", "inner", "asOne" }[scope.SelectedIndex], patch));
        validation.Visibility = Visibility.Collapsed;
        changed();
    }
    private string? Value(string key) => Read(values, key);
    private static string? Read(JsonElement field, params string[] keys)
    {
        foreach (var key in keys)
            if (field.ValueKind != JsonValueKind.Object || !field.TryGetProperty(key, out field)) return null;
        return field.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : field.ToString();
    }
    private static void Identify(FrameworkElement field, string id) => AutomationProperties.SetAutomationId(field, "CellAppearance-" + id);
    private StackPanel Section(string title, string id, bool opened)
    {
        var body = new StackPanel { Spacing = 8 };
        var section = new Expander { Header = title, Content = body, IsExpanded = opened, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
        Identify(section, id); Fields.Children.Add(section); return body;
    }
    private static void Place(Grid grid, FrameworkElement element)
    {
        Grid.SetColumn(element, grid.ColumnDefinitions.Count); grid.ColumnDefinitions.Add(new ColumnDefinition()); grid.Children.Add(element);
    }
    private static Grid Pair(FrameworkElement a, FrameworkElement b)
    {
        var grid = new Grid { ColumnSpacing = 6 }; Place(grid, a); Place(grid, b); return grid;
    }
    private ComboBox Choice(string label, string key, string[] options, int selected)
    {
        var box = new ComboBox { Header = label, ItemsSource = options, SelectedIndex = selected, PlaceholderText = "혼합",
            IsEnabled = editable, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        Identify(box, key); return box;
    }
    private ComboBox Options(StackPanel panel, string key, string label, string[] labels, string[]? tokens = null, int offset = 0, bool numeric = false)
    {
        string[] codes = tokens ?? Enumerable.Range(offset, labels.Length).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();
        var input = Choice(label, key, labels, Array.IndexOf(codes, Value(key))); panel.Children.Add(input);
        input.SelectionChanged += (_, _) =>
        {
            int i = input.SelectedIndex;
            if (i >= 0 && !updatingFill) Queue(new() { [key] = tokens is null || numeric ? int.Parse(codes[i], CultureInfo.InvariantCulture) : codes[i] });
        };
        return input;
    }
    private NumberBox Number(string key, string label, int min, int max)
    {
        var input = new NumberBox { Header = label, MinWidth = 0, IsEnabled = editable, PlaceholderText = "혼합",
            Value = int.TryParse(Value(key), out int original) ? Math.Round(original / UnitsPerMm, 3) : double.NaN,
            SmallChange = .1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        Identify(input, key);
        input.ValueChanged += (_, _) =>
        {
            double units = Math.Round(input.Value * UnitsPerMm, MidpointRounding.AwayFromZero);
            if (!(units >= min && units <= max)) { Reject(label + " 값을 확인하세요."); return; }
            Queue(new() { [key] = (int)units });
        };
        return input;
    }
    private void Check(StackPanel panel, string key, string label)
    {
        bool? initial = bool.TryParse(Value(key), out bool flag) ? flag : null;
        var box = new CheckBox { Content = label, IsEnabled = editable, IsChecked = initial };
        Identify(box, key); panel.Children.Add(box);
        box.Click += (_, _) => { if (box.IsChecked is bool value) Queue(new() { [key] = value }); };
    }
    private TextBox Colour(StackPanel panel, string key, string label, string? initial, Action<string> change)
    {
        var field = new TextBox { Header = label, Text = initial ?? "", PlaceholderText = "혼합", MaxLength = 7,
            IsEnabled = editable, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
        Identify(field, key);
        var button = new Button { Content = "색 선택…", IsEnabled = editable, VerticalAlignment = VerticalAlignment.Bottom };
        AutomationProperties.SetName(button, label + " 선택");
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition()); row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(button, 1); row.Children.Add(field); row.Children.Add(button); panel.Children.Add(row);
        void Commit()
        {
            if (string.Equals(initial ?? "", field.Text, StringComparison.OrdinalIgnoreCase)) return;
            if (!DocumentEditor.TryParseCharacterColor(field.Text, out Color value)) { Reject(label + "을 #RRGGBB로 입력하세요."); return; }
            initial = DocumentEditor.FormatCharacterColor(value); change(initial);
        }
        field.GotFocus += (_, _) => initial = field.Text;
        field.LostFocus += (_, _) => Commit();
        field.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) Commit(); };
        button.Click += (_, _) =>
        {
            var picker = new ColorPicker { IsAlphaEnabled = false, IsMoreButtonVisible = false };
            if (DocumentEditor.TryParseCharacterColor(field.Text, out Color current)) picker.Color = current;
            var flyout = new Flyout { Content = picker };
            PropertyColourPicker.Connect(flyout, picker, next =>
            {
                initial = field.Text = DocumentEditor.FormatCharacterColor(next);
                change(initial);
            }, () => field.Text.Length == 0);
            flyout.ShowAt(button);
        };
        return field;
    }
    private void Reject(string message) { validation.Text = message; validation.Visibility = Visibility.Visible; }
}
