using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private bool cellAppearanceAvailable;

    private CellFormatTarget? CurrentCellFormatTarget =>
        cellAppearanceAvailable && selectedTableCells is { } block && IsCurrentTablePage(block.Sheet)
            ? new(new(block.Selection.Anchor, block.Selection.Focus), block.Phase == CellSelectionPhase.WholeTable) : null;

    private async Task ShowCellAppearanceAsync(string section, bool wholeTable = false)
    {
        await SettleDirectInputAsync();
        if (!cellAppearanceAvailable || !DocumentActionsAvailable || !TryGetTableToolbarContext(out var context))
            return;
        bool Current() => TryGetTableToolbarContext(out var current) && context.Matches(current);
        var cells = new CellFormatTarget(context.Selection, wholeTable || context.All || context.Object is not null);
        try
        {
            var appearance = await worker.ReadCellAppearanceAsync(context.Page.Target, cells, CancellationToken.None);
            if (!Current())
                return;
            CellAppearanceForm? form = null;
            ObjectPropertiesForm Build()
            {
                form = new(appearance, section);
                return new(form.Fields, appearance.Editable ? form.TryApply : null);
            }
            if (!await ShowObjectPropertiesAsync(cells.All ? "표 전체 셀 서식" : "셀 서식", Build, 590, Current) ||
                form is null || form.Changes.Count == 0 || !DocumentActionsAvailable || !Current())
                return;
            await EnqueueDirectEdit(async () =>
            {
                if (!Current() || page is not { } current)
                    return;
                await EnsureCellFormattingEditorAsync(current, cells);
                var edit = await worker.SetCellAppearanceAsync(current.Target, cells, form.BorderScope,
                    form.Changes, CancellationToken.None);
                if (edit.Outcome.DocumentChanged)
                {
                    await RefreshEditedPageAsync(current, edit);
                    if (context.Block is { } block)
                        await RestoreFormattedCellBlockAsync(block, edit.Target);
                    else if (context.Object is { } selected && page is { PageCount: > 0 } live)
                    {
                        var sheet = live with { Page = Math.Min(context.Page.Page, live.PageCount - 1) };
                        var table = await worker.GetTableObjectAsync(sheet, selected.Context.Position, CancellationToken.None);
                        await SelectTableObjectAsync(new(sheet, selected.Context.Position, table));
                    }
                }
                RefreshFormattingActions();
            });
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
            focus: block.Selection.Focus, all: block.Phase == CellSelectionPhase.WholeTable);
        if (cells is not null)
            SetTableCellBlock(sheet, cells, block.Phase);
    }
}
