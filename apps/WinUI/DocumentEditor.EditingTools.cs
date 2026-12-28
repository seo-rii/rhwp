using System.Diagnostics;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

/// <summary>표 도구·개체 배치·스타일·메모·구역 설정 화면이 함께 쓰는 부분.</summary>
public sealed partial class DocumentEditor
{
    private const double UnitsPerMillimeter = 7200 / 25.4;
    private NativeEditingTools editingTools = NativeEditingTools.None;

    private async Task LoadEditingToolsAsync()
    {
        try
        {
            NativeEditingTools tools = await worker.ReadEditingToolsAsync(CancellationToken.None);
            if (closing)
                return;
            editingTools = tools;
            if (tools.Tables)
                AddTableTools();
            if (tools.Objects)
                AddObjectArrangeMenu();
            if (tools.Styles)
                AddStyleMenu();
            if (tools.Memos)
                AddMemoMenu();
            if (tools.Sections)
                AddSectionMenu();
            RefreshButtons();
            RefreshTableToolbar();
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
        }
    }

    private void RefreshEditingTools(bool available)
    {
        RefreshObjectArrange(available);
        RefreshStyleMenu(available);
        RefreshMemoMenu(available);
        RefreshSectionMenu(available);
    }

    private static void InsertAfter(IList<MenuFlyoutItemBase> items, MenuFlyoutItemBase place,
        params MenuFlyoutItemBase[] added)
    {
        int index = items.IndexOf(place) + 1;
        foreach (MenuFlyoutItemBase item in added)
            items.Insert(index++, item);
    }

    /// <summary>창에서 정한 편집을 그 문서가 그대로일 때만 보낸다. 커서는 있던 자리에 둔다.</summary>
    private async Task ApplyToolEditAsync(DocumentTarget target, Func<DocumentTarget, Task<EditResult>>? edit)
    {
        if (edit is null || !DocumentActionsAvailable)
            return;
        await EnqueueDirectEdit(async () =>
        {
            if (page is not { } current || current.Target != target ||
                !await EnsureStoryEditingAsync(current, isHeader: true))
                return;
            EditResult result = await edit(target);
            if (!result.Outcome.DocumentChanged)
                return;
            await RefreshEditedPageAsync(current, result);
            if (directEditing)
                await UpdateDirectGeometryAsync(followCaret: false, focus: true);
        });
    }

    private static NumberBox ToolNumberBox(string label, string id, double value, double minimum, double maximum,
        double step = 1)
    {
        var box = new NumberBox
        {
            Header = label, Minimum = minimum, Maximum = maximum, SmallChange = step, LargeChange = step * 10,
            Value = Math.Clamp(value, minimum, maximum), MinWidth = 120,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };
        AutomationProperties.SetAutomationId(box, id);
        return box;
    }

    private static ComboBox ToolChoice(string label, string id, IEnumerable<string> choices, int selected)
    {
        var choice = new ComboBox
        {
            Header = label, ItemsSource = choices.ToArray(), SelectedIndex = selected,
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(choice, id);
        return choice;
    }

    private static CheckBox ToolCheck(string label, string id, bool value)
    {
        var check = new CheckBox { Content = label, IsChecked = value };
        AutomationProperties.SetAutomationId(check, id);
        return check;
    }

    private static TextBox ToolText(string label, string id, string value, int limit)
    {
        var text = new TextBox { Header = label, Text = value, MaxLength = limit };
        AutomationProperties.SetAutomationId(text, id);
        return text;
    }

    private static Button ToolButton(string label, string id, Action click)
    {
        var button = new Button { Content = label };
        AutomationProperties.SetAutomationId(button, id);
        button.Click += (_, _) => click();
        return button;
    }

    private static double Millimeters(double units) => Math.Round(units / UnitsPerMillimeter, 2);
    private static int Units(double millimeters) => (int)Math.Round(millimeters * UnitsPerMillimeter);
    private static bool IsNumber(params NumberBox[] boxes) => boxes.All(box => double.IsFinite(box.Value));
}
