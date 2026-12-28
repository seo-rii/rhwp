using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed record NativeTableResizeEdge(TextPosition Position, string Axis, ushort Boundary,
    double Coordinate, double Start, double End, int MinDelta, int MaxDelta,
    uint? CellExtent = null, bool? TrailingEdge = null)
{
    internal bool Column => Axis == "column";
}

internal sealed partial class NativeWorkerDispatcher
{
    private bool? tableEdgeResizeAvailable;

    public Task<NativeTableResizeEdge?> HitTableResizeEdgeAsync(PageInfo page, NativeTableCellPoint point,
        double tolerance, CancellationToken cancellation) => Dispatch<NativeTableResizeEdge?>(token =>
    {
        if (tableEdgeResizeAvailable is null)
        {
            using JsonDocument capabilities = ReadSuccess(RhwpNative.SessionCapabilities());
            tableEdgeResizeAvailable = HasCapability(capabilities.RootElement, "tableEdgeResize");
        }
        if (tableEdgeResizeAvailable != true) return null;
        JsonElement reply = Submit(EnsureWorker(), new
        {
            op = "tableResizeEdge", target = page.Target, page.FontGeneration, page.Page, point, tolerance,
        }, token, interactive: true);
        if (reply.GetProperty("kind").GetString() != "tableResizeEdge" ||
            Read<DocumentTarget>(reply.GetProperty("target")) != page.Target ||
            reply.GetProperty("fontGeneration").GetUInt64() != page.FontGeneration ||
            reply.GetProperty("page").GetUInt32() != page.Page)
            throw new InvalidDataException("표 경계를 찾는 동안 문서가 바뀌었습니다.");
        JsonElement data = reply.GetProperty("edge");
        if (data.ValueKind == JsonValueKind.Null) return null;
        var edge = Read<NativeTableResizeEdge>(data);
        if (edge.Axis is not ("row" or "column") || edge.Position.CellPath.Length == 0 ||
            !double.IsFinite(edge.Coordinate) || !double.IsFinite(edge.Start) || !double.IsFinite(edge.End) ||
            edge.End <= edge.Start || edge.MinDelta > 0 || edge.MaxDelta < 0)
            throw new InvalidDataException("표 셀 경계 정보를 읽을 수 없습니다.");
        return edge;
    }, cancellation);

    public Task<EditResult> ResizeTableEdgeAsync(PageInfo page, NativeTableResizeEdge edge, int delta,
        CancellationToken cancellation) => Dispatch(token => AdoptEditOutcome(page.Target,
            SubmitEditCommand(page.Target, new
            {
                command = "resizeTableEdge", page.Page, page.FontGeneration, edge.Position, edge.Axis, edge.Boundary, delta,
            }, token)), cancellation);
}
