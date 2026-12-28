using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed record NativeTableCellSelection(TextPosition Anchor, TextPosition Focus, CaretBounds[] Bounds,
    ushort RowCount, ushort ColumnCount, int SelectedCellCount, bool GridEditable, bool FocusMerged,
    uint[]? CellIndices = null, bool Rectangular = true)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanDeleteTable { get; init; }
}
internal sealed record NativeTableCellPoint(double X, double Y);

internal sealed partial class NativeWorkerDispatcher
{
    private bool? tableCellSelectionAvailable;
    private bool? tableBorderHitTestAvailable;
    private bool? explicitCellSelectionAvailable;

    // Keep the established wire format for ordinary clicks and rectangular blocks.
    private static object WithCellIndices(object request, uint[]? indices)
    {
        if (indices is not { Length: > 0 }) return request;
        var payload = JsonSerializer.SerializeToNode(request, WireJson)!.AsObject();
        payload["cells"] = JsonSerializer.SerializeToNode(indices, WireJson);
        return payload;
    }

    public Task<bool> SupportsExplicitCellSelectionAsync(CancellationToken cancellation) => Dispatch(_ =>
    {
        if (explicitCellSelectionAvailable is null)
        {
            using var report = ReadSuccess(RhwpNative.SessionCapabilities());
            explicitCellSelectionAvailable = HasCapability(report.RootElement, "nonContiguousTableCells");
        }
        return explicitCellSelectionAvailable == true;
    }, cancellation);

    public Task<bool> SupportsTableGridEditsAsync(CancellationToken cancellation) => Dispatch(_ =>
    {
        using JsonDocument capabilities = ReadSuccess(RhwpNative.SessionCapabilities());
        return HasCapability(capabilities.RootElement, "tableGridEditing");
    }, cancellation);

    public Task<EditResult> EditTableGridAsync(DocumentTarget expected, TextSelection selection, bool all,
        object action, CancellationToken cancellation, uint[]? cells = null) => Dispatch(token =>
        AdoptEditOutcome(expected, SubmitEditCommand(expected, WithCellIndices(new
        {
            command = "editTableGrid", selection, all, action,
        }, cells), token)), cancellation);

    public Task<NativeTableCellSelection?> HitTestTableBorderAsync(PageInfo page, NativeTableCellPoint point,
        double tolerance, CancellationToken cancellation) => Dispatch(token =>
    {
        if (tableBorderHitTestAvailable is null)
        {
            using JsonDocument capabilities = ReadSuccess(RhwpNative.SessionCapabilities());
            tableBorderHitTestAvailable = HasCapability(capabilities.RootElement, "tableBorderHitTest");
        }
        if (tableBorderHitTestAvailable != true)
            return null;

        JsonElement reply = Submit(EnsureWorker(), new
        {
            op = "tableCellSelection", target = page.Target, page.FontGeneration, page.Page,
            point, outerBorderTolerance = tolerance,
        }, token, interactive: true);
        return ReadTableCellSelection(page, reply);
    }, cancellation);

    public async Task<NativeTableCellSelection?> SelectTableCellsAsync(PageInfo page, CancellationToken cancellation,
        TextPosition? anchor = null, TextPosition? focus = null, NativeTableCellPoint? point = null,
        string? movement = null, bool extend = false, bool all = false, uint[]? cells = null)
    {
        var selection = await Dispatch(token =>
        {
            if (tableCellSelectionAvailable is null)
            {
                using JsonDocument capabilities = ReadSuccess(RhwpNative.SessionCapabilities());
                tableCellSelectionAvailable = HasCapability(capabilities.RootElement, "tableCellSelection");
            }
            if (tableCellSelectionAvailable != true)
                return null;

            JsonElement reply = Submit(EnsureWorker(), WithCellIndices(new
            {
                op = "tableCellSelection", target = page.Target, page.FontGeneration, page.Page,
                anchor, focus, point, movement, extend, all,
            }, cells), token, interactive: true);
            return ReadTableCellSelection(page, reply);
        }, cancellation);
        if (all && selection is not null)
        {
            bool allowed = await CanDeleteTableAsync(page, selection.Anchor, null, cancellation);
            return selection with { CanDeleteTable = allowed };
        }
        return selection;
    }

    private static NativeTableCellSelection? ReadTableCellSelection(PageInfo page, JsonElement reply)
    {
        if (reply.GetProperty("kind").GetString() != "tableCellSelection" ||
            Read<DocumentTarget>(reply.GetProperty("target")) != page.Target ||
            reply.GetProperty("fontGeneration").GetUInt64() != page.FontGeneration ||
            reply.GetProperty("page").GetUInt32() != page.Page)
            throw new InvalidDataException("표 셀을 선택하는 동안 문서가 바뀌었습니다.");

        return reply.GetProperty("selection").Deserialize<NativeTableCellSelection>(WireJson);
    }
}
