using System.Text.Json.Nodes;

namespace Rhwp.WinUI;

internal sealed partial class NativeWorkerDispatcher
{
    public Task<(JsonObject Values, bool Editable)> ReadTextShapeAsync(DocumentTarget target,
        TextSelection selection, bool cellBlock, CancellationToken cancellation, uint[]? cells = null) => Dispatch(token =>
    {
        var reply = Submit(EnsureWorker(), WithCellIndices(new { op = "textShape", target, selection, cellBlock }, cells), token);
        if (reply.GetProperty("kind").GetString() != "textShape" ||
            Read<DocumentTarget>(reply.GetProperty("target")) != target ||
            JsonNode.Parse(reply.GetProperty("values").GetRawText()) is not JsonObject values ||
            values["paragraph"] is not JsonObject || values["character"] is not JsonObject)
            throw new InvalidDataException("문서의 글자·문단 모양을 읽을 수 없습니다.");
        return (values, reply.GetProperty("editable").GetBoolean());
    }, cancellation);

    public Task<EditResult> FormatTextShapeAsync(DocumentTarget target, TextSelection selection, bool cellBlock,
        bool paragraph, JsonObject patch, CancellationToken cancellation, uint[]? cells = null) =>
        ApplyFormattingCommand(target, WithCellIndices(new { command = "formatTextShape", selection, cellBlock,
            paragraph = paragraph ? patch : new JsonObject(), character = paragraph ? new JsonObject() : patch }, cells),
            cancellation);
}
