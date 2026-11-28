using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed record NativeDrawingShapeAddress(uint Section, uint Paragraph, uint Control, CellPathEntry[] CellPath);
internal sealed record NativeDrawingShapeObject(NativeDrawingShapeAddress Address, CaretBounds Bounds, string ShapeType);
internal sealed record NativeDrawingObjectHit(NativePictureObject? Picture, NativeDrawingShapeObject? Shape);

internal sealed partial class NativeWorkerDispatcher
{
    private bool drawingObjectSelectionAvailable;

    public Task<NativeDrawingObjectHit?> GetDrawingObjectAtAsync(PageInfo page, double x, double y, bool includePictures,
        CancellationToken cancellation) => Dispatch<NativeDrawingObjectHit?>(token =>
    {
        ulong handle = EnsureWorker();
        if (!drawingObjectSelectionAvailable && !includePictures)
            return null;

        object query = drawingObjectSelectionAvailable
            ? new { op = "pictureObjectAt", target = page.Target, page.Page, x, y, includeShapes = true }
            : new { op = "pictureObjectAt", target = page.Target, page.Page, x, y };
        JsonElement reply = Submit(handle, query, token, interactive: true);
        ValidateDrawingObjectReply(page, reply);

        if (drawingObjectSelectionAvailable && reply.TryGetProperty("shape", out JsonElement value) &&
            value.ValueKind != JsonValueKind.Null)
        {
            NativeDrawingShapeObject shape = Read<NativeDrawingShapeObject>(value);
            if (shape.Address is null || shape.Address.CellPath is null || string.IsNullOrWhiteSpace(shape.ShapeType) ||
                shape.Bounds is not { Width: > 0, Height: > 0 } bounds ||
                !double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y) ||
                !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height))
                throw new InvalidDataException("Native 도형 영역을 읽을 수 없습니다.");
            return new(null, shape);
        }

        return includePictures && ReadPictureObject(reply) is { } picture ? new(picture, null) : null;
    }, cancellation);

    private static void ValidateDrawingObjectReply(PageInfo page, JsonElement reply)
    {
        if (reply.GetProperty("kind").GetString() != "pictureObject" ||
            Read<DocumentTarget>(reply.GetProperty("target")) != page.Target ||
            reply.GetProperty("fontGeneration").GetUInt64() != page.FontGeneration ||
            reply.GetProperty("page").GetUInt32() != page.Page)
            throw new InvalidDataException("Native 개체의 문서 위치가 일치하지 않습니다.");
    }
}
