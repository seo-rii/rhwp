using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private enum CellSelectionPhase { Cell, Range, WholeTable, Set }

    private sealed class TableCellBlock(PageInfo sheet, NativeTableCellSelection selection, CellSelectionPhase phase)
    {
        public PageInfo Sheet { get; } = sheet;
        public NativeTableCellSelection Selection { get; } = selection;
        public CellSelectionPhase Phase { get; set; } = phase;
        public Dictionary<uint, CaretBounds[]> Fragments { get; } = new() { [sheet.Page] = selection.Bounds };
        public bool Loading { get; set; }
    }

    private TableCellBlock? selectedTableCells;

    private static uint[]? ExplicitCells(TableCellBlock? block) =>
        block?.Phase == CellSelectionPhase.Set ? block.Selection.CellIndices : null;

    private async Task ToggleTableCellAsync(PageInfo current, Point location)
    {
        if (!IsCurrentTablePage(current)) return;
        NativeTableCellSelection? hit = null;
        if (await worker.SupportsExplicitCellSelectionAsync(CancellationToken.None))
            hit = await worker.SelectTableCellsAsync(current, CancellationToken.None, point: new(location.X, location.Y));
        if (!IsCurrentTablePage(current)) return;
        if (hit is null || hit.Focus.CellPath.Length == 0)
        {
            ClearTableCellBlock();
            ClearTableObjectSelection();
            ClearPictureObjectSelection();
            ClearShapeObjectSelection();
            await MovePointerSelectionAsync(current, location, extend: false, selectTableBorder: true);
            return;
        }
        var active = selectedTableCells;
        bool sameTable = active is not null && IsCurrentTablePage(active.Sheet) &&
            SharesTableOwner(active.Selection.Focus, hit.Focus);
        if (sameTable && active!.Selection.CellIndices is not { Length: > 0 })
        {
            StatusText.Text = "Ctrl+클릭 선택은 셀 16,384개까지 지원합니다.";
            return;
        }
        HashSet<uint> indices = sameTable ? active!.Selection.CellIndices!.ToHashSet() : [];
        uint index = hit.Focus.CellPath[^1].Cell;
        if (!indices.Add(index)) indices.Remove(index);
        if (indices.Count == 0) { await LeaveTableCellBlockAsync(); return; }
        if (indices.Count > 16_384) { StatusText.Text = "선택할 셀 수를 줄여 주세요."; return; }
        var cells = await worker.SelectTableCellsAsync(current, CancellationToken.None,
            anchor: hit.Focus, focus: hit.Focus, cells: indices.Order().ToArray());
        if (cells is not null && IsCurrentTablePage(current))
        {
            ClearTableObjectSelection();
            ClearShapeObjectSelection();
            SetTableCellBlock(current, cells, CellSelectionPhase.Set);
        }
    }

    private static bool SharesTableOwner(TextPosition left, TextPosition right) =>
        left.Section == right.Section && left.Paragraph == right.Paragraph &&
        left.CellPath.Length > 0 && left.CellPath.Length == right.CellPath.Length &&
        left.CellPath.AsSpan(0, left.CellPath.Length - 1).SequenceEqual(right.CellPath.AsSpan(0, right.CellPath.Length - 1)) &&
        left.CellPath[^1].Control == right.CellPath[^1].Control;

    private bool TryHandleTableCellKey(KeyRoutedEventArgs args)
    {
        if (HasActiveComposition || IsKeyPressed(VirtualKey.Control) || IsKeyPressed(VirtualKey.Menu) || !CanQueueDirectEdit)
            return false;

        if (args.Key == VirtualKey.F5 &&
            (selectedTableCells is not null || (directEditing && editorInfo?.Selection?.Focus is { } focus &&
                InTableCell(focus) && !InShapeParagraph(focus))))
        {
            EnqueueDirectEdit(AdvanceTableCellBlockAsync);
            return true;
        }
        if (selectedTableCells is null)
            return false;

        if (args.Key is VirtualKey.M or VirtualKey.S && tableToolbar is { } toolbar)
        {
            AppBarButton command = args.Key == VirtualKey.M ? toolbar.Merge : toolbar.Split;
            if (!command.IsEnabled)
                return false;

            _ = RunTableToolbarEditAsync(args.Key == VirtualKey.M ? "merge" : "split");
            return true;
        }

        if (TryHandleTableToolKey(args.Key, control: false, IsKeyPressed(VirtualKey.Shift)))
            return true;

        if (args.Key is VirtualKey.Escape or VirtualKey.Enter)
        {
            EnqueueDirectEdit(LeaveTableCellBlockAsync);
            return true;
        }

        string? movement = args.Key switch
        {
            VirtualKey.Left => "left",
            VirtualKey.Right => "right",
            VirtualKey.Up => "up",
            VirtualKey.Down => "down",
            _ => null,
        };
        if (movement is null)
            return false;

        bool extend = IsKeyPressed(VirtualKey.Shift);
        ulong? viewport = CaptureCaretViewport();
        EnqueueDirectEdit(() => MoveTableCellBlockAsync(movement, extend, viewport));
        return true;
    }

    private async Task AdvanceTableCellBlockAsync()
    {
        if (page is not { } current)
            return;

        if (selectedTableCells is { } active)
        {
            if (active.Phase == CellSelectionPhase.Cell)
                active.Phase = CellSelectionPhase.Range;
            else if (active.Phase == CellSelectionPhase.Range &&
                await worker.SelectTableCellsAsync(current, CancellationToken.None,
                    anchor: active.Selection.Anchor, all: true) is { } table)
                SetTableCellBlock(current, table, CellSelectionPhase.WholeTable);
            return;
        }

        if (editorInfo?.Selection?.Focus is { CellPath.Length: > 0 } focus &&
            await worker.SelectTableCellsAsync(current, CancellationToken.None, anchor: focus) is { } cell)
            SetTableCellBlock(current, cell, CellSelectionPhase.Cell);
    }

    private async Task MoveTableCellBlockAsync(string movement, bool shift, ulong? viewport)
    {
        if (selectedTableCells is not { } active || active.Phase == CellSelectionPhase.WholeTable ||
            page is not { } current || !IsCurrentTablePage(active.Sheet))
            return;

        bool extend = shift || active.Phase == CellSelectionPhase.Range;
        if (await worker.SelectTableCellsAsync(current, CancellationToken.None, anchor: active.Selection.Anchor,
                focus: active.Selection.Focus, movement: movement, extend: extend) is not { } cells)
            return;
        SetTableCellBlock(current, cells, extend ? CellSelectionPhase.Range : CellSelectionPhase.Cell);

        if (await TryGetCellCaretAsync(current, cells.Focus, CancellationToken.None) is { } caret &&
            await EnsurePagePlacementAsync(current, caret.Page, CancellationToken.None) is { } placement &&
            viewport == viewportCaretVersion)
            ShowDocumentPoint(placement, caret.X, caret.Y, caret.Height, keyboard: true);
    }

    private async Task<bool> ExtendTableCellBlockAsync(PageInfo current, Point location)
    {
        if (dragAnchor is not { CellPath.Length: > 0 } anchor)
            return false;

        if (await worker.SelectTableCellsAsync(current, CancellationToken.None, anchor: anchor,
            point: new(location.X, location.Y)) is not { } cells)
            return selectedTableCells is not null;

        SetTableCellBlock(current, cells, CellSelectionPhase.Range);
        return true;
    }

    private void SetTableCellBlock(PageInfo current, NativeTableCellSelection cells, CellSelectionPhase phase)
    {
        if (!IsCurrentTablePage(current))
            return;
        if (selectedTableCells is { } active && active.Sheet.Target == current.Target && active.Sheet.Page == current.Page && active.Phase == phase &&
            SamePosition(active.Selection.Anchor, cells.Anchor) && SamePosition(active.Selection.Focus, cells.Focus) &&
            (active.Selection.CellIndices ?? []).SequenceEqual(cells.CellIndices ?? []))
            return;

        if (selectedTableCells is null)
        {
            directEditing = false;
            ClearDirectGeometry();
            ClearPictureObjectSelection();
            EmptyInputControl();
            DirectInput.Visibility = Visibility.Collapsed;
        }
        selectedTableCells = new TableCellBlock(current, cells, phase);
        DrawTableCellBlock();
        RefreshTextShapeActions();
        StatusText.Text = CellBlockStatus(cells);
        RefreshFormattingActions();
        RefreshDocumentStatusBar(page);
        if (!refreshingPropertySelection)
            PageCanvas.Focus(FocusState.Programmatic);
    }

    private async Task LeaveTableCellBlockAsync()
    {
        if (selectedTableCells is not { } active)
            return;
        ClearTableCellBlock();
        if (!IsCurrentTablePage(active.Sheet))
            return;

        TextPosition focus = active.Selection.Focus;
        CancellationToken token = CancellationToken.None;
        if (await TryGetCellCaretAsync(active.Sheet, focus, token) is null)
            return;

        var cursor = new TextSelection(focus, focus);
        if (editorInfo is { Editing: true } info && info.Target == active.Sheet.Target)
        {
            EditResult edit = await worker.SetSelectionAsync(info.Target, cursor, token);
            editorInfo = info with { Selection = edit.Outcome.Selection };
        }
        else
            editorInfo = await worker.BeginEditAsync(active.Sheet.Target, cursor, token);

        directEditing = true;
        preferredX = null;
        await UpdateDirectGeometryAsync(followCaret: true, focus: true);
    }

    private async Task<PageCaret?> TryGetCellCaretAsync(PageInfo sheet, TextPosition focus, CancellationToken token)
    {
        try
        {
            return await worker.CaretAsync(sheet.Target, focus, token);
        }
        catch (NativeRequestException error) when (error.IsUnsupportedTextPosition || error.IsUnmappedTextPosition)
        {
            return null;
        }
    }

    private void ClearTableCellBlock()
    {
        if (selectedTableCells is not { } active)
            return;
        selectedTableCells = null;
        RefreshTextShapeActions();
        TableCellOverlay.Children.Clear();
        if (StatusText.Text == CellBlockStatus(active.Selection))
            StatusText.Text = "";
        RefreshDocumentStatusBar(page);
    }

    private void DrawTableCellBlock()
    {
        if (selectedTableCells is not { } active || continuousPages is not { } layout)
            return;
        if (!IsCurrentTablePage(active.Sheet))
        {
            ClearTableCellBlock();
            return;
        }

        TableCellOverlay.Children.Clear();
        var pages = new List<uint>();
        Brush brush = (Brush)DirectEditOverlay.Resources["DirectSelectionBrush"];
        PagePlacement[] visible = VisiblePages(layout).ToArray();
        foreach (uint cached in active.Fragments.Keys.Where(index => !visible.Any(p => p.Index == index)).ToArray())
            active.Fragments.Remove(cached);
        foreach (PagePlacement placement in visible)
        {
            if (!active.Fragments.TryGetValue(placement.Index, out CaretBounds[]? bounds))
            {
                if (pages.Count < PagesPerRender)
                    pages.Add(placement.Index);
                continue;
            }

            foreach (CaretBounds rect in bounds)
                DrawMark(placement.Left + rect.X, placement.Top + rect.Y, rect.Width * zoom, rect.Height * zoom,
                    brush, 0.35, TableCellOverlay);
        }
        if (pages.Count > 0 && !active.Loading)
            _ = LoadTableCellFragmentsAsync(active, pages);
    }

    private async Task LoadTableCellFragmentsAsync(TableCellBlock active, List<uint> pages)
    {
        active.Loading = true;
        try
        {
            foreach (uint index in pages)
            {
                NativeTableCellSelection? cells = await worker.SelectTableCellsAsync(active.Sheet with { Page = index },
                    CancellationToken.None, anchor: active.Selection.Anchor, focus: active.Selection.Focus,
                    all: active.Phase == CellSelectionPhase.WholeTable, cells: ExplicitCells(active));
                if (!ReferenceEquals(active, selectedTableCells) || !IsCurrentTablePage(active.Sheet))
                    return;
                active.Fragments[index] = cells?.Bounds ?? [];
            }
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            return;
        }
        finally
        {
            active.Loading = false;
        }
        DrawTableCellBlock();
    }

    private static string CellBlockStatus(NativeTableCellSelection selection) =>
        $"셀 {selection.SelectedCellCount}개 선택됨";
}
