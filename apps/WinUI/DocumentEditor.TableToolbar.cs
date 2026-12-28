using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private sealed record TableToolbarButtons(AppBarButton Merge, AppBarButton Split, AppBarButton Insert,
        AppBarButton Delete, MenuFlyoutItem DeleteRow, MenuFlyoutItem DeleteColumn,
        AppBarButton Properties, AppBarButton Size, AppBarButton CellFormat);

    private sealed record TableToolbarContext(PageInfo Page, TextSelection Selection, bool All,
        TableCellBlock? Block, SelectedTable? Object)
    {
        public bool Matches(TableToolbarContext other) =>
            Page.Target == other.Page.Target && Page.FontGeneration == other.Page.FontGeneration && All == other.All &&
            ReferenceEquals(Block, other.Block) && ReferenceEquals(Object, other.Object) &&
            SameCell(Selection.Anchor, other.Selection.Anchor) && SameCell(Selection.Focus, other.Selection.Focus);

        public bool SameCaretTable(TableToolbarContext other) =>
            Block is null && Object is null && other.Block is null && other.Object is null &&
            Page.Target.DocumentId == other.Page.Target.DocumentId && SameTable(Selection.Focus, other.Selection.Focus);

        private static bool SameCell(TextPosition left, TextPosition right) =>
            SameTable(left, right) && left.CellPath[^1].Cell == right.CellPath[^1].Cell;

        private static bool SameTable(TextPosition left, TextPosition right) =>
            left.Section == right.Section && left.Paragraph == right.Paragraph &&
            left.CellPath.Length == right.CellPath.Length && left.CellPath.Length > 0 &&
            left.CellPath.AsSpan(0, left.CellPath.Length - 1).SequenceEqual(right.CellPath.AsSpan(0, right.CellPath.Length - 1)) &&
            left.CellPath[^1].Control == right.CellPath[^1].Control;
    }

    private TableToolbarButtons? tableToolbar;
    private TableToolbarContext? tableToolbarContext;
    private NativeTableCellSelection? tableToolbarCells;
    private CancellationTokenSource? tableToolbarRead;

    private async Task LoadTableToolbarAsync()
    {
        try
        {
            if (!await worker.SupportsTableGridEditsAsync(CancellationToken.None) || closing)
                return;

            cellAppearanceAvailable = await worker.SupportsCellAppearanceAsync(CancellationToken.None);
            if (closing)
                return;
            var merge = AddTableToolbarButton("셀 합치기", "TableMergeCells",
                TableCellIcon(divided: false), () => RunTableToolbarEditAsync("merge"));
            var split = AddTableToolbarButton("셀 나누기", "TableSplitCells",
                TableCellIcon(divided: true), () => RunTableToolbarEditAsync("split"));
            var insert = AddTableToolbarButton("줄/칸 추가", "TableInsertRowColumn", new SymbolIcon(Symbol.Add));
            var additions = new MenuFlyout();
            additions.Items.Add(TableToolbarItem("위에 줄 추가", "TableInsertRowAbove", "insertRowAbove"));
            additions.Items.Add(TableToolbarItem("아래에 줄 추가", "TableInsertRowBelow", "insertRowBelow"));
            additions.Items.Add(TableToolbarItem("왼쪽에 칸 추가", "TableInsertColumnLeft", "insertColumnLeft"));
            additions.Items.Add(TableToolbarItem("오른쪽에 칸 추가", "TableInsertColumnRight", "insertColumnRight"));
            insert.Flyout = additions;

            var delete = AddTableToolbarButton("줄/칸 지우기", "TableDeleteRowColumn", new SymbolIcon(Symbol.Delete));
            var removals = new MenuFlyout();
            var deleteRow = TableToolbarItem("현재 줄 지우기", "TableDeleteRow", "deleteRow");
            var deleteColumn = TableToolbarItem("현재 칸 지우기", "TableDeleteColumn", "deleteColumn");
            removals.Items.Add(deleteRow);
            removals.Items.Add(deleteColumn);
            delete.Flyout = removals;

            var properties = AddTableToolbarButton("표 속성", "TableToolbarProperties", new SymbolIcon(Symbol.Setting),
                () => ShowTableToolbarPropertiesAsync(resize: false), secondary: true);
            var size = AddTableToolbarButton("표 크기", "TableToolbarSize", new SymbolIcon(Symbol.FullScreen),
                () => ShowTableToolbarPropertiesAsync(resize: true), secondary: true);
            var cellFormat = AddTableToolbarButton("셀 서식", "TableCellAppearance", new SymbolIcon(Symbol.Edit));
            var styles = new MenuFlyout();
            foreach (var (label, target, all) in new[] { ("셀 속성…", "cell", false), ("배경…", "fill", false),
                ("테두리…", "borders", false), ("표 전체 셀 서식…", "cell", true) })
            {
                var item = new MenuFlyoutItem { Text = label };
                AutomationProperties.SetAutomationId(item, "TableCellFormat-" + (all ? "all" : target));
                item.Click += async (_, _) => await ShowCellAppearanceAsync(target, all);
                styles.Items.Add(item);
            }
            cellFormat.Flyout = styles;
            tableToolbar = new(merge, split, insert, delete, deleteRow, deleteColumn, properties, size, cellFormat);
            RefreshTableToolbar();
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
        }
    }

    private static PathIcon TableCellIcon(bool divided)
    {
        var outline = new GeometryGroup { FillRule = FillRule.EvenOdd };
        outline.Children.Add(new RectangleGeometry { Rect = new Rect(0, 0, 18, 14) });
        outline.Children.Add(new RectangleGeometry { Rect = new Rect(1.5, 1.5, 15, 11) });
        if (divided)
            outline.Children.Add(new RectangleGeometry { Rect = new Rect(8.25, 1.5, 1.5, 11) });
        return new PathIcon { Data = outline };
    }

    private AppBarButton AddTableToolbarButton(string label, string id, IconElement icon, Func<Task>? action = null, bool secondary = false)
    {
        var button = new AppBarButton { Label = label, Icon = icon, IsEnabled = false };
        AutomationProperties.SetAutomationId(button, id);
        ToolTipService.SetToolTip(button, label);
        if (action is not null)
            button.Click += async (_, _) => await action();
        if (secondary)
        {
            button.Width = double.NaN;
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            TableContextToolbar.SecondaryCommands.Add(button);
        }
        else TableContextToolbar.PrimaryCommands.Add(button);
        return button;
    }

    private MenuFlyoutItem TableToolbarItem(string label, string id, string command)
    {
        var item = new MenuFlyoutItem { Text = label };
        AutomationProperties.SetAutomationId(item, id);
        item.Click += async (_, _) => await RunTableToolbarEditAsync(command);
        return item;
    }

    private bool TryGetTableToolbarContext([NotNullWhen(true)] out TableToolbarContext? context)
    {
        context = null;
        if (closing || page is not { } current)
            return false;

        if (selectedTableCells is { Selection: { Anchor.CellPath.Length: > 0, Focus.CellPath.Length: > 0 } } block &&
            IsCurrentTablePage(block.Sheet))
        {
            context = new(block.Sheet, new(block.Selection.Anchor, block.Selection.Focus),
                block.Phase == CellSelectionPhase.WholeTable, block, null);
        }
        else if (selectedTable is { Context: var table } selected && IsCurrentTablePage(table.Page))
        {
            context = new(table.Page, new(table.Position, table.Position), false, null, selected);
        }
        else if (directEditing && editorInfo is { Editing: true, Selection.Focus: { CellPath.Length: > 0 } focus } info &&
            InTableCell(focus) && !InShapeParagraph(focus) && info.Target == current.Target && info.FontGeneration == current.FontGeneration)
        {
            if (directGeometry?.Caret is { } caret && caret.Page < current.PageCount)
                current = current with { Page = caret.Page };
            context = new(current, new(focus, focus), false, null, null);
        }

        return context is not null;
    }

    private void RefreshTableToolbar()
    {
        if (tableToolbar is not { } buttons || directQueueRunning || dragPointer is not null || HasActiveComposition)
            return;
        if (!TryGetTableToolbarContext(out TableToolbarContext? context))
        {
            tableToolbarRead?.Cancel();
            tableToolbarContext = null;
            tableToolbarCells = null;
            Show(TableContextToolbar, false);
            RefreshTableTools(cellContext: false, editable: false);
            RefreshStoryToolbar();
            return;
        }

        if (tableToolbarContext?.Matches(context) != true)
        {
            tableToolbarRead?.Cancel();
            // Single-cell capabilities remain visible while the next revision is inspected.
            // Commands re-read that cell before they can use the retained presentation state.
            tableToolbarCells = context.Block?.Selection ??
                (tableToolbarContext?.SameCaretTable(context) == true ? tableToolbarCells : null);
            tableToolbarContext = context;
            if (context.Block is null && context.Object is null)
                _ = ReadTableToolbarCellsAsync(context);
        }

        Show(TableContextToolbar, true);
        RefreshStoryToolbar();
        bool enabled = DocumentActionsAvailable;
        bool editable = enabled && tableToolbarCells is { GridEditable: true };
        bool cellContext = context.Object is null;
        Show(buttons.Merge, cellContext);
        Show(buttons.Split, cellContext);
        Show(buttons.Insert, cellContext);
        Show(buttons.Delete, cellContext);
        Enable(buttons.Merge, editable && tableToolbarCells is { SelectedCellCount: > 1 });
        Enable(buttons.Split, editable);
        Enable(buttons.Insert, editable);
        bool deleteRow = editable && tableToolbarCells is { RowCount: > 1 };
        bool deleteColumn = editable && tableToolbarCells is { ColumnCount: > 1 };
        Enable(buttons.DeleteRow, deleteRow);
        Enable(buttons.DeleteColumn, deleteColumn);
        Enable(buttons.Delete, deleteRow || deleteColumn);
        Show(buttons.CellFormat, cellAppearanceAvailable);
        Enable(buttons.CellFormat, enabled && cellAppearanceAvailable);
        bool properties = enabled && context.Selection.Focus.CellPath.Length == 1;
        Enable(buttons.Properties, properties);
        Enable(buttons.Size, properties && (context.Object is null || context.Object.Context.Table.CanResize));
        RefreshTableTools(cellContext, editable);

        static void Show(UIElement control, bool visible)
        {
            var value = visible ? Visibility.Visible : Visibility.Collapsed;
            if (control.Visibility != value) control.Visibility = value;
        }

        static void Enable(Control control, bool enabled)
        {
            if (control.IsEnabled != enabled) control.IsEnabled = enabled;
        }
    }

    private async Task ReadTableToolbarCellsAsync(TableToolbarContext context)
    {
        using var request = new CancellationTokenSource();
        tableToolbarRead = request;
        try
        {
            // Keep metadata lookups off the critical path for consecutive edits in the same cell.
            await Task.Delay(TimeSpan.FromMilliseconds(120), request.Token);
            var cells = await worker.SelectTableCellsAsync(context.Page, request.Token, anchor: context.Selection.Focus);
            if (!request.IsCancellationRequested && ReferenceEquals(tableToolbarContext, context))
            {
                tableToolbarCells = cells;
                RefreshTableToolbar();
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            if (ReferenceEquals(tableToolbarContext, context))
            {
                tableToolbarCells = null;
                RefreshTableToolbar();
            }
        }
        finally
        {
            if (ReferenceEquals(tableToolbarRead, request))
                tableToolbarRead = null;
        }
    }

    private async Task RunTableToolbarEditAsync(string kind)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || !TryGetTableToolbarContext(out TableToolbarContext? requested) ||
            tableToolbarContext?.Matches(requested) != true || requested.Object is not null) return;
        NativeTableCellSelection? cells = requested.Block?.Selection;
        if (cells is null)
        {
            try { cells = await worker.SelectTableCellsAsync(requested.Page, CancellationToken.None, anchor: requested.Selection.Focus); }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException)
            {
                if (!closing) StatusText.Text = error.Message;
                return;
            }
        }
        if (cells is not { GridEditable: true } || kind == "merge" && cells.SelectedCellCount < 2 ||
            !TryGetTableToolbarContext(out var latest) || !requested.Matches(latest)) return;

        object? action = kind == "split" ? await ShowTableSplitDialogAsync(cells) : new { kind };
        if (action is null || !DocumentActionsAvailable)
        {
            RestorePageEditFocus();
            return;
        }

        await EnqueueDirectEdit(async () =>
        {
            if (page is not PageInfo active || !TryGetTableToolbarContext(out TableToolbarContext? current) ||
                !requested.Matches(current))
                return;
            try
            {
                CancellationToken token = CancellationToken.None;
                if (editorInfo is not { Editing: true } info || info.Target != active.Target)
                {
                    TextPosition focus = current.Selection.Focus;
                    editorInfo = await worker.BeginEditAsync(active.Target, new TextSelection(focus, focus), token);
                }
                var edit = await worker.EditTableGridAsync(active.Target, current.Selection, current.All, action, token,
                    ExplicitCells(current.Block));
                await RefreshEditedPageAsync(active, edit);
                directEditing = true;
                preferredX = null;
                await UpdateDirectGeometryAsync(followCaret: true);
            }
            finally
            {
                RestorePageEditFocus();
            }
        });
    }

    private async Task<object?> ShowTableSplitDialogAsync(NativeTableCellSelection cells)
    {
        var rows = CreateTableDimensionBox("줄 수", "TableSplitRows", tableLimits?.Rows ?? 256);
        rows.Value = 1;
        var columns = CreateTableDimensionBox("칸 수", "TableSplitColumns", tableLimits?.Columns ?? 256);
        var dimensions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        dimensions.Children.Add(rows);
        dimensions.Children.Add(columns);
        var heights = new CheckBox { Content = "줄 높이를 같게 나누기" };
        bool merged = cells is { SelectedCellCount: 1, FocusMerged: true };
        var unmerge = new CheckBox
        {
            Content = "병합을 풀고 나누기",
            Visibility = merged ? Visibility.Visible : Visibility.Collapsed,
        };
        var validation = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(validation, AutomationLiveSetting.Polite);
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(dimensions);
        content.Children.Add(heights);
        content.Children.Add(unmerge);
        content.Children.Add(validation);

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "셀 나누기",
            Content = content,
            PrimaryButtonText = "나누기",
            SecondaryButtonText = merged ? "병합 풀기" : "",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            int limit = tableLimits?.Cells ?? 4096;
            double addition = (rows.Value * columns.Value - 1) * cells.SelectedCellCount;
            if (double.IsFinite(rows.Value) && double.IsFinite(columns.Value) &&
                rows.Value >= 1 && columns.Value >= 1 && rows.Value == Math.Truncate(rows.Value) &&
                columns.Value == Math.Truncate(columns.Value) && addition > 0 && addition <= limit)
                return;

            args.Cancel = true;
            validation.Text = $"두 셀 이상으로 나누는 정수를 입력하세요. 한 번에 최대 {limit:N0}개 셀을 추가할 수 있습니다.";
            validation.Visibility = Visibility.Visible;
        };

        editorBusy = true;
        RefreshButtons();
        try
        {
            ContentDialogResult result = await dialog.ShowAsync();
            return result switch
            {
                ContentDialogResult.Primary => new
                {
                    kind = "split", rows = (int)rows.Value, columns = (int)columns.Value,
                    equalRowHeight = heights.IsChecked == true, mergeFirst = unmerge.IsChecked == true,
                },
                ContentDialogResult.Secondary => new { kind = "unmerge" },
                _ => null,
            };
        }
        catch (Exception error)
        {
            StatusText.Text = "셀 나누기 창을 열 수 없습니다. " + error.Message;
            return null;
        }
        finally
        {
            editorBusy = false;
            RefreshButtons();
        }
    }

    private async Task ShowTableToolbarPropertiesAsync(bool resize)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || !TryGetTableToolbarContext(out TableToolbarContext? requested))
            return;
        try
        {
            TextPosition focus = requested.Selection.Focus;
            NativeTableObject table = requested.Object?.Context.Table ??
                await worker.GetTableObjectAsync(requested.Page, focus, CancellationToken.None);
            if (TryGetTableToolbarContext(out TableToolbarContext? current) && requested.Matches(current))
                await ShowTableObjectDialogAsync(new TableContext(requested.Page, focus, table), resize);
        }
        catch (Exception error)
        {
            StatusText.Text = "표 속성을 읽을 수 없습니다. " + error.Message;
            RestorePageEditFocus();
        }
    }
}
