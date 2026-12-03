using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed partial class NativeWorkerDispatcher
{
    public Task<(LivePdfLimits? Pdf, int? MarkupBytes, bool Docx)> GetDocumentExportCapabilitiesAsync(CancellationToken cancellation) =>
        Dispatch(_ =>
        {
            using var response = ReadSuccess(RhwpNative.SessionCapabilities());
            JsonElement capabilities = response.RootElement;
            bool docx = capabilities.TryGetProperty("documentDocxExport", out JsonElement value)
                && value.ValueKind == JsonValueKind.True;
            return (LivePdfContract.Limits(capabilities), ReadDocumentMarkupLimit(capabilities), docx);
        }, cancellation);

    public Task<byte[]> ExportPagePdfAsync(PageInfo page, int maxOutputBytes, CancellationToken cancellation) =>
        Dispatch(token => ExportPagePdf(page, maxOutputBytes, token), cancellation);

    public Task<byte[]> ExportDocumentPdfAsync(PageInfo page, int maxOutputBytes, CancellationToken cancellation,
        Action<uint, uint>? reportPages = null) =>
        Dispatch(token => ExportDocumentPdf(page, maxOutputBytes, token, reportPages), cancellation);

    private static LivePdfLimits? ReadLivePdfLimits()
    {
        using var response = ReadSuccess(RhwpNative.SessionCapabilities());
        return LivePdfContract.Limits(response.RootElement);
    }

    private byte[] ExportPagePdf(PageInfo page, int maxOutputBytes, CancellationToken cancellation)
    {
        LivePdfLimits limits = ReadLivePdfLimits() ??
            throw new NotSupportedException("이 Native 라이브러리는 열린 문서의 PDF 출력을 지원하지 않습니다.");
        if (maxOutputBytes <= 0 || maxOutputBytes > limits.MaxOutputBytes)
            throw new ArgumentOutOfRangeException(nameof(maxOutputBytes));
        if (page.Page >= page.PageCount)
            throw new ArgumentOutOfRangeException(nameof(page));

        return ReadPdf(new
        {
            op = "exportPdf",
            target = page.Target,
            page.FontGeneration,
            firstPage = page.Page,
            pageCount = 1,
            maxOutputBytes,
        }, page, page.Page, 1, maxOutputBytes, cancellation);
    }

    private byte[] ExportDocumentPdf(PageInfo page, int maxOutputBytes, CancellationToken cancellation,
        Action<uint, uint>? reportPages)
    {
        var limits = ReadLivePdfLimits();
        if (limits?.MaxDocumentOutputBytes is not int maxBytes)
            throw new NotSupportedException("이 Native 라이브러리는 전체 문서의 PDF 출력을 지원하지 않습니다.");
        if (maxOutputBytes <= 0 || maxOutputBytes > maxBytes)
            throw new ArgumentOutOfRangeException(nameof(maxOutputBytes));
        if (page.PageCount == 0)
            throw new ArgumentOutOfRangeException(nameof(page));

        var progress = limits.DocumentProgress && reportPages is not null
            ? new PdfPageProgress(page.PageCount, reportPages) : null;
        return ReadPdf(new
        {
            op = "exportDocumentPdf",
            target = page.Target,
            page.FontGeneration,
            maxOutputBytes,
        }, page, 0, page.PageCount, maxOutputBytes, cancellation, progress);
    }

    private byte[] ReadPdf(object command, PageInfo page, uint firstPage, uint pageCount, int maxOutputBytes,
        CancellationToken cancellation, PdfPageProgress? progress = null)
    {
        JsonElement receipt = Submit(EnsureWorker(), command, cancellation, pageProgress: progress);
        ulong buffer = receipt.GetProperty("buffer").GetUInt64();
        try
        {
            cancellation.ThrowIfCancellationRequested();
            int length = LivePdfContract.ValidateReceipt(receipt, page, firstPage, pageCount, maxOutputBytes);
            byte[] bytes = CopyExactBuffer(buffer, length);
            LivePdfContract.ValidateBytes(bytes);
            cancellation.ThrowIfCancellationRequested();
            return bytes;
        }
        finally
        {
            ReleaseBuffer(buffer);
        }
    }
}
