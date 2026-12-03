using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Rhwp.WinUI;

internal sealed class PageBorderFillDialog : UserControl
{
    private const double UnitsPerMillimeter = 7200.0 / 25.4;
    private static readonly string[] SideNames = ["위쪽", "아래쪽", "왼쪽", "오른쪽"];
    private static readonly string[] Sides = ["Top", "Bottom", "Left", "Right"];
    private static readonly string[] StrokeNames =
        ["없음", "실선", "파선", "점선", "일점 쇄선", "이점 쇄선", "긴 파선", "큰 점선", "이중선",
         "가는 선·굵은 선", "굵은 선·가는 선", "삼중선", "물결선", "이중 물결선", "입체선 1", "입체선 2", "입체선 3", "입체선 4"];
    private static readonly string[] Widths =
        ["0.1", "0.12", "0.15", "0.2", "0.25", "0.3", "0.4", "0.5", "0.6", "0.7", "1", "1.5", "2", "3", "4", "5"];
    private static readonly string[] Areas = ["paper", "page", "border"];
    private readonly PageBorderProperties original;
    private readonly PageBorderEdge[] originalEdges;
    private readonly int[] originalSpacing;
    private readonly ComboBox[] strokes = new ComboBox[4], widths = new ComboBox[4];
    private readonly Swatch[] colors = new Swatch[4];
    private readonly NumberBox[] distances = new NumberBox[4];
    private readonly ComboBox scope, basis, area, fill, pattern;
    private readonly Swatch background, hatch;
    private readonly TextBlock validation = new() { Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
    internal Dictionary<string, object> Changes { get; } = [];

    internal PageBorderFillDialog(NativePageBorderFill source)
    {
        original = source.Properties;
        originalEdges = [original.BorderTop, original.BorderBottom, original.BorderLeft, original.BorderRight];
        originalSpacing = [original.SpacingTop, original.SpacingBottom, original.SpacingLeft, original.SpacingRight];
        AutomationProperties.SetAutomationId(this, "PageBorderFillDialog");
        AutomationProperties.SetLiveSetting(validation, AutomationLiveSetting.Polite);
        scope = Choice("적용할 쪽", "PageBorderScope", ["구역 전체", "구역 첫 쪽 제외", "구역 첫 쪽만"],
            (original.HideBorder, original.HideFill, original.FirstPageBorder, original.FirstPageFill) switch
            {
                (false, false, false, false) => 0, (true, true, false, false) => 1,
                (false, false, true, true) => 2, _ => 3,
            }, "기존 개별 설정 유지");
        basis = Choice("테두리 위치 기준", "PageBorderBasis", ["종이 가장자리", "본문 가장자리"], original.Basis == "paper" ? 0 : 1);
        var edgeGrid = new Grid { RowSpacing = 6, ColumnSpacing = 6 };
        foreach (GridLength width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star),
                     GridLength.Auto, GridLength.Auto })
            edgeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        AddRow(edgeGrid);
        Put(edgeGrid, new TextBlock { Text = "선 종류" }, 0, 1);
        Put(edgeGrid, new TextBlock { Text = "굵기 (mm)" }, 0, 2);
        Put(edgeGrid, new TextBlock { Text = "선 색" }, 0, 3);
        var spacingGrid = PairGrid();
        for (int i = 0; i < Sides.Length; i++)
        {
            AddRow(edgeGrid);
            var edge = originalEdges[i];
            string name = SideNames[i], id = "PageBorder" + Sides[i];
            strokes[i] = Choice(null, id + "Stroke", StrokeNames, edge.Type);
            widths[i] = Choice(null, id + "Width", Widths, edge.Width);
            colors[i] = new Swatch(name + " 선 색", id + "Color", edge.Color);
            AutomationProperties.SetName(strokes[i], name + " 선 종류");
            AutomationProperties.SetName(widths[i], name + " 선 굵기 (mm)");
            Put(edgeGrid, new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center }, i + 1, 0);
            Put(edgeGrid, strokes[i], i + 1, 1);
            Put(edgeGrid, widths[i], i + 1, 2);
            Put(edgeGrid, colors[i].Button, i + 1, 3);
            double mm = ToMillimeters(originalSpacing[i]);
            var distance = distances[i] = new NumberBox
            {
                Header = name + " 간격 (mm)", Value = mm, Minimum = Math.Min(mm, 0), Maximum = Math.Max(mm, 25),
                SmallChange = .1, LargeChange = 1, MinWidth = 0,
            };
            AutomationProperties.SetAutomationId(distance, id + "Spacing");
            if (i % 2 == 0) AddRow(spacingGrid);
            Put(spacingGrid, distance, i / 2, i % 2);
        }
        var copy = new Button { Content = "위쪽 선으로 통일" };
        AutomationProperties.SetAutomationId(copy, "PageBorderCopyTop");
        copy.Click += (_, _) =>
        {
            for (int i = 1; i < Sides.Length; i++)
            {
                SetChoice(strokes[i], ChoiceValue(strokes[0]));
                SetChoice(widths[i], ChoiceValue(widths[0]));
                colors[i].Set(colors[0].Value);
                colors[i].Committed?.Invoke();
            }
        };
        var clear = new Button { Content = "테두리 모두 지우기" };
        clear.Click += (_, _) => { foreach (ComboBox stroke in strokes) stroke.SelectedIndex = 0; };
        var border = new StackPanel { Spacing = 10, Children = { edgeGrid,
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { copy, clear } },
            basis, spacingGrid } };

        area = Choice("배경 채울 영역", "PageBorderFillArea", ["종이 전체", "본문 영역", "테두리 안쪽"],
            Array.IndexOf(Areas, original.FillArea));
        fill = Choice("배경 종류", "PageBorderFillType", ["없음", "색/무늬"],
            original.FillType switch { "none" => 0, "solid" => 1, _ => 2 },
            original.FillType == "gradient" ? "기존 그러데이션 유지" : "기존 그림 채우기 유지");
        background = new Swatch("면 색", "PageBorderBackgroundColor", original.FillColor, showValue: true);
        hatch = new Swatch("무늬 색", "PageBorderPatternColor", original.PatternColor, showValue: true);
        pattern = Choice("무늬 종류", "PageBorderPattern", ["무늬 없음", "가로선", "세로선", "역슬래시", "슬래시", "십자", "X자"],
            original.PatternType + 1);
        var paint = PairGrid();
        AddRow(paint);
        Put(paint, Labeled("면 색", background.Button), 0, 0);
        Put(paint, Labeled("무늬 색", hatch.Button), 0, 1);
        var solid = new StackPanel { Spacing = 8, Children = { paint, pattern }, Visibility = fill.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed };
        fill.SelectionChanged += (_, _) => solid.Visibility = fill.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        var fillPanel = new StackPanel { Spacing = 10, Children = { fill, solid, area } };
        var pivot = new Pivot();
        pivot.Items.Add(new PivotItem { Header = "테두리", Content = border });
        pivot.Items.Add(new PivotItem { Header = "배경", Content = fillPanel });
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock { Text = $"현재 구역  {source.Section + 1}", FontSize = 14 });
        content.Children.Add(scope);
        content.Children.Add(pivot);
        content.Children.Add(validation);
        Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled };
    }

    internal void Bind(LivePropertyInputs inputs)
    {
        inputs.Watch(this);
        foreach (var swatch in colors.Append(background).Append(hatch)) swatch.Committed = inputs.Changed;
    }

    internal bool TryApply(PageBorderProperties current)
    {
        Changes.Clear();
        validation.Visibility = Visibility.Collapsed;
        int[] previousSpacing = [current.SpacingTop, current.SpacingBottom, current.SpacingLeft, current.SpacingRight];
        PageBorderEdge[] previousEdges = [current.BorderTop, current.BorderBottom, current.BorderLeft, current.BorderRight];
        if (scope.SelectedIndex is 0 or 1 or 2)
        {
            bool hide = scope.SelectedIndex == 1;
            Changed("hideBorder", current.HideBorder, hide);
            Changed("hideFill", current.HideFill, hide);
            Changed("firstPageBorder", current.FirstPageBorder, scope.SelectedIndex == 2);
            Changed("firstPageFill", current.FirstPageFill, scope.SelectedIndex == 2);
        }
        Changed("basis", current.Basis, basis.SelectedIndex == 0 ? "paper" : "page");
        for (int i = 0; i < Sides.Length; i++)
        {
            double mm = distances[i].Value;
            if (mm != ToMillimeters(previousSpacing[i]))
            {
                if (!double.IsFinite(mm) || mm < 0 || mm > 25)
                {
                    validation.Text = $"{SideNames[i]} 간격을 0에서 25 mm 사이로 입력하세요.";
                    validation.Visibility = Visibility.Visible;
                    distances[i].Focus(FocusState.Programmatic);
                    return false;
                }
                Changed("spacing" + Sides[i], previousSpacing[i], mm == ToMillimeters(originalSpacing[i]) ? originalSpacing[i] : (int)Math.Round(mm * UnitsPerMillimeter));
            }
            PageBorderEdge originalEdge = previousEdges[i];
            // Submit individual members so editing a color on an uncommon imported
            // line does not normalize the stored width or stroke.
            var edited = new Dictionary<string, object>();
            if (originalEdge.Type != ChoiceValue(strokes[i])) edited["type"] = ChoiceValue(strokes[i]);
            if (originalEdge.Width != ChoiceValue(widths[i])) edited["width"] = ChoiceValue(widths[i]);
            if (!colors[i].Value.Equals(originalEdge.Color, StringComparison.OrdinalIgnoreCase)) edited["color"] = colors[i].Value;
            if (edited.Count != 0) Changes["border" + Sides[i]] = edited;
        }
        if (area.SelectedIndex >= 0)
            Changed("fillArea", current.FillArea, Areas[area.SelectedIndex]);
        if (fill.SelectedIndex is 0 or 1)
            Changed("fillType", current.FillType, fill.SelectedIndex == 0 ? "none" : "solid");
        if (fill.SelectedIndex == 1)
        {
            Changed("fillColor", current.FillColor.ToLowerInvariant(), background.Value);
            Changed("patternColor", current.PatternColor.ToLowerInvariant(), hatch.Value);
            Changed("patternType", current.PatternType, ChoiceValue(pattern) - 1);
        }
        return true;

        void Changed<T>(string name, T before, T after) where T : notnull
        {
            if (!EqualityComparer<T>.Default.Equals(before, after)) Changes[name] = after;
        }
    }

    private static double ToMillimeters(int units) => Math.Round(units / UnitsPerMillimeter, 2);

    private static ComboBox Choice(string? header, string id, string[] items, int selected, string? preserved = null)
    {
        var choice = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 };
        foreach (string label in items) choice.Items.Add(label);
        SetChoice(choice, selected, preserved);
        AutomationProperties.SetAutomationId(choice, id);
        return choice;
    }

    private static void SetChoice(ComboBox box, int selected, string? preserved = null)
    {
        if (selected >= 0 && selected < box.Items.Count && box.Items[selected] is string)
        {
            box.SelectedIndex = selected;
            return;
        }
        if (box.Items.LastOrDefault() is ComboBoxItem previous)
            box.Items.Remove(previous);
        var imported = new ComboBoxItem { Content = preserved ?? $"기존 값 {selected}", Tag = selected };
        box.Items.Add(imported);
        box.SelectedItem = imported;
    }

    private static int ChoiceValue(ComboBox choice) =>
        choice.SelectedItem is ComboBoxItem { Tag: int code } ? code : choice.SelectedIndex;

    private static Grid PairGrid() => new() { ColumnSpacing = 10, RowSpacing = 6,
        ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition() } };
    private static void AddRow(Grid grid) => grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
    private static void Put(Grid grid, FrameworkElement child, int row, int col)
    {
        Grid.SetRow(child, row); Grid.SetColumn(child, col); grid.Children.Add(child);
    }
    private static StackPanel Labeled(string caption, Control control) => new()
    {
        Spacing = 4, Children = { new TextBlock { Text = caption }, control },
    };

    private sealed class Swatch
    {
        internal Button Button { get; } = new() { MinWidth = 34 };
        internal string Value => $"#{color.R:x2}{color.G:x2}{color.B:x2}";
        private readonly Border chip = new() { Width = 16, Height = 16, CornerRadius = new CornerRadius(3) };
        private readonly TextBlock? text;
        private readonly string label;
        private readonly Flyout flyout = new();
        private Color color;
        internal Action? Committed { get; set; }

        internal Swatch(string label, string id, string initial, bool showValue = false)
        {
            this.label = label;
            var view = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center, Children = { chip } };
            if (showValue) { text = new TextBlock(); view.Children.Add(text); }
            Button.Content = view;
            AutomationProperties.SetAutomationId(Button, id);
            Button.Flyout = flyout;
            Set(initial);
            var picker = new ColorPicker { Color = color, IsAlphaEnabled = false, IsHexInputVisible = true };
            AutomationProperties.SetAutomationId(picker, id + "Picker");
            flyout.Opening += (_, _) => picker.Color = color;
            PropertyColourPicker.Connect(flyout, picker, next => { Update(next); Committed?.Invoke(); });
            flyout.Content = picker;
        }

        internal void Set(string css)
        {
            if (!uint.TryParse(css.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb)) return;
            Update(Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        }

        private void Update(Color next)
        {
            color = next;
            chip.Background = new SolidColorBrush(color);
            if (text is not null) text.Text = Value;
            AutomationProperties.SetName(Button, label + " " + Value);
        }
    }
}
