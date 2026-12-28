using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rhwp.WinUI;

internal sealed record NativePictureLimits(int InputBytes, int MaxDimension, bool SupportsCellInsertion,
    bool SupportsMove = false);
internal sealed record NativePictureAddress(uint Section, uint Paragraph, uint Control,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CellPathEntry[]? CellPath = null)
{
    public bool Matches(NativePictureAddress other) =>
        Section == other.Section && Paragraph == other.Paragraph && Control == other.Control &&
        (CellPath ?? []).SequenceEqual(other.CellPath ?? []);
}
internal sealed record NativePictureProperties(uint Width, uint Height, uint OriginalWidth, uint OriginalHeight,
    bool TreatAsChar, bool SizeProtect, bool Locked, NativeObjectPlacement? Placement = null,
    NativePictureCaption? Caption = null, NativePictureTransform? Transform = null,
    int CropExtentWidth = 0, int CropExtentHeight = 0,
    NativePictureCaptionParagraph[]? CaptionParagraphs = null, string? Description = null);
internal sealed record NativePictureTransform(short RotationAngle, bool HorzFlip, bool VertFlip,
    int CropLeft, int CropTop, int CropRight, int CropBottom);
internal sealed record NativePictureCaption(string Text, bool Exists);
internal sealed record NativePictureCaptionParagraph(string Text, bool Editable);
internal sealed record NativeObjectPlacement(bool TreatAsChar, string HorzRelTo, string HorzAlign, int HorzOffset,
    string VertRelTo, string VertAlign, int VertOffset, string TextWrap, bool AllowOverlap);
internal sealed record NativePictureObject(NativePictureAddress Address, CaretBounds Bounds,
    NativePictureProperties Properties, bool CanResize, bool? CanDelete = null, bool CanDescribe = false)
{
    public bool DeletionAllowed => !Properties.Locked && CanDelete != false;
}

internal sealed partial class NativeWorkerDispatcher
{
    private static NativePictureLimits? ReadPictureLimits(JsonElement capabilities)
    {
        int maxInput = HasCapability(capabilities, "insertPicture")
            ? capabilities.GetProperty("maxPictureBytes").GetInt32() : 0;
        int maxDimension = HasCapability(capabilities, "pictureObjectProperties")
            ? capabilities.GetProperty("maxPictureObjectSize").GetInt32() : 0;
        return maxInput > 0 || maxDimension > 0
            ? new NativePictureLimits(maxInput, maxDimension, HasCapability(capabilities, "insertPictureInCell"),
                HasCapability(capabilities, "movePictureObject"))
            : null;
    }

    public Task<EditResult> InsertPictureAsync(DocumentTarget expected, byte[] bytes, CancellationToken cancellation) =>
        SendPictureAsync(expected, bytes, null, cancellation);

    internal Task<EditResult> InsertAddressedPictureAsync(DocumentTarget expected, byte[] bytes, bool atEnd, TextPosition anchor,
        double? widthMm, CancellationToken cancellation)
    {
        object placement = atEnd ? new { kind = "end" }
            : anchor.CellPath.Length != 0 ? new { kind = "cell", position = anchor }
            : new { kind = "after", anchor.Section, anchor.Paragraph, anchor.ScalarOffset };
        return SendPictureAsync(expected, bytes, new { placement, widthMm }, cancellation);
    }

    private Task<EditResult> SendPictureAsync(DocumentTarget expected, byte[] bytes, object? options, CancellationToken cancellation) =>
        Dispatch(token =>
        {
            ulong handle = EnsureWorker();
            object request = options is null ? new { op = "workerInsertPicture", worker = handle, target = expected } :
                new { op = "workerInsertPictureAt", worker = handle, target = expected, options };
            using var submitted = Send(request, bytes);
            ulong requestId = submitted.RootElement.GetProperty("requestId").GetUInt64();
            JsonElement reply = GetCompleted(Poll(handle, requestId, token, interactive: true));
            if (reply.GetProperty("kind").GetString() != "edited")
                throw new InvalidDataException("Native 그림 삽입 응답이 올바르지 않습니다.");
            return AdoptEditOutcome(expected, reply);
        }, cancellation);

    public Task<NativePictureObject?> GetPictureAtAsync(PageInfo page, double x, double y, CancellationToken cancellation) =>
        QueryPictureAsync(page, new { op = "pictureObjectAt", target = page.Target, page.Page, x, y }, null, cancellation);

    public Task<NativePictureObject?> GetPictureObjectAsync(PageInfo page, NativePictureAddress address,
        CancellationToken cancellation) =>
        QueryPictureAsync(page, new { op = "pictureObject", target = page.Target, page.Page, address }, address, cancellation);

    private Task<NativePictureObject?> QueryPictureAsync(PageInfo page, object query, NativePictureAddress? expectedAddress,
        CancellationToken cancellation) =>
        Dispatch<NativePictureObject?>(token =>
        {
            JsonElement reply = Submit(EnsureWorker(), query, token, interactive: true);
            ValidateDrawingObjectReply(page, reply);
            NativePictureObject? picture = ReadPictureObject(reply);
            if (expectedAddress is not null && picture is not null && !picture.Address.Matches(expectedAddress))
                throw new InvalidDataException("Native 그림의 문서 위치가 일치하지 않습니다.");
            return picture;
        }, cancellation);

    private static NativePictureObject? ReadPictureObject(JsonElement reply)
    {
        JsonElement value = reply.GetProperty("picture");
        if (value.ValueKind == JsonValueKind.Null)
            return null;
        NativePictureObject picture = Read<NativePictureObject>(value);
        if (picture.Address is null || picture.Properties is null ||
            picture.Bounds is not { Width: > 0, Height: > 0 } bounds ||
            !double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y) ||
            !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height) ||
            picture.Properties.CaptionParagraphs?.Any(item => item?.Text is null) == true)
            throw new InvalidDataException("Native 그림 영역을 읽을 수 없습니다.");
        return picture;
    }

    public Task<(EditResult Edit, NativePictureAddress Address)> MovePictureAsync(DocumentTarget expected,
        NativePictureAddress picture, uint sourcePage, uint page, double x, double y, double left, double top,
        CancellationToken cancellation) => Dispatch(token =>
        {
            JsonElement reply = SubmitEditCommand(expected,
                new { command = "movePictureObject", picture, sourcePage, page, x, y, left, top }, token);
            NativePictureAddress address = Read<NativePictureAddress>(reply.GetProperty("movedPicture"));
            return (AdoptEditOutcome(expected, reply), address);
        }, cancellation);

    public Task<EditResult> ResizePictureObjectAsync(DocumentTarget expected, NativePictureAddress picture,
        uint width, uint height, CancellationToken cancellation) =>
        Dispatch(token => AdoptEditOutcome(expected,
            SubmitEditCommand(expected, new { command = "resizePictureObject", picture, width, height }, token)), cancellation);

    public Task<EditResult> TransformPictureAsync(DocumentTarget expected, NativePictureAddress picture,
        NativePictureTransform transform, CancellationToken cancellation) => ApplyFormattingCommand(expected,
            new { command = "updatePictureObject", picture, transform }, cancellation);

    public Task<EditResult> UpdatePictureObjectAsync(DocumentTarget expected, NativePictureAddress picture,
        uint? width, uint? height, NativeObjectPlacement? placement, string? captionText, CancellationToken cancellation,
        IReadOnlyDictionary<int, string>? captionParagraphEdits = null, string? description = null)
    {
        var update = new Dictionary<string, object?>
        {
            ["command"] = "updatePictureObject", ["picture"] = picture,
            ["width"] = width, ["height"] = height, ["placement"] = placement,
        };
        if (captionParagraphEdits is null)
            update["captionText"] = captionText;
        else
            update["captionParagraphEdits"] = captionParagraphEdits;
        if (description is not null)
            update["description"] = description;
        return ApplyFormattingCommand(expected, update, cancellation);
    }
}
