using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace Rhwp.WinUI;

/// <summary>개체 묶기·풀기, 앞뒤 순서, 캡션과 차트 데이터.</summary>
public sealed partial class DocumentEditor
{
    /// <summary>고른 개체 하나. Bounds는 지금 쪽에서 확인한 자리, Source는 고를 때 쓴 문맥이다.</summary>
    private sealed record ObjectChoice(PageInfo Page, NativePictureAddress Address, CaretBounds? Bounds, object? Source)
    {
        public bool Same(ObjectChoice other) => Page.Target == other.Page.Target && Address.Matches(other.Address);
    }

    private const string ObjectsChosenStatus = "개체 여러 개 선택됨";
    private List<ObjectChoice> groupedObjects = [];
    private readonly Dictionary<string, MenuFlyoutItem> arrangeItems = [];
    private MenuFlyoutSubItem? arrangeMenu;
    private ObjectChoice? arrangeChoice;
    private NativeObjectState? arrangeState;

    private void AddObjectArrangeMenu()
    {
        arrangeMenu = new MenuFlyoutSubItem { Text = "개체 배치", IsEnabled = false };
        AutomationProperties.SetAutomationId(arrangeMenu, "ObjectArrangeMenu");
        foreach (var (name, label) in ObjectCommands)
        {
            if (label.Length == 0)
            {
                arrangeMenu.Items.Add(new MenuFlyoutSeparator());
                continue;
            }
            MenuFlyoutItem item = StoryMenuItem(label, "Object-" + name, async () =>
            {
                if (name == "group")
                    await GroupObjectsAsync();
                else if (arrangeChoice is { } choice && arrangeState is { } state && ChosenObject()?.Same(choice) == true)
                    await RunObjectCommandAsync(name, choice, state);
            });
            arrangeItems[name] = item;
            arrangeMenu.Items.Add(item);
        }
        InsertAfter(FormattingMenu.Items, FormatObjectPropertiesMenuItem, arrangeMenu);
    }

    private static readonly (string Name, string Label)[] ObjectCommands =
    [
        ("front", "맨 앞으로"), ("forward", "앞으로"), ("backward", "뒤로"), ("back", "맨 뒤로"), ("", ""),
        ("group", "개체 묶기"), ("ungroup", "개체 풀기"), ("", ""),
        ("caption", "캡션 넣기"), ("captionLayout", "캡션 위치·크기…"), ("removeCaption", "캡션 지우기"), ("", ""),
        ("chartData", "차트 데이터…"),
    ];

    private static bool AllowsObjectCommand(string name, NativeObjectState state) => name switch
    {
        "front" or "forward" or "backward" or "back" => state.CanOrder,
        "ungroup" => state.CanUngroup,
        "caption" or "captionLayout" => state.CanCaption,
        "removeCaption" => state is { CanCaption: true, Caption: not null },
        "chartData" => state is { Editable: true, Chart: not null },
        _ => false,
    };

    private ObjectChoice? ChosenObject()
    {
        if (selectedShape is { } shape && IsCurrentShape(shape))
            return Choice(shape);
        if (selectedPicture is { } picture && IsCurrentPicture(picture))
            return Choice(picture);
        if (selectedEquation is { } equation && IsCurrentEquation(equation))
            return Choice(equation);
        return selectedTable is { Context: var table } && IsCurrentTablePage(table.Page) ? Choice(table) : null;
    }

    private static ObjectChoice Choice(ShapeContext context)
    {
        NativeDrawingShapeAddress address = context.Shape.Address;
        return new(context.Page, new(address.Section, address.Paragraph, address.Control, address.CellPath),
            context.BoundsKnown ? context.Shape.Bounds : null, context);
    }

    private static ObjectChoice Choice(PictureContext context) =>
        new(context.Page, context.Picture.Address, context.Picture.Bounds, context);

    private static ObjectChoice Choice(EquationContext context)
    {
        NativeEquationAddress address = context.Equation.Address;
        return new(context.Page, new(address.Section, address.Paragraph, address.Control), context.Equation.Bounds, context);
    }

    private static ObjectChoice Choice(TableContext context)
    {
        TableObjectAddress address = context.Table.Address;
        return new(context.Page, new(address.Section, address.Paragraph, address.Control), context.Table.Bounds, context);
    }

    private void RefreshObjectArrange(bool available)
    {
        if (arrangeMenu is null)
            return;
        ObjectChoice? chosen = ChosenObject();
        if (chosen is null)
            (arrangeChoice, arrangeState) = (null, null);
        else if (arrangeChoice?.Same(chosen) != true)
        {
            (arrangeChoice, arrangeState) = (chosen, null);
            _ = ReadObjectStateAsync(chosen);
        }
        foreach (var (name, item) in arrangeItems)
            item.IsEnabled = available && (name == "group" ? groupedObjects.Count > 1
                : arrangeState is { } state && AllowsObjectCommand(name, state));
        arrangeItems["caption"].Text = arrangeState?.Caption is null ? "캡션 넣기" : "캡션 글 편집";
        arrangeMenu.IsEnabled = arrangeItems.Values.Any(item => item.IsEnabled);
    }

    private async Task ReadObjectStateAsync(ObjectChoice chosen)
    {
        NativeObjectState? state = await TryReadAsync(async () =>
            await worker.GetObjectStateAsync(chosen.Page.Target, chosen.Address, CancellationToken.None));
        if (closing || !ReferenceEquals(arrangeChoice, chosen))
            return;
        arrangeState = state;
        RefreshObjectArrange(DocumentActionsAvailable);
        RefreshDocumentStatusBar(page);
    }

    private void AddObjectContextActions(MenuFlyout menu, ObjectChoice? choice, NativeObjectState? state)
    {
        if (groupedObjects.Count > 1)
        {
            menu.Items.Add(ContextAction("개체 묶기", "ContextObject-group", async (_, _) => await GroupObjectsAsync(), true));
            menu.Items.Add(new MenuFlyoutSeparator());
            return;
        }
        if (choice is null || state is null)
            return;
        var order = new MenuFlyoutSubItem { Text = "순서" };
        AutomationProperties.SetAutomationId(order, "ContextObjectOrder");
        bool added = false;
        foreach (var (name, label) in ObjectCommands)
        {
            if (!AllowsObjectCommand(name, state))
                continue;
            string text = name == "caption" && state.Caption is not null ? "캡션 글 편집" : label;
            var item = ContextAction(text, "ContextObject-" + name,
                async (_, _) => await RunObjectCommandAsync(name, choice, state), true);
            if (name is "front" or "forward" or "backward" or "back")
            {
                if (order.Items.Count == 0)
                    menu.Items.Add(order);
                order.Items.Add(item);
            }
            else menu.Items.Add(item);
            added = true;
        }
        if (state.CanGroup)
        {
            menu.Items.Add(ContextAction("함께 묶을 개체로 고르기", "ContextObjectAddToGroup", (_, _) =>
            {
                _ = EnqueueDirectEdit(() =>
                {
                    ShowGroupedObjects([choice]);
                    return Task.CompletedTask;
                });
            }, true, "Shift+클릭"));
            added = true;
        }
        if (state.CanDelete)
        {
            menu.Items.Add(ContextAction("개체 지우기", "ContextObjectDelete",
                async (_, _) => await DeleteDrawingAsync(choice), true, "Del"));
            added = true;
        }
        if (added)
            menu.Items.Add(new MenuFlyoutSeparator());
    }

    /// <summary>고른 도형·수식·차트·그림을 지운다. 잠근 개체는 엔진이 거절한 까닭을 보인다.</summary>
    private Task DeleteDrawingAsync(ObjectChoice choice) =>
        ArrangeObjectAsync(choice, new { kind = "delete", @object = choice.Address }, ObjectResult.Removed);

    private async Task RunObjectCommandAsync(string name, ObjectChoice choice, NativeObjectState state)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || page?.Target != choice.Page.Target)
            return;
        NativePictureAddress @object = choice.Address;
        switch (name)
        {
            case "caption":
                await ArrangeObjectAsync(choice, new { kind = "setCaption", @object }, ObjectResult.Caption);
                break;
            case "captionLayout":
                if (await RunReferenceDialogAsync(root => ShowCaptionDialogAsync(root, state.Caption?.Layout, @object)) is { } layout)
                    await ArrangeObjectAsync(choice, layout, ObjectResult.Caption);
                break;
            case "removeCaption":
                await ArrangeObjectAsync(choice, new { kind = "removeCaption", @object }, ObjectResult.Keep);
                break;
            case "ungroup":
                await ArrangeObjectAsync(choice, new { kind = "ungroup", @object }, ObjectResult.Leave);
                break;
            case "chartData" when state.Chart is { } chart:
                await EditChartDataAsync(choice, chart);
                break;
            default:
                await ArrangeObjectAsync(choice, new { kind = "order", @object, to = name }, ObjectResult.Keep);
                break;
        }
    }

    /// <summary>편집한 뒤 고를 것: 그 개체, 아무것도 안 고름, 캡션 글, 지운 자리의 본문.</summary>
    private enum ObjectResult { Keep, Leave, Caption, Removed }

    private Task ArrangeObjectAsync(ObjectChoice choice, object action, ObjectResult after) =>
        EnqueueDirectEdit(() => ArrangeObjectNowAsync(choice, action, after));

    private async Task ArrangeObjectNowAsync(ObjectChoice choice, object action, ObjectResult after)
    {
        if (page is not { } current || current.Target != choice.Page.Target ||
            !await EnsureStoryEditingAsync(current, isHeader: true))
            return;
        (EditResult edit, NativePictureAddress? moved) =
            await worker.ArrangeObjectsAsync(current.Target, action, CancellationToken.None);
        await RefreshEditedPageAsync(current, edit);
        if (after == ObjectResult.Caption)
        {
            ClearTableObjectSelection();
            ClearPictureObjectSelection();
            ClearShapeObjectSelection();
            ClearTableCellBlock();
            EmptyInputControl();
            directEditing = true;
            // 캡션은 표 셀이 아니므로 표 도구 모음을 띄우지 않는다.
            shapeTextOwner = new(choice.Address.Section, choice.Address.Paragraph, choice.Address.Control,
                choice.Address.CellPath);
            preferredX = null;
            await UpdateDirectGeometryAsync(followCaret: true, focus: true);
        }
        else if (after == ObjectResult.Keep && page is { PageCount: > 0 } live)
        {
            PageInfo sheet = live with { Page = Math.Min(choice.Page.Page, live.PageCount - 1) };
            switch (choice.Source)
            {
                case EquationContext equation:
                    SelectEquation(new(sheet, equation.Equation), preservePointer: false);
                    break;
                case TableContext table:
                    NativeTableObject kept = await worker.GetTableObjectAsync(sheet, table.Position, CancellationToken.None);
                    await SelectTableObjectAsync(new(sheet, table.Position, kept));
                    break;
                default:
                    await SelectArrangedObjectAsync(sheet, moved ?? choice.Address, choice.Bounds);
                    break;
            }
        }
        else if (after == ObjectResult.Removed)
        {
            ClearPictureObjectSelection();
            ClearShapeObjectSelection();
            preferredX = null;
            directEditing = true;
            await UpdateDirectGeometryAsync(followCaret: false, focus: true);
            RestorePageEditFocus();
            StatusText.Text = "개체를 지웠습니다.";
        }
        else
            RestorePageEditFocus();
    }

    private async Task SelectArrangedObjectAsync(PageInfo sheet, NativePictureAddress address, CaretBounds? bounds)
    {
        CancellationToken token = CancellationToken.None;
        if (await TryReadAsync(async () => await worker.GetPictureObjectAsync(sheet, address, token)) is { } picture)
        {
            SelectPictureObject(new(sheet, picture));
            return;
        }
        var shape = new NativeDrawingShapeAddress(address.Section, address.Paragraph, address.Control, address.CellPath);
        NativeDrawingShapeObject? found = null;
        if (bounds is { } at)
        {
            found = (await worker.GetDrawingObjectAtAsync(sheet, at.X + at.Width / 2, at.Y + at.Height / 2,
                includePictures: false, token))?.Shape;
            if (found is not null && !shape.Matches(found.Address))
                found = null;
        }
        // 다른 개체에 가려 자리를 확인하지 못해도 주소는 맞으므로 고른 상태로 둔다.
        SelectShapeObject(found is not null ? new(sheet, found)
            : new(sheet, new(shape, bounds ?? new(0, 0, 0, 0), ""), BoundsKnown: false), preservePointer: false);
    }

    // ----- 여러 개체 고르기 -----

    /// <summary>개체를 고른 채 Shift+클릭하면 함께 묶을 개체로 더하거나 뺀다.</summary>
    private bool TryAddGroupedObject(PageInfo sheet, Point location)
    {
        if (!editingTools.Objects || (groupedObjects.Count == 0 && selectedShape is null && selectedPicture is null))
            return false;
        _ = EnqueueDirectEdit(() => ToggleGroupedObjectAsync(sheet, location));
        return true;
    }

    private async Task ToggleGroupedObjectAsync(PageInfo sheet, Point location)
    {
        CancellationToken token = CancellationToken.None;
        if (page?.Target != sheet.Target ||
            await worker.GetDrawingObjectAtAsync(sheet, location.X, location.Y, includePictures: true, token) is not { } hit)
            return;
        ObjectChoice? added = hit.Shape is { } shape ? Choice(new ShapeContext(sheet, shape))
            : hit.Picture is { } picture ? Choice(new PictureContext(sheet, picture)) : null;
        if (added is null)
            return;
        List<ObjectChoice> chosen = groupedObjects.Count > 0 ? [.. groupedObjects]
            : ChosenObject() is { } first ? [first] : [];
        if (chosen.RemoveAll(item => item.Same(added)) == 0)
        {
            NativeObjectState? state = await TryReadAsync(async () =>
                await worker.GetObjectStateAsync(sheet.Target, added.Address, token));
            if (state is not { CanGroup: true } || chosen.Any(item => item.Address.Section != added.Address.Section))
            {
                StatusText.Text = "이 개체는 함께 묶을 수 없습니다.";
                return;
            }
            chosen.Add(added);
        }
        ShowGroupedObjects(chosen);
    }

    private void ShowGroupedObjects(List<ObjectChoice> chosen)
    {
        ClearPictureObjectSelection();
        DismissDirectEditor();
        ClearShapeObjectSelection();
        groupedObjects = chosen;
        DrawGroupedObjects();
        if (chosen.Count > 0)
            StatusText.Text = chosen.Count > 1 ? $"{ObjectsChosenStatus}: {chosen.Count}개"
                : "Shift+클릭으로 함께 묶을 개체를 더 고르세요.";
        RefreshDocumentStatusBar(page);
        RefreshObjectArrange(DocumentActionsAvailable);
        RestorePageEditFocus();
    }

    private void DrawGroupedObjects()
    {
        ShapeObjectOverlay.Children.Clear();
        if (groupedObjects.Count == 0)
            return;
        if (closing || page is not { } active || groupedObjects.Any(item => item.Page.Target != active.Target))
        {
            ClearGroupedObjects();
            return;
        }
        foreach (ObjectChoice item in groupedObjects)
        {
            if (item.Bounds is not { } bounds || continuousPages is not { } layout ||
                !layout.TryGet(item.Page.Page, out PagePlacement sheet))
                continue;
            var outline = new Rectangle
            {
                Stroke = (Brush)DirectEditOverlay.Resources["DirectSelectionBrush"], StrokeThickness = 2,
                StrokeDashArray = [4, 2],
                Width = Math.Max(4, bounds.Width * zoom), Height = Math.Max(4, bounds.Height * zoom),
            };
            Canvas.SetLeft(outline, (sheet.Left + bounds.X) * zoom);
            Canvas.SetTop(outline, (sheet.Top + bounds.Y) * zoom);
            ShapeObjectOverlay.Children.Add(outline);
        }
    }

    private void ClearGroupedObjects()
    {
        if (groupedObjects.Count == 0)
            return;
        groupedObjects = [];
        ShapeObjectOverlay.Children.Clear();
        StatusText.Text = "";
        RefreshObjectArrange(DocumentActionsAvailable);
    }

    private bool IsGroupedObjectAt(PageInfo sheet, Point location) => groupedObjects.Any(item =>
        item.Page.Target == sheet.Target && item.Page.Page == sheet.Page &&
        item.Bounds is { } bounds && ContainsContextPoint(bounds, location));

    private async Task GroupObjectsAsync()
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || groupedObjects.Count < 2 || page?.Target != groupedObjects[0].Page.Target)
            return;
        List<ObjectChoice> chosen = groupedObjects;
        CaretBounds[] parts = [.. chosen.Where(item => item.Page.Page == chosen[0].Page.Page).Select(item => item.Bounds).OfType<CaretBounds>()];
        CaretBounds? whole = null;
        if (parts.Length > 0)
        {
            double left = parts.Min(part => part.X), top = parts.Min(part => part.Y);
            whole = new(left, top, parts.Max(part => part.X + part.Width) - left, parts.Max(part => part.Y + part.Height) - top);
        }
        await ArrangeObjectAsync(chosen[0] with { Bounds = whole, Source = null },
            new { kind = "group", objects = chosen.Select(item => item.Address).ToArray() }, ObjectResult.Keep);
    }

    // ----- 캡션 -----

    private static async Task<object?> ShowCaptionDialogAsync(XamlRoot root, NativeCaptionLayout? existing,
        NativePictureAddress @object)
    {
        NativeCaptionLayout layout = existing ??
            new(NativeCaptionSide.Bottom, NativeCaptionAlign.Top, (uint)Units(30), (short)Units(3));
        NativeCaptionSide[] sides = [NativeCaptionSide.Top, NativeCaptionSide.Bottom, NativeCaptionSide.Left, NativeCaptionSide.Right];
        var side = new RadioButtons
        {
            Header = "위치", MaxColumns = 4, Items = { "위", "아래", "왼쪽", "오른쪽" }, SelectedIndex = Array.IndexOf(sides, layout.Side),
        };
        AutomationProperties.SetAutomationId(side, "CaptionSide");
        var align = ToolChoice("옆에 놓을 때 맞출 높이", "CaptionAlign", ["위", "가운데", "아래"], (int)layout.Align);
        var width = ToolNumberBox("옆에 놓을 때 너비 (mm)", "CaptionWidth", Millimeters(layout.Width), 1, 500);
        var spacing = ToolNumberBox("개체와의 간격 (mm)", "CaptionSpacing", Millimeters(layout.Spacing), 0, 100);
        var dialog = CreateReferenceDialog(root, "캡션 위치·크기",
            new StackPanel { Spacing = 12, MinWidth = 340, Children = { side, align, width, spacing } }, "적용");
        void Refresh()
        {
            align.IsEnabled = width.IsEnabled = side.SelectedIndex >= 2;
            dialog.IsPrimaryButtonEnabled = side.SelectedIndex >= 0 && IsNumber(width, spacing);
        }
        side.SelectionChanged += (_, _) => Refresh();
        width.ValueChanged += (_, _) => Refresh();
        spacing.ValueChanged += (_, _) => Refresh();
        Refresh();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return null;
        return new
        {
            kind = "setCaption", @object,
            layout = new NativeCaptionLayout(sides[side.SelectedIndex], (NativeCaptionAlign)align.SelectedIndex,
                Millimeters(layout.Width) == width.Value ? layout.Width : (uint)Units(width.Value),
                Millimeters(layout.Spacing) == spacing.Value ? layout.Spacing : (short)Units(spacing.Value)),
        };
    }

    // ----- 차트 데이터 -----

    private async Task EditChartDataAsync(ObjectChoice choice, uint chart)
    {
        NativeChartData? data = await TryReadAsync(async () =>
            await worker.GetChartDataAsync(choice.Page.Target, chart, CancellationToken.None));
        if (data is null)
        {
            StatusText.Text = "차트 데이터를 읽을 수 없습니다.";
            return;
        }
        if (await RunReferenceDialogAsync(root => ShowChartDataDialogAsync(root, chart, new ChartTable(data))) is { } action)
            await ArrangeObjectAsync(choice, action, ObjectResult.Keep);
    }

    private static async Task<object?> ShowChartDataDialogAsync(XamlRoot root, uint chart, ChartTable table)
    {
        int row = table.Rows - 1, column = Math.Max(0, table.Columns - 1);
        var grid = new Grid { RowSpacing = 4, ColumnSpacing = 4 };
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(note, "ChartDataNote");
        AutomationProperties.SetLiveSetting(note, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        Button Resize(string label, string id, Action change) => ToolButton(label, id, () =>
        {
            change();
            row = Math.Clamp(row, 0, table.Rows - 1);
            column = Math.Clamp(column, 0, table.Columns - 1);
            Rebuild();
        });
        // 마지막으로 고른 셀을 기준으로 더하고 뺀다.
        Button addRow = null!, removeRow = null!, addColumn = null!, removeColumn = null!;
        ContentDialog dialog = null!;
        addRow = Resize("아래에 항목 추가", "ChartAddItem", () => table.AddRow(row++));
        removeRow = Resize("항목 지우기", "ChartRemoveItem", () => table.RemoveRow(row));
        addColumn = Resize("오른쪽에 계열 추가", "ChartAddSeries", () => table.AddColumn(column++));
        removeColumn = Resize("계열 지우기", "ChartRemoveSeries", () => table.RemoveColumn(column));
        dialog = CreateReferenceDialog(root, "차트 데이터", new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new ScrollViewer
                {
                    Content = grid, MaxHeight = 400, Padding = new Thickness(0, 0, 12, 12), HorizontalScrollMode = ScrollMode.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { addRow, removeRow, addColumn, removeColumn } },
                note,
            },
        }, "적용");
        dialog.Resources["ContentDialogMaxWidth"] = 960d;

        void Check()
        {
            note.Text = table.Problem ?? (table.LabelsEditable ? "" :
                table.RowsResizable ? "항목 이름이 없는 차트입니다." : "이 차트의 항목 이름은 여기서 바꿀 수 없고 값만 바꿀 수 있습니다.");
            addRow.IsEnabled = table.RowsResizable;
            removeRow.IsEnabled = table.CanRemoveRow;
            addColumn.IsEnabled = table.Columns > 0 && table.CanAddColumn(column);
            removeColumn.IsEnabled = table.CanRemoveColumn(column);
            dialog.IsPrimaryButtonEnabled = table.Problem is null && table.Changed;
        }
        void Cell(int atRow, int atColumn, string? value, string name, bool enabled, Action<string> write)
        {
            var box = new TextBox { Text = value ?? "", MinWidth = 88, IsEnabled = enabled, IsSpellCheckEnabled = false };
            AutomationProperties.SetName(box, name);
            AutomationProperties.SetAutomationId(box, $"ChartCell-{atRow}-{atColumn}");
            box.TextChanged += (_, _) =>
            {
                write(box.Text);
                Check();
            };
            box.GotFocus += (_, _) =>
            {
                if (atRow > 0)
                    row = atRow - 1;
                if (atColumn > 0)
                    column = atColumn - 1;
                Check();
            };
            Grid.SetRow(box, atRow);
            Grid.SetColumn(box, atColumn);
            grid.Children.Add(box);
        }
        void Rebuild()
        {
            grid.Children.Clear();
            grid.RowDefinitions.Clear();
            grid.ColumnDefinitions.Clear();
            for (int at = 0; at <= table.Rows; at++)
                grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (int at = 0; at <= table.Columns; at++)
                grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            if (table.ScatterX)
                grid.Children.Add(new TextBlock { Text = "X", VerticalAlignment = VerticalAlignment.Center });
            for (int at = 0; at < table.Columns; at++)
            {
                int item = at;
                Cell(0, at + 1, table.Names[at], $"{at + 1}번째 계열 이름", table.Names[at] is not null, text => table.Names[item] = text);
            }
            for (int at = 0; at < table.Rows; at++)
            {
                int item = at;
                Cell(at + 1, 0, table.Labels[at], table.ScatterX ? $"{at + 1}번째 X 값" : $"{at + 1}번째 항목 이름", table.LabelsEditable,
                    text => table.Labels[item] = text);
                for (int across = 0; across < table.Columns; across++)
                {
                    List<string> values = table.Values[across];
                    Cell(at + 1, across + 1, item < values.Count ? values[item] : "", $"{table.Names[across]} {table.Labels[at]}",
                        item < values.Count, text => values[item] = text);
                }
            }
            Check();
        }
        Rebuild();
        return await dialog.ShowAsync() == ContentDialogResult.Primary
            ? new { kind = "setChartData", chart, data = table.ToData() } : null;
    }
}
