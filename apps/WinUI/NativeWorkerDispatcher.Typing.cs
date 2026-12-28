using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rhwp.WinUI;

/// <summary>글자판이나 메뉴로 넣지만 일반 글자는 아닌 것.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter<NativeTextControl>))]
internal enum NativeTextControl { Tab, LineBreak, NonBreakingSpace, FixedWidthSpace }

internal sealed record NativeTypingFeatures(bool TextControls, bool Words, bool Overwrite, bool TabKey,
    bool DocumentEdges, int HtmlObjectBytes)
{
    public static NativeTypingFeatures None { get; } = new(false, false, false, false, false, 0);

    public static NativeTypingFeatures Read(JsonElement capabilities) => new(
        NativeWorkerDispatcher.HasCapability(capabilities, "insertTextControls"),
        NativeWorkerDispatcher.HasCapability(capabilities, "wordEditing"),
        NativeWorkerDispatcher.HasCapability(capabilities, "overwriteTyping"),
        NativeWorkerDispatcher.HasCapability(capabilities, "tabKeyCommands"),
        NativeWorkerDispatcher.HasCapability(capabilities, "documentEdgeMovement"),
        NativeWorkerDispatcher.HasCapability(capabilities, "htmlObjectPaste")
            ? capabilities.GetProperty("maxHtmlObjectBytes").GetInt32() : 0);
}

internal sealed partial class NativeWorkerDispatcher
{
    public Task<NativeTypingFeatures> ReadTypingFeaturesAsync(CancellationToken cancellation) => Dispatch(_ =>
    {
        using JsonDocument report = ReadSuccess(RhwpNative.SessionCapabilities());
        return NativeTypingFeatures.Read(report.RootElement);
    }, cancellation);

    public Task<EditResult> InsertTextControlAsync(DocumentTarget expected, NativeTextControl control,
        CancellationToken cancellation) => EditCommandAsync(expected,
            new { command = "insertTextControl", control }, cancellation);

    public Task<EditResult> OverwriteTextAsync(DocumentTarget expected, string text, CancellationToken cancellation) =>
        EditCommandAsync(expected, new { command = "overwriteText", text }, cancellation);

    public Task<EditResult> SetHangingIndentAsync(DocumentTarget expected, CancellationToken cancellation) =>
        EditCommandAsync(expected, new { command = "setHangingIndent" }, cancellation);

    public Task<EditResult> AdvanceTableCellAsync(DocumentTarget expected, CancellationToken cancellation) =>
        EditCommandAsync(expected, new { command = "advanceTableCell" }, cancellation);

    public Task<EditResult> BeginOverwriteCompositionAsync(DocumentTarget expected, CancellationToken cancellation) =>
        ApplyEdit(expected, new { op = "beginOverwriteComposition", target = expected }, cancellation);

    /// <summary>표와 data URI 그림까지 문서 개체로 넣는다.</summary>
    public Task<EditResult> PasteHtmlObjectsAsync(DocumentTarget expected, string html, CancellationToken cancellation) =>
        Dispatch(token =>
        {
            ulong handle = EnsureWorker();
            using var submitted = Send(new { op = "workerPasteHtml", worker = handle, target = expected },
                Encoding.UTF8.GetBytes(html));
            ulong id = submitted.RootElement.GetProperty("requestId").GetUInt64();
            JsonElement reply = GetCompleted(Poll(handle, id, token, interactive: true));
            if (reply.GetProperty("kind").GetString() != "edited")
                throw new InvalidDataException("붙여넣기 응답이 올바르지 않습니다.");
            return AdoptEditOutcome(expected, reply);
        }, cancellation);

    /// <summary>결과로 새 선택만 필요한 편집 명령.</summary>
    private Task<EditResult> EditCommandAsync(DocumentTarget expected, object command, CancellationToken cancellation) =>
        Dispatch(token => AdoptEditOutcome(expected, SubmitEditCommand(expected, command, token)), cancellation);
}
