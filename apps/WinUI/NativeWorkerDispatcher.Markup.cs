using System.Text.Json;

namespace Rhwp.WinUI;

internal enum DocumentMarkupFormat { Html, WordCompatible, Docx }

internal sealed partial class NativeWorkerDispatcher
{
    private static int? ReadDocumentMarkupLimit(JsonElement capabilities) =>
        capabilities.TryGetProperty("maxDocumentMarkupBytes", out JsonElement limit) &&
        limit.ValueKind == JsonValueKind.Number && limit.TryGetInt32(out int size) && size > 0
            ? Math.Min(size, MaxDocumentBytes)
            : null;

    public Task<byte[]> ExportDocumentMarkupAsync(DocumentTarget expected, DocumentMarkupFormat format,
        int maxOutputBytes, CancellationToken cancellation) => Dispatch(token =>
    {
        if (maxOutputBytes <= 0 || maxOutputBytes > MaxDocumentBytes)
            throw new ArgumentOutOfRangeException(nameof(maxOutputBytes));

        string formatName = format switch
        {
            DocumentMarkupFormat.Html => "html",
            DocumentMarkupFormat.WordCompatible => "wordHtml",
            DocumentMarkupFormat.Docx => "docx",
            _ => throw new ArgumentOutOfRangeException(nameof(format)),
        };
        JsonElement receipt = Submit(EnsureWorker(), new
        {
            op = "exportDocumentMarkup",
            target = expected,
            format = formatName,
            maxOutputBytes,
        }, token);
        ulong buffer = receipt.GetProperty("buffer").GetUInt64();
        try
        {
            token.ThrowIfCancellationRequested();
            int length = receipt.GetProperty("byteLength").GetInt32();
            if (receipt.GetProperty("kind").GetString() != "documentMarkup" ||
                Read<DocumentTarget>(receipt.GetProperty("target")) != expected ||
                receipt.GetProperty("format").GetString() != formatName ||
                length <= 0 || length > maxOutputBytes)
                throw new InvalidDataException("내보낼 문서의 버전, 형식 또는 크기가 올바르지 않습니다.");

            byte[] bytes = CopyExactBuffer(buffer, length);
            token.ThrowIfCancellationRequested();
            return bytes;
        }
        finally
        {
            ReleaseBuffer(buffer);
        }
    }, cancellation);
}
