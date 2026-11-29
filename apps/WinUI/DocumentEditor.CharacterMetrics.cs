using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private bool characterMetricsAvailable;

    private async void OnCharacterMetricsClicked(object sender, RoutedEventArgs args)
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
        CharacterMetricChanges[]? changes;
        editorBusy = true;
        RefreshButtons();
        try
        {
            NativeSelectionFormatting? value = await worker.GetSelectionFormattingAsync(context.Target,
                context.FontGeneration, context.Selection, CancellationToken.None, CurrentCellFormatTarget);
            if (value?.Metrics is not { Length: 7 } metrics)
                throw new InvalidDataException("Native 글자 모양을 읽을 수 없습니다.");
            changes = await ShowCharacterMetricsAsync(metrics);
        }
        catch (Exception error)
        {
            StatusText.Text = "글자 모양을 열 수 없습니다. " + error.Message;
            return;
        }
        finally
        {
            editorBusy = false;
            RefreshButtons();
        }

        if (changes is { } values)
            await QueueFormattingAsync(false, (document, _, cells) =>
                worker.SetCharacterMetricsAsync(document.Target, values, CancellationToken.None, cells), context);
        RestorePageEditFocus();
    }

    private async Task<CharacterMetricChanges[]?> ShowCharacterMetricsAsync(NativeCharacterMetricsValue[] metrics)
    {
        var language = new ComboBox { Header = "적용 언어", HorizontalAlignment = HorizontalAlignment.Stretch,
            Items = { "대표", "한글", "영문", "한자", "일어", "외국어", "기호", "사용자" },
            SelectedIndex = (SelectedFontLanguage ?? -1) + 1 };
        AutomationProperties.SetAutomationId(language, "CharacterMetricsLanguage");
        var ratio = MetricBox("장평(%)", "CharacterWidthRatio", 50, 200);
        var spacing = MetricBox("자간(%)", "CharacterSpacing", -50, 50);
        var relativeSize = MetricBox("상대 크기(%)", "CharacterRelativeSize", 10, 250);
        var offset = MetricBox("글자 위치(%)", "CharacterVerticalOffset", -100, 100);
        NumberBox[] boxes = [ratio, spacing, relativeSize, offset];
        double[] displayed = new double[boxes.Length];
        var changes = Enumerable.Repeat(new CharacterMetricChanges(), 7).ToArray();
        int active = language.SelectedIndex;

        void ReadDraft()
        {
            int? Changed(int index)
            {
                NumberBox box = boxes[index];
                double value = box.Value;
                return double.IsFinite(value) && value >= box.Minimum && value <= box.Maximum &&
                    value == Math.Truncate(value) && !value.Equals(displayed[index]) ? (int)value : null;
            }
            var draft = new CharacterMetricChanges(Changed(0), Changed(1), Changed(2), Changed(3));
            for (int slot = 0; slot < changes.Length; slot++)
            {
                if (active != 0 && active != slot + 1)
                    continue;
                CharacterMetricChanges previous = changes[slot];
                changes[slot] = new CharacterMetricChanges(draft.Ratio ?? previous.Ratio,
                    draft.Spacing ?? previous.Spacing, draft.RelativeSize ?? previous.RelativeSize,
                    draft.Offset ?? previous.Offset);
            }
        }

        void DisplayDraft()
        {
            double Value(Func<NativeCharacterMetricsValue, NativeFormattingValue<int>> read,
                Func<CharacterMetricChanges, int?> pending)
            {
                double ReadSlot(int slot) => pending(changes[slot]) is int value ? value :
                    read(metrics[slot]) is { Kind: "uniform", Value: int uniform } ? uniform : double.NaN;
                if (active > 0)
                    return ReadSlot(active - 1);
                double first = ReadSlot(0);
                return Enumerable.Range(1, 6).All(slot => first.Equals(ReadSlot(slot))) ? first : double.NaN;
            }
            displayed[0] = Value(metric => metric.Ratio, pending => pending.Ratio);
            displayed[1] = Value(metric => metric.Spacing, pending => pending.Spacing);
            displayed[2] = Value(metric => metric.RelativeSize, pending => pending.RelativeSize);
            displayed[3] = Value(metric => metric.Offset, pending => pending.Offset);
            for (int i = 0; i < boxes.Length; ++i)
                boxes[i].Value = displayed[i];
        }

        language.SelectionChanged += (_, _) =>
        {
            ReadDraft();
            active = language.SelectedIndex;
            DisplayDraft();
        };
        DisplayDraft();
        var form = new StackPanel { Spacing = 8, Children = { language, ratio, spacing, relativeSize, offset } };
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = "언어별 장평·자간", RequestedTheme = Root.ActualTheme,
            Content = form,
            PrimaryButtonText = "적용", CloseButtonText = "취소", DefaultButton = ContentDialogButton.Primary };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (boxes.Any(box => double.IsFinite(box.Value) && box.Value != Math.Truncate(box.Value)))
                args.Cancel = true;
            else
                ReadDraft();
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary &&
            changes.Any(change => change != new CharacterMetricChanges()) ? changes : null;
    }

    private static NumberBox MetricBox(string label, string id, int minimum, int maximum)
    {
        var box = new NumberBox { Header = label, Minimum = minimum, Maximum = maximum, SmallChange = 1,
            PlaceholderText = "혼합", SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        AutomationProperties.SetAutomationId(box, id);
        return box;
    }
}
