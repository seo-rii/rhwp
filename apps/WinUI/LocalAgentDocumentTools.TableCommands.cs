namespace Rhwp.WinUI;

internal static partial class LocalAgentDocumentTools
{
    static partial void AddTableCommands(List<LocalAgentEditorCommand> commands)
    {
        (string Id, string Label, string Action)[] tableCommands =
        [
            ("table:insert-row-above", "표에 윗줄 삽입", "insertRowAbove"),
            ("table:insert-row-below", "표에 아랫줄 삽입", "insertRowBelow"),
            ("table:insert-col-left", "표에 왼쪽 칸 삽입", "insertColumnLeft"),
            ("table:insert-col-right", "표에 오른쪽 칸 삽입", "insertColumnRight"),
            ("table:delete-row", "표의 현재 줄 삭제", "deleteRow"),
            ("table:delete-col", "표의 현재 열 삭제", "deleteColumn"),
        ];
        foreach (var (id, label, action) in tableCommands)
        {
            commands.Add(new(id, label, CanRun: (context, range) => SameTextLeaf(range.Anchor, range.Focus) &&
                (range.Anchor.CellPath.Length == 1 || range.Anchor.CellPath.Length > 1 && context.CanEditNestedTableGrid),
                Apply: async (worker, page, _, range, token) =>
                {
                    bool editable;
                    int rows, columns;
                    if (range.Focus.CellPath.Length == 1)
                    {
                        var table = await worker.GetTableObjectAsync(page, range.Focus, token);
                        (editable, rows, columns) = (table.Editable, table.RowCount, table.ColumnCount);
                    }
                    else
                    {
                        var grid = await worker.SelectTableCellsAsync(page, token, range.Anchor, range.Focus);
                        if (grid is null) throw new InvalidOperationException("안쪽 표의 셀을 다시 선택하세요.");
                        (editable, rows, columns) = (grid.GridEditable, grid.RowCount, grid.ColumnCount);
                    }
                    if (!editable) throw new InvalidOperationException("보호된 표를 수정할 수 없습니다.");
                    if (action == "deleteRow" && rows == 1 || action == "deleteColumn" && columns == 1)
                        throw new InvalidOperationException("표의 마지막 줄이나 열을 없애려면 표 전체 삭제를 선택하세요.");
                    return await worker.EditTableGridAsync(page.Target, range, false, new { kind = action }, token);
                },
                Requires: "편집할 표 안의 셀을 선택하세요.", Available: c => c.AddressedTableEdits));
        }
        commands.Add(new("table:delete", "표 전체 삭제", CanRun: (context, range) => SameTextLeaf(range.Anchor, range.Focus) &&
            (range.Focus.CellPath.Length == 1 || range.Focus.CellPath.Length > 1 && context.CanDeleteNestedTableObject),
            Apply: (worker, page, _, range, token) => worker.DeleteTableObjectAsync(page.Target, range.Focus, token),
            Requires: "삭제할 표의 셀을 지정하세요. 안쪽 표를 삭제하려면 이를 지원하는 네이티브 라이브러리가 필요합니다.",
            Available: c => c.CanDeleteTableObject, SelectTargetBeforeApply: false,
            CanRunAt: async (worker, page, context, range, token) =>
            {
                try
                {
                    if (!context.CanDeleteNestedTableObject)
                        return (await worker.GetTableObjectAsync(page, range.Focus, token)).Editable;
                    var data = await worker.AgentInspectAsync(page.Target, new { kind = "tableObjectDeletion", position = range.Focus }, token);
                    return data.GetProperty("canDelete").GetBoolean();
                }
                catch (NativeRequestException error) when (error.Code is "unsupported" or "invalidArgument") { return false; }
            }));
    }
}
