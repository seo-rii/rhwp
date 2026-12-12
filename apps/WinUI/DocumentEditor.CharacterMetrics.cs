using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private bool characterMetricsAvailable;

    private async void OnCharacterMetricsClicked(object sender, RoutedEventArgs args) => await ShowCharacterMetricsAsync();

    private async Task ShowCharacterMetricsAsync()
    {
        if (textShapeAvailable)
        {
            await ShowTextShapeAsync(paragraph: false, languages: true);
            return;
        }
        await SettleDirectInputAsync();
        if (!characterMetricsAvailable || !DocumentActionsAvailable ||
            !TryGetFormattingSelection(false, out PageInfo? requested, out TextSelection? selection))
            return;

        var context = new FormattingContext(requested.Target, requested.FontGeneration, selection, selectedTableCells);
        try
        {
            var token = CancellationToken.None;
            var formatting = await worker.GetSelectionFormattingAsync(context.Target, context.FontGeneration,
                context.Selection, token, CurrentCellFormatTarget);
            if (formatting?.Metrics is not { Length: 7 } metrics) return;
            var language = new ComboBox { Header = "언어", HorizontalAlignment = HorizontalAlignment.Stretch,
                Items = { "대표", "한글", "영문", "한자", "일어", "외국어", "기호", "사용자" },
                SelectedIndex = (SelectedFontLanguage ?? -1) + 1 };
            AutomationProperties.SetAutomationId(language, "CharacterMetricsLanguage");
            NumberBox[] boxes = [MetricBox("장평 (%)", "CharacterWidthRatio", 50, 200),
                MetricBox("자간 (%)", "CharacterSpacing", -50, 50), MetricBox("상대 크기 (%)", "CharacterRelativeSize", 10, 250),
                MetricBox("글자 위치 (%)", "CharacterVerticalOffset", -100, 100)];
            var panel = new StackPanel { Spacing = 8, Children = { language } };
            foreach (var box in boxes) panel.Children.Add(box);
            var values = metrics.Select(metric => new[] { metric.Ratio, metric.Spacing, metric.RelativeSize, metric.Offset }
                .Select(v => v.Kind == "uniform" ? (double)v.Value : double.NaN).ToArray()).ToArray();
            var edits = new Queue<CharacterMetricChanges[]>();
            bool painting = false;
            LivePropertyInputs? inputs = null;
            void Display()
            {
                painting = true;
                int slot = language.SelectedIndex - 1;
                for (int i = 0; i < boxes.Length; i++)
                    boxes[i].Value = slot >= 0 ? values[slot][i] : values.All(v => v[i].Equals(values[0][i])) ? values[0][i] : double.NaN;
                painting = false;
            }
            language.SelectionChanged += (_, _) => Display();
            Display();
            for (int i = 0; i < boxes.Length; i++)
            {
                int field = i;
                boxes[i].ValueChanged += (box, _) =>
                {
                    double value = box.Value;
                    if (painting || !double.IsFinite(value) || value != Math.Truncate(value)) return;
                    var change = new CharacterMetricChanges();
                    int chosen = (int)value;
                    change = field switch { 0 => change with { Ratio = chosen }, 1 => change with { Spacing = chosen },
                        2 => change with { RelativeSize = chosen }, _ => change with { Offset = chosen } };
                    var slots = Enumerable.Repeat(new CharacterMetricChanges(), 7).ToArray();
                    for (int slot = 0; slot < 7; slot++)
                    {
                        if (language.SelectedIndex != 0 && language.SelectedIndex != slot + 1 || values[slot][field] == chosen) continue;
                        slots[slot] = change;
                        values[slot][field] = chosen;
                    }
                    if (slots.Any(entry => entry == change)) { edits.Enqueue(slots); inputs?.Changed(); }
                };
            }
            bool Current() => TryGetFormattingSelection(false, out var active, out var range) && context.Matches(active, range, selectedTableCells);
            await ShowLiveObjectPropertiesAsync("언어별 장평·자간", panel, 490, true, Current, async () =>
            {
                while (edits.TryDequeue(out var patch) && Current() && page is { } current)
                {
                    var block = selectedTableCells;
                    var cells = CurrentCellFormatTarget;
                    if (cells is not null) await EnsureCellFormattingEditorAsync(current, cells);
                    var edit = await worker.SetCharacterMetricsAsync(current.Target, patch, token, cells);
                    formattingRead?.Cancel();
                    lastFormattingContext = null;
                    if (edit.Outcome.DocumentChanged)
                    {
                        await RefreshEditedPageAsync(current, edit);
                        if (block is not null) await RestoreFormattedCellBlockAsync(block, edit.Target);
                        else await UpdateDirectGeometryAsync(followCaret: false, focus: false);
                    }
                    if (TryGetFormattingSelection(false, out var fresh, out var range) && fresh.Target == edit.Target &&
                        SamePosition(range.Anchor, context.Selection.Anchor) && SamePosition(range.Focus, context.Selection.Focus))
                        context = new(fresh.Target, fresh.FontGeneration, range, selectedTableCells);
                    RefreshFormattingActions();
                }
            }, observer => inputs = observer, window: true);
        }
        catch (Exception error) { if (!closing) StatusText.Text = "글자 모양을 열 수 없습니다. " + error.Message; }
    }

    private static NumberBox MetricBox(string label, string id, int minimum, int maximum)
    {
        var box = new NumberBox { Header = label, Minimum = minimum, Maximum = maximum, SmallChange = 1,
            PlaceholderText = "혼합", SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        AutomationProperties.SetAutomationId(box, id);
        return box;
    }
}
