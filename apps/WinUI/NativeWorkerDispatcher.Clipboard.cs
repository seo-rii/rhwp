using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rhwp.WinUI;

internal sealed record ClipboardSelection([property: JsonRequired] string PlainText, string? Html);

internal sealed record ClipboardFragment(ClipboardSelection Selection, byte[] Bytes);

internal sealed partial class NativeWorkerDispatcher
{
    private const int MaxNativeClipboardBytes = 1024 * 1024;
    internal const int MaxClipboardFragmentBytes = 16 * 1024 * 1024;
    private bool? richClipboardAvailable;

    internal Task<bool> SupportsClipboardFragmentsAsync(CancellationToken cancellation) => Dispatch(_ =>
    {
        if (richClipboardAvailable is bool supported) return supported;
        using var capabilities = ReadSuccess(RhwpNative.SessionCapabilities());
        bool available = HasCapability(capabilities.RootElement, "richClipboardFragments");
        richClipboardAvailable = available;
        return available;
    }, cancellation);

    internal Task<ClipboardFragment> CopyFragmentAsync(DocumentTarget target, object source,
        CancellationToken cancellation) => ReadFragmentAsync(target, source,
            (selection, buffer, length) => new ClipboardFragment(selection, CopyExactBuffer(buffer, length)), cancellation);

    private Task<T> ReadFragmentAsync<T>(DocumentTarget target, object source,
        Func<ClipboardSelection, ulong, int, T> read, CancellationToken cancellation) => Dispatch(token =>
    {
        JsonElement reply = Submit(EnsureWorker(), new { op = "copyFragment", target, source }, token);
        ulong buffer = reply.GetProperty("buffer").GetUInt64();
        try
        {
            token.ThrowIfCancellationRequested();
            int length = reply.GetProperty("byteLength").GetInt32();
            if (reply.GetProperty("kind").GetString() != "clipboardFragment" ||
                Read<DocumentTarget>(reply.GetProperty("target")) != target || length is <= 0 or > MaxClipboardFragmentBytes)
                throw new InvalidDataException("복사한 문서 조각의 크기 또는 문서 버전이 올바르지 않습니다.");
            return read(ReadClipboardSelection(reply), buffer, length);
        }
        finally { ReleaseBuffer(buffer); }
    }, cancellation);

    internal async Task<string> ReadAgentSelectionTextAsync(DocumentTarget target, TextSelection selection,
        CancellationToken cancellation)
    {
        try { return (await CopySelectionAsync(target, cancellation, selection).ConfigureAwait(false)).PlainText; }
        catch (NativeRequestException error) when (error.Code == "unsupported")
        {
            // Scalar copy cannot read a cell paragraph containing a control. The
            // fragment's plain text contains only the selected paragraphs, even
            // when the same selection also carries an inline table or image.
            if (!await SupportsClipboardFragmentsAsync(cancellation).ConfigureAwait(false)) throw;
            return await ReadFragmentAsync(target, new { kind = "text", selection },
                (selected, _, _) => selected.PlainText, cancellation).ConfigureAwait(false);
        }
    }

    internal Task<EditResult> RemoveFragmentAsync(DocumentTarget target, object source, CancellationToken cancellation) =>
        ApplyEdit(target, new { op = "removeFragment", target, source }, cancellation);

    internal Task<EditResult> PasteFragmentAsync(DocumentTarget target, byte[] bytes, CancellationToken cancellation) => Dispatch(token =>
    {
        if (bytes.Length is <= 0 or > MaxClipboardFragmentBytes) throw new InvalidDataException("문서 조각 크기가 올바르지 않습니다.");
        ulong handle = EnsureWorker();
        using var submitted = Send(new { op = "workerPasteFragment", worker = handle, target }, bytes);
        ulong id = submitted.RootElement.GetProperty("requestId").GetUInt64();
        var reply = GetCompleted(Poll(handle, id, token, interactive: true));
        if (reply.GetProperty("kind").GetString() != "edited") throw new InvalidDataException("붙여넣기 응답이 올바르지 않습니다.");
        return AdoptEditOutcome(target, reply);
    }, cancellation);

    private static ClipboardSelection ReadClipboardSelection(JsonElement reply)
    {
        ClipboardSelection copied = Read<ClipboardSelection>(reply.GetProperty("payload"));
        if (copied.PlainText is null || Encoding.UTF8.GetByteCount(copied.PlainText) +
            (long)Encoding.UTF8.GetByteCount(copied.Html ?? "") > MaxNativeClipboardBytes)
            throw new InvalidDataException("Native 클립보드 데이터의 크기 또는 형식이 올바르지 않습니다.");
        return copied;
    }

    public Task<ClipboardSelection> CopySelectionAsync(DocumentTarget expected, CancellationToken cancellation,
        TextSelection? expectedSelection = null) =>
        Dispatch(token =>
        {
            ulong handle = EnsureWorker();
            if (expectedSelection is not null)
            {
                var info = AdoptInfo(Submit(handle, new { op = "info" }, token, interactive: true), expected);
                if (!info.Editing || info.CompositionId is not null || info.Selection is not { } actual ||
                    !LocalAgentReview.SamePosition(actual.Anchor, expectedSelection.Anchor) ||
                    !LocalAgentReview.SamePosition(actual.Focus, expectedSelection.Focus))
                    throw new InvalidOperationException("선택 영역이 바뀌었습니다. 현재 범위를 다시 선택하세요.");
            }
            JsonElement reply = Submit(handle, new { op = "copySelection", target = expected }, token);
            if (reply.GetProperty("kind").GetString() != "clipboard" ||
                reply.GetProperty("outcome").ValueKind != JsonValueKind.Null)
                throw new InvalidDataException("Native 복사 응답이 올바르지 않습니다.");

            return ReadClipboardSelection(reply);
        }, cancellation);

    // The host publishes the copied content first. Delete the captured range,
    // since selection changes can leave the document revision unchanged.
    public Task<EditResult> CutSelectionAsync(DocumentTarget expected, TextSelection copiedSelection,
        CancellationToken cancellation) =>
        ApplyEdit(expected, new { op = "replaceRange", target = expected, selection = copiedSelection, text = "" },
            cancellation);

    public Task<EditResult> PasteTextAsync(DocumentTarget expected, string text, CancellationToken cancellation)
    {
        ValidatePasteSize(text);
        return ApplyEdit(expected, new { op = "pasteText", target = expected, text }, cancellation);
    }

    public Task<EditResult> PasteHtmlAsync(DocumentTarget expected, string html, CancellationToken cancellation)
    {
        ValidatePasteSize(html);
        return ApplyEdit(expected, new { op = "pasteHtml", target = expected, html }, cancellation);
    }

    private static void ValidatePasteSize(string content)
    {
        if (Encoding.UTF8.GetByteCount(content) > MaxNativeClipboardBytes)
            throw new ArgumentException("클립보드 내용은 1 MiB까지 붙여넣을 수 있습니다.", nameof(content));
    }
}
