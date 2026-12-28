using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private async Task ShowShapePropertiesAsync(ShapeContext context)
    {
        await SettleDirectInputAsync();
        bool Current() => ReferenceEquals(selectedShape, context) && IsCurrentShape(context);
        if (!DocumentActionsAvailable || !worker.ShapePropertiesAvailable || !Current())
            return;
        try
        {
            var token = CancellationToken.None;
            NativeShapeDetails? details = await worker.GetShapeDetailsAsync(context.Page.Target, context.Shape.Address, token);
            if (details is null || !DocumentActionsAvailable || !Current())
                return;
            var patch = new Dictionary<string, object>();
            JsonElement currentValues = details.Properties;
            LivePropertyInputs? liveInputs = null;
            var form = BuildShapeForm(details, patch, () => currentValues, () => liveInputs?.Changed());
            await ShowLiveObjectPropertiesAsync("도형 속성", form.Fields, 660, details.Editable, Current, async () =>
            {
                if (form.Apply?.Invoke() != true || patch.Count == 0) return;
                await EnsureShapeEditSessionAsync(context, details, token);
                EditResult edit = await worker.UpdateShapeObjectAsync(context.Page.Target, details.Address, patch, token);
                if (!edit.Outcome.DocumentChanged) return;
                await RefreshEditedPageAsync(context.Page, edit);
                if (page is not { PageCount: > 0 } updated || updated.Target != edit.Target) return;
                var sheet = updated with { Page = Math.Min(context.Page.Page, updated.PageCount - 1) };
                var latest = await worker.GetShapeDetailsAsync(edit.Target, details.Address, token);
                if (latest is null) { CancelObjectPropertiesForTabTransfer(); return; }
                currentValues = latest.Properties;
                CaretBounds b = context.Shape.Bounds;
                var hit = await worker.GetDrawingObjectAtAsync(sheet, b.X + b.Width / 2, b.Y + b.Height / 2,
                    includePictures: false, token);
                // Keep the exact object address when an edit moves it off this sheet. Only
                // draw the selection rectangle for bounds verified at this revision.
                context = hit?.Shape is { } found && details.Address.Matches(found.Address)
                    ? new(sheet, found) : new(sheet, context.Shape, BoundsKnown: false);
                SelectShapeObject(context, preservePointer: false);
            }, inputs => { liveInputs = inputs; inputs.Watch(form.Fields); });
        }
        catch (Exception error)
        {
            if (!closing)
                StatusText.Text = "도형 속성을 적용할 수 없습니다. " + error.Message;
        }
        finally
        {
            if (!closing && DocumentActionsAvailable && dragPointer is null)
                RestorePageEditFocus();
        }
    }

    private ObjectPropertiesForm BuildShapeForm(NativeShapeDetails details, Dictionary<string, object> patch, Func<JsonElement> currentValues, Action changed)
    {
        JsonElement data = details.Properties;
        var inputs = new List<Func<bool>>();
        var root = new StackPanel { Spacing = 8 };
        var validation = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(validation, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(root, "ShapeObjectProperties");
        bool editing = details.Editable;
        const double unitsPerMm = 7200.0 / 25.4;
        var initialPlacement = new NativeObjectPlacement(Flag("treatAsChar"), Text("horzRelTo", "Para"),
            Text("horzAlign", "Left"), (int)Number("horzOffset", 0), Text("vertRelTo", "Para"), Text("vertAlign", "Top"),
            (int)Number("vertOffset", 0), Text("textWrap", "Square"), Flag("allowOverlap"));
        var placement = new ObjectPlacementEditor(initialPlacement, editing, prefix: "Shape");
        root.Children.Add(placement.Content);

        var size = Section("크기", expanded: true);
        bool fixedSize = Flag("sizeProtect");
        long maxSize = shapeLimits?.MaximumSize ?? int.MaxValue;
        var width = Numeric(size, "너비(mm)", "width", 1, 1, maxSize, unitsPerMm);
        var height = Numeric(size, "높이(mm)", "height", 1, 1, maxSize, unitsPerMm);
        var protect = new CheckBox { Content = "크기 고정", IsChecked = fixedSize, IsEnabled = editing };
        AutomationProperties.SetAutomationId(protect, "ShapeSizeProtect");
        void EnableSize() => width.IsEnabled = height.IsEnabled = editing && protect.IsChecked != true;
        protect.Checked += (_, _) => EnableSize();
        protect.Unchecked += (_, _) => EnableSize();
        EnableSize();
        size.Children.Add(protect);
        inputs.Add(() => Add("sizeProtect", protect.IsChecked == true, fixedSize));
        AddMargins(Section("바깥 여백"), "outerMargin");

        if (Has("lineType"))
        {
            var line = Section("선");
            Index(line, "선 종류", "lineType", 1, 0, ["없음", "실선", "파선", "점선", "일점쇄선", "이점쇄선",
                "긴 파선", "원형 점선", "이중선", "가는 선·굵은 선", "굵은 선·가는 선", "삼중선", "물결선", "이중 물결선",
                "굵은 입체선", "굵은 입체선 반전", "가는 입체선", "가는 입체선 반전"]);
            Numeric(line, "굵기(mm)", "borderWidth", 0, 0, int.MaxValue, unitsPerMm);
            AddColor(line, "선 색", "borderColor", 0);
            Numeric(line, "투명도(%)", "lineAlpha", 0, 0, 255, 2.55);
        }
        if (Has("fillType"))
        {
            var fill = Section("채우기");
            string initialFill = Text("fillType", "none");
            ComboBox mode = Strings(fill, "채우기 종류", "fillType", initialFill,
                [("none", "없음"), ("solid", "색과 무늬"), ("gradient", "그러데이션"), ("image", "그림")]);
            string Mode() => mode.SelectedItem is ComboBoxItem { Tag: string kind } ? kind : initialFill;
            var solid = new StackPanel { Spacing = 8 };
            fill.Children.Add(solid);
            AddColor(solid, "바탕색", "fillBgColor", 0xffffff, () => Mode() == "solid", () => CurrentFill() != "solid");
            AddColor(solid, "무늬 색", "fillPatColor", 0, () => Mode() == "solid", () => CurrentFill() != "solid");
            Index(solid, "무늬", "fillPatType", -1, -1,
                ["없음", "가로줄", "세로줄", "오른쪽 올라가는 줄", "오른쪽 내려가는 줄", "격자", "대각 격자"],
                () => Mode() == "solid", () => CurrentFill() != "solid");

            var gradient = new StackPanel { Spacing = 8 };
            fill.Children.Add(gradient);
            Index(gradient, "유형", "gradientType", 1, 1, ["선형", "원형", "원뿔형", "사각형"],
                () => Mode() == "gradient", () => CurrentFill() != "gradient");
            Numeric(gradient, "기울기(°)", "gradientAngle", 0, 0, 360, active: () => Mode() == "gradient");
            Numeric(gradient, "가로 중심(%)", "gradientCenterX", 50, 0, 100, active: () => Mode() == "gradient",
                force: () => CurrentFill() != "gradient");
            Numeric(gradient, "세로 중심(%)", "gradientCenterY", 50, 0, 100, active: () => Mode() == "gradient",
                force: () => CurrentFill() != "gradient");
            Numeric(gradient, "번짐(%)", "gradientBlur", 0, 0, 100, active: () => Mode() == "gradient");

            var image = new StackPanel { Spacing = 8 };
            fill.Children.Add(image);
            Numeric(image, "문서 안의 그림 번호", "imageBinDataId", 0, 1, ushort.MaxValue, active: () => Mode() == "image",
                force: () => CurrentFill() != "image");
            Strings(image, "그림 배치", "imageFillMode", Text("imageFillMode", "fitToSize"),
                [("fitToSize", "크기에 맞춤"), ("zoom", "비율에 맞춤"), ("total", "전체"), ("tileAll", "바둑판식"),
                 ("tileHorzTop", "가로 바둑판식 위"), ("tileHorzBottom", "가로 바둑판식 아래"),
                 ("tileVertLeft", "세로 바둑판식 왼쪽"), ("tileVertRight", "세로 바둑판식 오른쪽"),
                 ("center", "가운데"), ("centerTop", "위 가운데"), ("centerBottom", "아래 가운데"),
                 ("leftCenter", "왼쪽 가운데"), ("leftTop", "왼쪽 위"), ("leftBottom", "왼쪽 아래"),
                 ("rightCenter", "오른쪽 가운데"), ("rightTop", "오른쪽 위"), ("rightBottom", "오른쪽 아래"),
                 ("none", "없음")], () => Mode() == "image", () => CurrentFill() != "image");
            Numeric(image, "밝기", "imageBrightness", 0, -100, 100, active: () => Mode() == "image");
            Numeric(image, "대비", "imageContrast", 0, -100, 100, active: () => Mode() == "image");
            Index(image, "그림 효과", "imageEffect", 0, 0, ["원래 그림", "회색조", "흑백", "워터마크"], () => Mode() == "image");

            NumberBox alpha = Numeric(fill, "투명도(%)", "fillAlpha", 0, 0, 255, 2.55, () => Mode() != "none");
            void UpdateFill()
            {
                solid.Visibility = Mode() == "solid" ? Visibility.Visible : Visibility.Collapsed;
                gradient.Visibility = Mode() == "gradient" ? Visibility.Visible : Visibility.Collapsed;
                image.Visibility = Mode() == "image" ? Visibility.Visible : Visibility.Collapsed;
                alpha.Visibility = Mode() == "none" ? Visibility.Collapsed : Visibility.Visible;
            }
            mode.SelectionChanged += (_, _) => UpdateFill();
            UpdateFill();
        }
        if (Has("tbVerticalAlign"))
        {
            var text = Section("글상자");
            AddMargins(text, "tbMargin");
            Strings(text, "글의 세로 정렬", "tbVerticalAlign", Text("tbVerticalAlign", "Top"),
                [("Top", "위"), ("Center", "가운데"), ("Bottom", "아래")]);
        }
        root.Children.Add(validation);
        return new ObjectPropertiesForm(root, editing ? Read : null);

        bool Read()
        {
            patch.Clear();
            validation.Text = "";
            if (placement.Read() is not { } value)
                return Fail("배치 위치를 확인하세요.");
            Add("treatAsChar", value.TreatAsChar, initialPlacement.TreatAsChar);
            Add("textWrap", value.TextWrap, initialPlacement.TextWrap);
            Add("allowOverlap", value.AllowOverlap, initialPlacement.AllowOverlap);
            Add("vertRelTo", value.VertRelTo, initialPlacement.VertRelTo);
            Add("horzRelTo", value.HorzRelTo, initialPlacement.HorzRelTo);
            Add("vertAlign", value.VertAlign, initialPlacement.VertAlign);
            Add("horzAlign", value.HorzAlign, initialPlacement.HorzAlign);
            Add("vertOffset", value.VertOffset, initialPlacement.VertOffset);
            Add("horzOffset", value.HorzOffset, initialPlacement.HorzOffset);
            return inputs.All(read => read());
        }

        string? CurrentFill() => currentValues().TryGetProperty("fillType", out var fill) ? fill.GetString() : null;
        bool Has(string key) => data.TryGetProperty(key, out _);
        bool Flag(string key) => data.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.True;
        string Text(string key, string fallback) => data.TryGetProperty(key, out JsonElement v) &&
            v.ValueKind == JsonValueKind.String ? v.GetString()! : fallback;
        long Number(string key, long fallback) => data.TryGetProperty(key, out JsonElement v) &&
            v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long initial) ? initial : fallback;
        bool Add<T>(string key, T value, T initial, bool always = false) where T : notnull
        {
            T previous = currentValues().TryGetProperty(key, out var current) && current.ValueKind is not JsonValueKind.Null
                ? current.Deserialize<T>()! : initial;
            if (always || !EqualityComparer<T>.Default.Equals(value, previous))
                patch[key] = value;
            return true;
        }
        bool Fail(string message) { validation.Text = message; return false; }

        StackPanel Section(string title, bool expanded = false)
        {
            var children = new StackPanel { Spacing = 8 };
            root.Children.Add(new Expander { Header = title, Content = children, IsExpanded = expanded,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
            return children;
        }

        NumberBox Numeric(StackPanel parent, string title, string key, long fallback, long min, long max,
            double unit = 1, Func<bool>? active = null, Func<bool>? force = null)
        {
            long initial = Number(key, fallback);
            bool hasInitial = Has(key) || (initial >= min && initial <= max);
            var field = new NumberBox { Header = title, Minimum = Math.Min(min, initial) / unit,
                Maximum = Math.Max(max, initial) / unit, IsEnabled = editing,
                Value = hasInitial ? initial / unit : double.NaN, SmallChange = unit > 1 ? 0.1 : 1,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            AutomationProperties.SetAutomationId(field, "Shape-" + key);
            parent.Children.Add(field);
            inputs.Add(() =>
            {
                if (active?.Invoke() == false)
                    return true;
                if (hasInitial && field.Value == initial / unit)
                    return Add(key, initial, initial, force?.Invoke() == true);
                if (!double.IsFinite(field.Value) || field.Value < min / unit || field.Value > max / unit)
                    return Fail(title + " 값을 확인하세요.");
                long value = (long)Math.Round(field.Value * unit, MidpointRounding.AwayFromZero);
                return Add(key, value, initial, force?.Invoke() == true);
            });
            return field;
        }

        void AddMargins(StackPanel panel, string prefix)
        {
            foreach (var (side, title) in new[] { ("Left", "왼쪽"), ("Right", "오른쪽"), ("Top", "위"), ("Bottom", "아래") })
                Numeric(panel, title + " 여백(mm)", prefix + side, 0, short.MinValue, short.MaxValue, unitsPerMm);
        }

        ComboBox Strings(StackPanel panel, string title, string key, string initial, (string Key, string Label)[] choices,
            Func<bool>? active = null, Func<bool>? force = null) =>
            Choice(panel, title, key, initial, choices, active, force);

        void Index(StackPanel panel, string title, string key, int fallback, int first, string[] labels,
            Func<bool>? active = null, Func<bool>? force = null) =>
            Choice(panel, title, key, Number(key, fallback),
                labels.Select((label, i) => (Value: (long)(first + i), Label: label)), active, force);

        ComboBox Choice<T>(StackPanel panel, string title, string key, T initial, IEnumerable<(T Value, string Label)> choices,
            Func<bool>? active, Func<bool>? force) where T : notnull
        {
            var box = new ComboBox { Header = title, IsEnabled = editing, HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var (value, label) in choices)
                box.Items.Add(new ComboBoxItem { Content = label, Tag = value });
            var selected = box.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, initial));
            if (selected is null)
                box.Items.Add(selected = new ComboBoxItem { Content = initial.ToString(), Tag = initial });
            box.SelectedItem = selected;
            AutomationProperties.SetAutomationId(box, "Shape-" + key);
            panel.Children.Add(box);
            inputs.Add(() => active?.Invoke() == false || (box.SelectedItem is ComboBoxItem { Tag: T value }
                ? Add(key, value, initial, force?.Invoke() == true) : Fail(title + " 값을 선택하세요.")));
            return box;
        }

        void AddColor(StackPanel panel, string title, string key, int fallback, Func<bool>? active = null, Func<bool>? force = null)
        {
            int initial = (int)(Number(key, fallback) & 0xffffff);
            var color = Color.FromArgb(255, (byte)initial, (byte)(initial >> 8), (byte)(initial >> 16));
            var text = new TextBox { Header = title, Text = FormatCharacterColor(color), MaxLength = 7, IsEnabled = editing };
            AutomationProperties.SetAutomationId(text, "Shape-" + key);
            var choose = new Button { Content = title + " 선택…", IsEnabled = editing };
            choose.Click += (_, _) =>
            {
                var picker = new ColorPicker { IsAlphaEnabled = false, IsMoreButtonVisible = false };
                if (TryParseCharacterColor(text.Text, out var current))
                    picker.Color = current;
                var flyout = new Flyout();
                PropertyColourPicker.Connect(flyout, picker, next => { text.Text = FormatCharacterColor(next); changed(); });
                flyout.Content = picker;
                flyout.ShowAt(choose);
            };
            panel.Children.Add(text);
            panel.Children.Add(choose);
            inputs.Add(() =>
            {
                if (active?.Invoke() == false)
                    return true;
                if (!TryParseCharacterColor(text.Text, out Color value))
                    return Fail(title + " 값을 #RRGGBB 형식으로 입력하세요.");
                int next = value.R | value.G << 8 | value.B << 16;
                // HWP also uses high COLORREF bits (for example automatic colours).
                // Editing another field must keep those original bits intact.
                int previous = currentValues().TryGetProperty(key, out var raw) && raw.TryGetInt64(out long full)
                    ? (int)(full & 0xffffff) : initial;
                if (next != previous || force?.Invoke() == true) patch[key] = next;
                return true;
            });
        }
    }
}
