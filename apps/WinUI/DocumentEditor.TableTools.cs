using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace Rhwp.WinUI;

/// <summary>표 나누기·붙이기, 셀 크기 같게, 행·열 바꾸기와 계산식.</summary>
public sealed partial class DocumentEditor
{
    private sealed record TableToolButtons(AppBarButton Structure, AppBarButton Calculation, MenuFlyoutItem Widths,
        MenuFlyoutItem Heights, MenuFlyoutItem PasteTransposed, MenuFlyoutItem Split, MenuFlyoutItem[] Block);

    private TableToolButtons? tableTools;
    private MenuFlyoutItem? pasteTransposedMenuItem;
    /// <summary>행·열을 바꿔 복사한 셀이 있는 문서. 엔진이 문서마다 따로 기억한다.</summary>
    private ulong? transposedDocument;

    private void AddTableTools()
    {
        if (tableToolbar is null)
            return;
        MenuFlyoutItem Tool(string label, string id, object action, string? key = null)
        {
            MenuFlyoutItem item = StoryMenuItem(label, id, () => RunTableToolAsync(action));
            if (key is not null)
                item.KeyboardAcceleratorTextOverride = key;
            return item;
        }

        var structure = AddTableToolbarButton("표 도구", "TableTools", new SymbolIcon(Symbol.ViewAll));
        var split = Tool("이 줄부터 표 나누기", "TableSplitTable", new { kind = "split" });
        var widths = Tool("셀 너비를 같게", "TableEqualWidths", new { kind = "equalizeWidths" }, "W");
        var heights = Tool("셀 높이를 같게", "TableEqualHeights", new { kind = "equalizeHeights" }, "H");
        var paste = Tool("행·열 바꿔 붙이기", "TablePasteTransposed", new { kind = "pasteTransposed" });
        structure.Flyout = new MenuFlyout
        {
            Items =
            {
                split, Tool("다음 표 이어 붙이기", "TableJoinNext", new { kind = "joinNext" }),
                new MenuFlyoutSeparator(), widths, heights, new MenuFlyoutSeparator(),
                StoryMenuItem("행·열 바꿔 복사", "TableCopyTransposed",
                    () => RunTableToolAsync(new { kind = "copyTransposed" }, copies: true)), paste,
                Tool("표의 행과 열 바꾸기", "TableTranspose", new { kind = "transpose" }),
            },
        };

        var calculation = AddTableToolbarButton("계산", "TableCalculation", new SymbolIcon(Symbol.Calculator));
        MenuFlyoutItem[] block =
        [
            Tool("블록 합계", "TableBlockSum", new { kind = "blockFormula", function = "sum" }, "Ctrl+Shift+S"),
            Tool("블록 평균", "TableBlockAverage", new { kind = "blockFormula", function = "average" }, "Ctrl+Shift+A"),
            Tool("블록 곱", "TableBlockProduct", new { kind = "blockFormula", function = "product" }, "Ctrl+Shift+P"),
        ];
        var formulas = new MenuFlyout();
        formulas.Items.Add(StoryMenuItem("계산식…", "TableFormula", EditCellFormulaAsync));
        formulas.Items.Add(Tool("계산식 지우기", "TableRemoveFormula", new { kind = "removeFormula" }));
        formulas.Items.Add(Tool("다시 계산", "TableRecalculate", new { kind = "recalculate" }));
        formulas.Items.Add(new MenuFlyoutSeparator());
        foreach (MenuFlyoutItem item in block)
            formulas.Items.Add(item);
        formulas.Items.Add(new MenuFlyoutSeparator());
        foreach ((string label, string change) in new[]
        {
            ("세 자리마다 쉼표", "toggleThousands"), ("소수 자리 늘리기", "addDecimal"), ("소수 자리 줄이기", "removeDecimal"),
        })
            formulas.Items.Add(Tool(label, "TableNumber-" + change, new { kind = "numberFormat", change }));
        calculation.Flyout = formulas;
        tableTools = new(structure, calculation, widths, heights, paste, split, block);

        // 표 밖에 붙이면 새 표가 되므로 편집 메뉴에도 둔다.
        pasteTransposedMenuItem = StoryMenuItem("표의 행·열 바꿔 붙이기", "PasteTransposed", PasteTransposedAsync);
        InsertAfter(EditMenuItems, PasteTextMenuItem, pasteTransposedMenuItem);
    }

    private IList<MenuFlyoutItemBase> EditMenuItems =>
        DocumentMenuBar.Items.First(menu => menu.Items.Contains(PasteTextMenuItem)).Items;

    private bool CanPasteTransposed => transposedDocument is { } copied && page?.Target.DocumentId == copied;

    private void RefreshTableTools(bool cellContext, bool editable)
    {
        if (pasteTransposedMenuItem is not null)
            pasteTransposedMenuItem.IsEnabled = DocumentActionsAvailable && directEditing && CanPasteTransposed;
        if (tableTools is not { } tools)
            return;
        tools.Structure.Visibility = tools.Calculation.Visibility =
            cellContext ? Visibility.Visible : Visibility.Collapsed;
        tools.Structure.IsEnabled = tools.Calculation.IsEnabled = editable;
        bool several = tableToolbarCells is { SelectedCellCount: > 1 };
        tools.Widths.IsEnabled = several && tableToolbarCells is { ColumnCount: > 1 };
        tools.Heights.IsEnabled = several && tableToolbarCells is { RowCount: > 1 };
        tools.Split.IsEnabled = tableToolbarCells is { RowCount: > 1 };
        tools.PasteTransposed.IsEnabled = CanPasteTransposed;
        foreach (MenuFlyoutItem item in tools.Block)
            item.IsEnabled = several;
    }

    /// <summary>셀 블록에서 W·H로 크기를 맞추고, Ctrl+Shift+S·A·P로 합계·평균·곱을 넣는다.</summary>
    private bool TryHandleTableToolKey(VirtualKey key, bool control, bool shift)
    {
        if (tableTools is not { Structure.IsEnabled: true } tools || selectedTableCells is null)
            return false;
        (MenuFlyoutItem Item, object Action)? command = (key, control, shift) switch
        {
            (VirtualKey.W, false, _) => (tools.Widths, new { kind = "equalizeWidths" }),
            (VirtualKey.H, false, _) => (tools.Heights, new { kind = "equalizeHeights" }),
            (VirtualKey.S, true, true) => (tools.Block[0], new { kind = "blockFormula", function = "sum" }),
            (VirtualKey.A, true, true) => (tools.Block[1], new { kind = "blockFormula", function = "average" }),
            (VirtualKey.P, true, true) => (tools.Block[2], new { kind = "blockFormula", function = "product" }),
            _ => null,
        };
        if (command is not { Item.IsEnabled: true } chosen)
            return false;
        _ = RunTableToolAsync(chosen.Action);
        return true;
    }

    private async Task RunTableToolAsync(object action, bool copies = false)
    {
        await SettleDirectInputAsync();
        if (DocumentActionsAvailable && TryGetTableToolbarContext(out TableToolbarContext? requested) &&
            requested.Object is null)
            await QueueTableToolAsync(requested, action, copies);
    }

    private Task QueueTableToolAsync(TableToolbarContext requested, object action, bool copies = false) =>
        EnqueueDirectEdit(async () =>
    {
        if (page is not { } active || !TryGetTableToolbarContext(out TableToolbarContext? current) ||
            !requested.Matches(current))
            return;
        try
        {
            CancellationToken token = CancellationToken.None;
            if (editorInfo is not { Editing: true } info || info.Target != active.Target)
            {
                TextPosition focus = current.Selection.Focus;
                editorInfo = await worker.BeginEditAsync(active.Target, new(focus, focus), token);
            }
            EditResult edit = await worker.EditTableToolsAsync(active.Target, current.Selection, current.All, action,
                token, ExplicitCells(current.Block));
            if (copies)
                transposedDocument = active.Target.DocumentId;
            if (!edit.Outcome.DocumentChanged)
                return;
            await RefreshEditedPageAsync(active, edit);
            // 크기나 수의 모양을 잇달아 바꿀 수 있게, 셀 번호가 그대로면 고른 셀을 남긴다.
            if (current.Block is { } block && SameTableCell(edit.Outcome.Selection.Focus, block.Selection.Focus))
            {
                await RestoreFormattedCellBlockAsync(block, edit.Target);
                return;
            }
            directEditing = true;
            preferredX = null;
            await UpdateDirectGeometryAsync(followCaret: true);
        }
        finally
        {
            RestorePageEditFocus();
        }
    });

    private static bool SameTableCell(TextPosition left, TextPosition right) =>
        left.Section == right.Section && left.Paragraph == right.Paragraph && left.CellPath.Length > 0 &&
        left.CellPath.Length == right.CellPath.Length && left.CellPath[^1].Control == right.CellPath[^1].Control &&
        left.CellPath[^1].Cell == right.CellPath[^1].Cell;

    private async Task PasteTransposedAsync()
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || !CanPasteTransposed || page is not { } current)
            return;
        if (TryGetTableToolbarContext(out TableToolbarContext? table) && table.Object is null)
        {
            await QueueTableToolAsync(table, new { kind = "pasteTransposed" });
            return;
        }
        await EnqueueDirectEdit(async () =>
        {
            if (!directEditing || page?.Target != current.Target || editorInfo is not { Editing: true, Selection: { } range })
                return;
            EditResult edit = await worker.EditTableToolsAsync(current.Target, new(range.Focus, range.Focus), all: false,
                new { kind = "pasteTransposed" }, CancellationToken.None);
            await RefreshEditedPageAsync(current, edit);
            await UpdateDirectGeometryAsync(followCaret: true, focus: true);
        });
    }

    private async Task EditCellFormulaAsync()
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || !TryGetTableToolbarContext(out TableToolbarContext? requested) ||
            requested.Object is not null)
            return;
        DocumentTarget target = requested.Page.Target;
        TextPosition cell = requested.Selection.Focus;
        NativeCellFormula? existing =
            await TryReadAsync(async () => await worker.GetCellFormulaAsync(target, cell, CancellationToken.None));
        object? action = await RunReferenceDialogAsync(root => ShowFormulaDialogAsync(root, existing,
            async (formula, format) => await TryReadAsync(async () =>
                await worker.PreviewFormulaAsync(target, cell, formula, format, CancellationToken.None))));
        // 여러 셀을 골랐어도 계산식은 커서가 있는 셀에 넣는다.
        if (action is not null)
            await QueueTableToolAsync(requested, action);
    }

    private static async Task<object?> ShowFormulaDialogAsync(XamlRoot root, NativeCellFormula? existing,
        Func<string, string, Task<NativeFormulaPreview?>> preview)
    {
        (int choice, bool thousands) = TableFormulaText.ReadFormat(existing?.Format ?? "%g");
        var formula = ToolText("계산식", "FormulaText", existing?.Formula ?? "=", TableFormulaText.FormulaBytes);
        formula.PlaceholderText = "=SUM(A1:A5)";
        formula.IsSpellCheckEnabled = false;
        var function = ToolChoice("함수", "FormulaFunction", TableFormulaText.Functions.Select(item => item.Label), -1);
        function.PlaceholderText = "함수 고르기";
        var range = ToolChoice("쉬운 범위", "FormulaRange", TableFormulaText.Ranges.Select(item => item.Label), -1);
        range.PlaceholderText = "범위 고르기";
        var format = ToolChoice("형식", "FormulaFormat", TableFormulaText.Formats.Select(item => item.Label), choice);
        var commas = ToolCheck("세 자리마다 쉼표로 자리 구분", "FormulaThousands", thousands);
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(result, "FormulaResult");
        AutomationProperties.SetLiveSetting(result, AutomationLiveSetting.Polite);
        var pickers = new Grid { ColumnSpacing = 12, ColumnDefinitions = { new(), new() }, Children = { function, range } };
        Grid.SetColumn(range, 1);
        var dialog = CreateReferenceDialog(root, existing is null ? "계산식" : "계산식 고치기", new StackPanel
        {
            Spacing = 12, MinWidth = 380, Children = { formula, pickers, format, commas, result },
        }, existing is null ? "넣기" : "바꾸기");

        int request = 0;
        string Format() => TableFormulaText.Format(format.SelectedIndex, commas.IsChecked == true);
        async void Refresh()
        {
            int mine = ++request;
            bool fits = TableFormulaText.Fits(formula.Text) && formula.Text.Trim() != "=";
            dialog.IsPrimaryButtonEnabled = false;
            result.Text = "";
            if (!fits)
                return;
            // 글자를 치는 동안에는 마지막 식만 계산해 본다.
            await Task.Delay(TimeSpan.FromMilliseconds(150));
            if (mine != request)
                return;
            NativeFormulaPreview? answer = await preview(formula.Text.Trim(), Format());
            if (mine != request)
                return;
            dialog.IsPrimaryButtonEnabled = answer is { Error: null };
            result.Text = answer switch
            {
                { Error: { } error } => error,
                { Text: { } text } => "결과: " + text,
                _ => "계산할 수 없는 식입니다.",
            };
        }
        void Insert((string Text, int Caret) changed)
        {
            formula.Text = changed.Text;
            formula.Focus(FocusState.Programmatic);
            formula.Select(changed.Caret, 0);
        }
        formula.TextChanged += (_, _) => Refresh();
        format.SelectionChanged += (_, _) => Refresh();
        commas.Checked += (_, _) => Refresh();
        commas.Unchecked += (_, _) => Refresh();
        function.DropDownClosed += (_, _) =>
        {
            if (function.SelectedIndex < 0)
                return;
            string name = TableFormulaText.Functions[function.SelectedIndex].Value;
            function.SelectedIndex = -1;
            Insert(TableFormulaText.InsertFunction(formula.Text, formula.SelectionStart, formula.SelectionLength, name));
        };
        range.DropDownClosed += (_, _) =>
        {
            if (range.SelectedIndex < 0)
                return;
            string name = TableFormulaText.Ranges[range.SelectedIndex].Value;
            range.SelectedIndex = -1;
            Insert(TableFormulaText.InsertRange(formula.Text, formula.SelectionStart, formula.SelectionLength, name));
        };
        dialog.Opened += (_, _) => formula.Select(formula.Text.Length, 0);
        Refresh();
        bool accepted = await dialog.ShowAsync() == ContentDialogResult.Primary;
        request++;
        return accepted ? new { kind = "setFormula", formula = formula.Text.Trim(), format = Format() } : null;
    }
}
