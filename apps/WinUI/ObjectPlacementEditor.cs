using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

internal sealed class ObjectPlacementEditor
{
    private const double UnitsPerMillimeter = 7200 / 25.4;
    private readonly CheckBox inline;
    private readonly CheckBox overlap;
    private readonly ComboBox horizontalReference;
    private readonly ComboBox horizontalAlignment;
    private readonly NumberBox horizontalOffset;
    private readonly ComboBox verticalReference;
    private readonly ComboBox verticalAlignment;
    private readonly NumberBox verticalOffset;
    private readonly ComboBox wrap;
    private readonly NativeObjectPlacement initial;
    private NativeObjectPlacement lastFloating;

    public FrameworkElement Content { get; }

    public ObjectPlacementEditor(NativeObjectPlacement initial, bool editable, string prefix = "Picture", bool table = false)
    {
        this.initial = lastFloating = initial;
        inline = new CheckBox { Content = "글자처럼 취급", IsChecked = initial.TreatAsChar };
        overlap = new CheckBox { Content = "다른 개체와 겹치기 허용", IsChecked = initial.AllowOverlap };
        horizontalReference = Choice("가로 기준", prefix + "HorizontalReference", initial.HorzRelTo,
            ("Paper", "종이"), ("Page", "쪽"), ("Column", "단"), ("Para", "문단"));
        horizontalAlignment = Choice("가로 정렬", prefix + "HorizontalAlignment", initial.HorzAlign,
            ("Left", "왼쪽"), ("Center", "가운데"), ("Right", "오른쪽"), ("Inside", "안쪽"), ("Outside", "바깥쪽"));
        horizontalOffset = Offset("가로 위치(mm)", prefix + "HorizontalOffset", initial.HorzOffset);
        verticalReference = Choice("세로 기준", prefix + "VerticalReference", initial.VertRelTo,
            ("Paper", "종이"), ("Page", "쪽"), ("Para", "문단"));
        verticalAlignment = Choice("세로 정렬", prefix + "VerticalAlignment", initial.VertAlign,
            ("Top", "위"), ("Center", "가운데"), ("Bottom", "아래"), ("Inside", "안쪽"), ("Outside", "바깥쪽"));
        verticalOffset = Offset("세로 위치(mm)", prefix + "VerticalOffset", initial.VertOffset);
        (string, string)[] wrapping = table
            ? [("Square", "어울림"), ("TopAndBottom", "자리 차지"), ("BehindText", "글 뒤로"), ("InFrontOfText", "글 앞으로")]
            : [("Square", "어울림"), ("Tight", "외곽선에 맞춤"), ("Through", "통과"),
               ("TopAndBottom", "자리 차지"), ("BehindText", "글 뒤로"), ("InFrontOfText", "글 앞으로")];
        wrap = Choice("본문과의 배치", prefix + "TextWrap", initial.TextWrap, wrapping);
        var positioning = new StackPanel { Spacing = 8, Children = { wrap, Pair(horizontalReference, horizontalAlignment),
            horizontalOffset, Pair(verticalReference, verticalAlignment), verticalOffset, overlap } };
        AutomationProperties.SetAutomationId(overlap, prefix + "AllowOverlap");
        var panel = new StackPanel { Spacing = 8, Children = { inline, positioning } };
        var section = new Expander { Header = "배치", IsExpanded = table, Content = panel, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(section, prefix + "Placement");
        AutomationProperties.SetAutomationId(inline, prefix + "TreatAsCharacter");
        inline.IsEnabled = editable;
        inline.Checked += (_, _) => UpdateAvailability();
        inline.Unchecked += (_, _) => UpdateAvailability();
        UpdateAvailability();
        Content = section;

        void UpdateAvailability()
        {
            positioning.Visibility = inline.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
            foreach (Control control in new Control[] { horizontalReference, horizontalAlignment, horizontalOffset,
                         verticalReference, verticalAlignment, verticalOffset, wrap, overlap })
                control.IsEnabled = editable && inline.IsChecked != true;
        }
    }

    private static Grid Pair(Control first, Control second)
    {
        var row = new Grid { ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition() } };
        Grid.SetColumn(second, 1);
        row.Children.Add(first);
        row.Children.Add(second);
        return row;
    }

    public NativeObjectPlacement? Read()
    {
        if (inline.IsChecked == true) return lastFloating with { TreatAsChar = true };
        if (!double.IsFinite(horizontalOffset.Value) || !double.IsFinite(verticalOffset.Value))
            return null;
        return lastFloating = new(false, Selected(horizontalReference), Selected(horizontalAlignment),
            ReadOffset(horizontalOffset, initial.HorzOffset), Selected(verticalReference), Selected(verticalAlignment),
            ReadOffset(verticalOffset, initial.VertOffset), Selected(wrap), overlap.IsChecked == true);
    }

    private static ComboBox Choice(string label, string id, string initial, params (string Value, string Label)[] entries)
    {
        var control = new ComboBox { Header = label, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach ((string value, string text) in entries)
        {
            var item = new ComboBoxItem { Content = text, Tag = value };
            control.Items.Add(item);
            if (value == initial)
                control.SelectedItem = item;
        }
        if (control.SelectedIndex < 0)
        {
            var preserved = new ComboBoxItem { Content = "기존 값 " + initial, Tag = initial };
            control.Items.Add(preserved);
            control.SelectedItem = preserved;
        }
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private static string Selected(ComboBox box) => (string)((ComboBoxItem)box.SelectedItem).Tag;

    private static NumberBox Offset(string label, string id, int initial)
    {
        var box = new NumberBox { Header = label, Value = ToMillimeters(initial), SmallChange = 1,
            Minimum = Math.Min(-200_000 / UnitsPerMillimeter, ToMillimeters(initial)),
            Maximum = Math.Max(200_000 / UnitsPerMillimeter, ToMillimeters(initial)),
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        AutomationProperties.SetAutomationId(box, id);
        return box;
    }

    private static double ToMillimeters(int units) => Math.Round(units / UnitsPerMillimeter, 2);
    private static int ReadOffset(NumberBox box, int original) => box.Value == ToMillimeters(original)
        ? original : (int)Math.Round(box.Value * UnitsPerMillimeter, MidpointRounding.AwayFromZero);
}
