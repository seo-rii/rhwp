using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private bool cellAppearanceAvailable;

    private CellFormatTarget? CurrentCellFormatTarget =>
        cellAppearanceAvailable && selectedTableCells is { } block && IsCurrentTablePage(block.Sheet)
            ? new(new(block.Selection.Anchor, block.Selection.Focus), block.Phase == CellSelectionPhase.WholeTable,
                ExplicitCells(block)) : null;

    private async Task ShowCellAppearanceAsync(string section, bool wholeTable = false)
    {
        await SettleDirectInputAsync();
        if (!cellAppearanceAvailable || !DocumentActionsAvailable || !TryGetTableToolbarContext(out var context))
            return;
        bool Current() => TryGetTableToolbarContext(out var current) && context.Matches(current);
        var cells = new CellFormatTarget(context.Selection, wholeTable || context.All || context.Object is not null,
            wholeTable ? null : ExplicitCells(context.Block));
        try
        {
            var appearance = await worker.ReadCellAppearanceAsync(context.Page.Target, cells, CancellationToken.None);
            if (!Current())
                return;
            var form = new CellAppearanceForm(appearance, section);
            string title = (cells.All ? "표 전체" : "셀") + (section == "borders" ? " 테두리" : section == "fill" ? " 배경" : " 속성");
            await ShowLiveObjectPropertiesAsync(title, form.Fields, 590,
                appearance.Editable, Current, async () =>
            {
                while (form.Take(out var change) && Current() && page is { } current)
                {
                    await EnsureCellFormattingEditorAsync(current, cells);
                    var edit = await worker.SetCellAppearanceAsync(current.Target, cells, change.Scope, change.Patch, CancellationToken.None);
                    if (!edit.Outcome.DocumentChanged) continue;
                    await RefreshEditedPageAsync(current, edit);
                    if (context.Block is { } block)
                        await RestoreFormattedCellBlockAsync(block, edit.Target);
                    else if (context.Object is { } selected && page is { PageCount: > 0 } live)
                    {
                        var sheet = live with { Page = Math.Min(context.Page.Page, live.PageCount - 1) };
                        var table = await worker.GetTableObjectAsync(sheet, selected.Context.Position, CancellationToken.None);
                        await SelectTableObjectAsync(new(sheet, selected.Context.Position, table));
                    }
                    else if (context.Object is null && directEditing)
                    {
                        // Relayout invalidated both the selection and the IME anchor.
                        // Keep focus on the properties panel while refreshing them.
                        await UpdateDirectGeometryAsync(followCaret: false, focus: false);
                    }
                    if (!TryGetTableToolbarContext(out var updated) || updated.Page.Target != edit.Target ||
                        !SamePosition(updated.Selection.Anchor, cells.Selection.Anchor) ||
                        !SamePosition(updated.Selection.Focus, cells.Selection.Focus)) return;
                    context = updated;
                    if (change.Patch.Keys.Any(k => k.StartsWith("border", StringComparison.Ordinal)))
                        form.RefreshBorders((await worker.ReadCellAppearanceAsync(edit.Target, cells, CancellationToken.None)).Values);
                    RefreshFormattingActions();
                }
            }, form.Bind);
        }
        catch (Exception error)
        {
            if (!closing)
                StatusText.Text = "셀 서식을 변경할 수 없습니다. " + error.Message;
        }
    }

    private async Task EnsureCellFormattingEditorAsync(PageInfo current, CellFormatTarget cells)
    {
        if (editorInfo is not { Editing: true } info || info.Target != current.Target)
        {
            var focus = cells.Selection.Focus;
            editorInfo = await worker.BeginEditAsync(current.Target, new(focus, focus), CancellationToken.None);
        }
    }

    private async Task RestoreFormattedCellBlockAsync(TableCellBlock block, DocumentTarget updated)
    {
        if (page is not { PageCount: > 0 } live || live.Target != updated)
            return;
        var sheet = live with { Page = Math.Min(block.Sheet.Page, live.PageCount - 1) };
        var cells = await worker.SelectTableCellsAsync(sheet, CancellationToken.None, anchor: block.Selection.Anchor,
            focus: block.Selection.Focus, all: block.Phase == CellSelectionPhase.WholeTable, cells: ExplicitCells(block));
        if (cells is not null)
            SetTableCellBlock(sheet, cells, block.Phase);
    }
}
