using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed record NativeTableCellSelection(TextPosition Anchor, TextPosition Focus, CaretBounds[] Bounds,
    ushort RowCount, ushort ColumnCount, int SelectedCellCount);
internal sealed record NativeTableCellPoint(double X, double Y);

internal sealed partial class NativeWorkerDispatcher
{
    private bool? tableCellSelectionAvailable;
    private bool? tableBorderHitTestAvailable;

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

    public Task<NativeTableCellSelection?> SelectTableCellsAsync(PageInfo page, CancellationToken cancellation,
        TextPosition? anchor = null, TextPosition? focus = null, NativeTableCellPoint? point = null,
        string? movement = null, bool extend = false, bool all = false) => Dispatch(token =>
    {
        if (tableCellSelectionAvailable is null)
        {
            using JsonDocument capabilities = ReadSuccess(RhwpNative.SessionCapabilities());
            tableCellSelectionAvailable = HasCapability(capabilities.RootElement, "tableCellSelection");
        }
        if (tableCellSelectionAvailable != true)
            return null;

        JsonElement reply = Submit(EnsureWorker(), new
        {
            op = "tableCellSelection", target = page.Target, page.FontGeneration, page.Page,
            anchor, focus, point, movement, extend, all,
        }, token, interactive: true);
        return ReadTableCellSelection(page, reply);
    }, cancellation);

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
