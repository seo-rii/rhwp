using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rhwp.WinUI;

internal sealed record NativeDrawingShapeAddress(uint Section, uint Paragraph, uint Control,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CellPathEntry[]? CellPath = null)
{
    internal bool Matches(NativeDrawingShapeAddress other) => Section == other.Section && Paragraph == other.Paragraph &&
        Control == other.Control && (CellPath ?? []).SequenceEqual(other.CellPath ?? []);

    internal bool IsTextBoxParagraph(TextPosition position) =>
        position.CellPath.Length == (CellPath?.Length ?? 0) + 1 && OwnsText(position);

    internal bool OwnsText(TextPosition position)
    {
        CellPathEntry[] parent = CellPath ?? [];
        return Section == position.Section && Paragraph == position.Paragraph && position.CellPath.Length > parent.Length &&
            position.CellPath.AsSpan(0, parent.Length).SequenceEqual(parent) &&
            position.CellPath[parent.Length] is { Cell: 0 } owner && owner.Control == Control;
    }
}
internal sealed record NativeShapeDetails(NativeDrawingShapeAddress Address, bool Editable, bool CanEditText,
    TextPosition? TextStart, JsonElement Properties);
internal sealed record OriginalPicture(byte[] Bytes, string Extension, string MimeType)
{
    internal static string FileExtension(string? nativeExtension)
    {
        if (string.IsNullOrEmpty(nativeExtension) || nativeExtension.Length > 16 ||
            !nativeExtension.All(char.IsAsciiLetterOrDigit))
            throw new InvalidDataException("원본 그림의 확장자를 확인할 수 없습니다.");
        return "." + nativeExtension;
    }
}

internal sealed record NativeDrawingShapeObject(NativeDrawingShapeAddress Address, CaretBounds Bounds, string ShapeType)
{
    internal bool IsInsideTextArea(double x, double y, double edge)
    {
        if (x <= Bounds.X + edge || x >= Bounds.X + Bounds.Width - edge ||
            y <= Bounds.Y + edge || y >= Bounds.Y + Bounds.Height - edge)
            return false;
        if (!ShapeType.Equals("ellipse", StringComparison.OrdinalIgnoreCase))
            return true;
        double dx = (x - Bounds.X - Bounds.Width / 2) / (Bounds.Width / 2 - edge);
        double dy = (y - Bounds.Y - Bounds.Height / 2) / (Bounds.Height / 2 - edge);
        return dx * dx + dy * dy < 1;
    }
}
internal sealed record NativeDrawingObjectHit(NativePictureObject? Picture, NativeDrawingShapeObject? Shape,
    NativeEquationObject? Equation = null);

internal sealed partial class NativeWorkerDispatcher
{
    private bool drawingObjectSelectionAvailable;

    internal bool ShapePropertiesAvailable { get; private set; }
    internal bool ShapeTextAvailable { get; private set; }
    internal bool OriginalPictureAvailable { get; private set; }

    public Task<NativeShapeDetails?> GetShapeDetailsAsync(DocumentTarget expected, NativeDrawingShapeAddress address,
        CancellationToken cancellation) => Dispatch<NativeShapeDetails?>(token =>
    {
        ulong handle = EnsureWorker();
        if (!ShapePropertiesAvailable)
            return null;
        JsonElement reply = Submit(handle, new { op = "shapeObject", target = expected, address }, token, interactive: true);
        if (reply.GetProperty("kind").GetString() != "shapeObject" ||
            Read<DocumentTarget>(reply.GetProperty("target")) != expected)
            throw new InvalidDataException("도형 속성의 문서 버전이 일치하지 않습니다.");
        if (reply.GetProperty("shape") is { ValueKind: JsonValueKind.Null })
            return null;
        NativeShapeDetails details = Read<NativeShapeDetails>(reply.GetProperty("shape"));
        if (details.Address is null || !address.Matches(details.Address) || details.Properties.ValueKind != JsonValueKind.Object ||
            (details.TextStart is { } start && !address.OwnsText(start)))
            throw new InvalidDataException("도형 속성의 문서 위치가 일치하지 않습니다.");
        return details;
    }, cancellation);

    public Task<EditResult> UpdateShapeObjectAsync(DocumentTarget expected, NativeDrawingShapeAddress address,
        Dictionary<string, object> properties, CancellationToken cancellation) => Dispatch(token =>
            AdoptEditOutcome(expected, SubmitEditCommand(expected,
                new { command = "updateShapeObject", shape = address, properties }, token)), cancellation);

    public Task<EditResult> EditShapeTextAsync(DocumentTarget expected, NativeDrawingShapeAddress address,
        CancellationToken cancellation) => Dispatch(token =>
            AdoptEditOutcome(expected, SubmitEditCommand(expected, new { command = "editShapeText", shape = address }, token)),
        cancellation);

    public Task<OriginalPicture> ExportOriginalPictureAsync(DocumentTarget expected, NativePictureAddress address,
        CancellationToken cancellation) => Dispatch(token =>
    {
        JsonElement reply = Submit(EnsureWorker(), new { op = "exportPictureOriginal", target = expected, address,
            maxOutputBytes = MaxDocumentBytes }, token);
        ulong buffer = reply.GetProperty("buffer").GetUInt64();
        try
        {
            token.ThrowIfCancellationRequested();
            int length = reply.GetProperty("byteLength").GetInt32();
            string? extension = reply.GetProperty("extension").GetString();
            string? mime = reply.GetProperty("mimeType").GetString();
            if (reply.GetProperty("kind").GetString() != "pictureOriginal" ||
                Read<DocumentTarget>(reply.GetProperty("target")) != expected || length <= 0 || length > MaxDocumentBytes ||
                string.IsNullOrWhiteSpace(mime))
                throw new InvalidDataException("원본 그림의 형식 또는 크기를 확인할 수 없습니다.");
            string suffix = OriginalPicture.FileExtension(extension);
            byte[] bytes = CopyExactBuffer(buffer, length);
            token.ThrowIfCancellationRequested();
            return new OriginalPicture(bytes, suffix, mime);
        }
        finally
        {
            ReleaseBuffer(buffer);
        }
    }, cancellation);

    public Task<NativeDrawingObjectHit?> GetDrawingObjectAtAsync(PageInfo page, double x, double y, bool includePictures,
        CancellationToken cancellation) => Dispatch<NativeDrawingObjectHit?>(token =>
    {
        ulong handle = EnsureWorker();
        if (!drawingObjectSelectionAvailable && !EquationPropertiesAvailable && !includePictures)
            return null;

        object query = EquationPropertiesAvailable
            ? new { op = "pictureObjectAt", target = page.Target, page.Page, x, y, includeShapes = drawingObjectSelectionAvailable, includeEquations = true }
            : drawingObjectSelectionAvailable
            ? new { op = "pictureObjectAt", target = page.Target, page.Page, x, y, includeShapes = true }
            : new { op = "pictureObjectAt", target = page.Target, page.Page, x, y };
        JsonElement reply = Submit(handle, query, token, interactive: true);
        ValidateDrawingObjectReply(page, reply);

        if (EquationPropertiesAvailable && reply.TryGetProperty("equation", out JsonElement eq) &&
            eq.ValueKind != JsonValueKind.Null)
        {
            NativeEquationObject equation = Read<NativeEquationObject>(eq);
            if (equation.Address is null || equation.Properties is null ||
                equation.Bounds is not { Width: > 0, Height: > 0 } bounds ||
                !double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y) ||
                !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height))
                throw new InvalidDataException("Native 수식 위치를 읽을 수 없습니다.");
            return new(null, null, equation);
        }
        if (drawingObjectSelectionAvailable && reply.TryGetProperty("shape", out JsonElement value) &&
            value.ValueKind != JsonValueKind.Null)
        {
            NativeDrawingShapeObject shape = Read<NativeDrawingShapeObject>(value);
            if (shape.Address is null || string.IsNullOrWhiteSpace(shape.ShapeType) ||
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
