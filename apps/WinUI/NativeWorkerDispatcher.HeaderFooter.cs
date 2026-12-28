using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rhwp.WinUI;

internal sealed record NativeHeaderFooterParagraph([property: JsonRequired] bool Editable,
    [property: JsonRequired] string Text);
internal sealed record NativeHeaderFooter([property: JsonRequired] uint Section,
    [property: JsonRequired] byte ApplyTo, TextPosition? StartPosition,
    [property: JsonRequired] NativeHeaderFooterParagraph[] Paragraphs, CaretBounds? Bounds);
internal sealed record NativeWatermark([property: JsonRequired] uint Section,
    [property: JsonRequired] string Text, TextPosition? StartPosition, [property: JsonRequired] CaretBounds Bounds);
internal sealed record NativeHeaderFooterTextEdit(uint Paragraph, string Text);

internal sealed partial class NativeWorkerDispatcher
{
    public Task<(bool Edit, bool Fields, bool Watermark)> GetPageAreaEditCapabilitiesAsync(CancellationToken cancellation) => Dispatch(_ =>
    {
        using JsonDocument report = ReadSuccess(RhwpNative.SessionCapabilities());
        var capabilities = report.RootElement;
        bool edit = HasCapability(capabilities, "headerFooterEdit");
        return (edit, edit && HasCapability(capabilities, "insertDocumentReferences"),
            HasCapability(capabilities, "watermarkEdit"));
    }, cancellation);

    public Task<NativeHeaderFooter> GetHeaderFooterAsync(PageInfo current, bool isHeader,
        CancellationToken cancellation) => Dispatch(token =>
    {
        JsonElement reply = Submit(EnsureWorker(),
            new { op = "headerFooter", target = current.Target, page = current.Page, isHeader }, token, interactive: true);
        if (reply.GetProperty("kind").GetString() != "headerFooter" ||
            Read<DocumentTarget>(reply.GetProperty("target")) != current.Target)
            throw new InvalidDataException("머리말 또는 꼬리말을 조회한 문서가 바뀌었습니다.");

        NativeHeaderFooter value = Read<NativeHeaderFooter>(reply.GetProperty("headerFooter"));
        if (value.ApplyTo > 2 || value.Paragraphs is not { Length: > 0 } ||
            value.Paragraphs.Any(paragraph => paragraph?.Text is null) ||
            (value.StartPosition is { } start && start.CellPath is not { Length: 0 }))
            throw new InvalidDataException("머리말 또는 꼬리말을 읽을 수 없습니다.");

        return value;
    }, cancellation);

    public Task<NativeWatermark> GetWatermarkAsync(PageInfo current, CancellationToken cancellation) => Dispatch(token =>
    {
        JsonElement reply = Submit(EnsureWorker(), new { op = "watermark", target = current.Target, page = current.Page }, token, interactive: true);
        if (reply.GetProperty("kind").GetString() != "watermark" ||
            Read<DocumentTarget>(reply.GetProperty("target")) != current.Target)
            throw new InvalidDataException("워터마크를 조회한 문서가 바뀌었습니다.");

        var watermark = Read<NativeWatermark>(reply.GetProperty("watermark"));
        if (watermark.Text is null || watermark.Bounds is null ||
            (watermark.StartPosition is { } start && (start.Section != watermark.Section || start.CellPath is not { Length: 0 })))
            throw new InvalidDataException("워터마크를 읽을 수 없습니다.");
        return watermark;
    }, cancellation);

    public Task<EditResult> SetWatermarkAsync(DocumentTarget expected, uint section, string text,
        CancellationToken cancellation) => Dispatch(token => AdoptEditOutcome(expected, SubmitEditCommand(expected,
            new { command = "setWatermark", section, text }, token)), cancellation);

    public Task<EditResult> SetHeaderFooterTextAsync(DocumentTarget expected, uint section, bool isHeader,
        byte applyTo, NativeHeaderFooterTextEdit[] paragraphs, CancellationToken cancellation) =>
        Dispatch(token => AdoptEditOutcome(expected, SubmitEditCommand(expected,
            new { command = "setHeaderFooterText", section, isHeader, applyTo, paragraphs }, token)), cancellation);

    internal Task<EditResult> InsertHeaderFooterFieldAsync(DocumentTarget expected, TextSelection range,
        NativeHeaderFooter definition, bool isHeader, uint paragraph, uint offset, byte field,
        CancellationToken cancellation) => ApplyDocumentObjectAsync(expected, range,
            new { kind = "headerFooterField", definition.Section, isHeader, definition.ApplyTo, paragraph, offset, field },
            cancellation);
}
