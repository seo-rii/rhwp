using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed partial class NativeWorkerDispatcher
{
    public Task<LivePdfLimits?> GetLivePdfLimitsAsync(CancellationToken cancellation) =>
        Dispatch(_ => ReadLivePdfLimits(), cancellation);

    public Task<byte[]> ExportPagePdfAsync(PageInfo page, int maxOutputBytes, CancellationToken cancellation) =>
        Dispatch(token => ExportPdf(page, page.Page, 1, maxOutputBytes, token), cancellation);

    /// <summary>
    /// Writes every page of the revision <paramref name="page"/> names, unsaved
    /// edits included. A document over the Native page or byte limit fails
    /// as a whole, so no partial PDF reaches the caller.
    /// </summary>
    public Task<byte[]> ExportDocumentPdfAsync(PageInfo page, int maxOutputBytes, CancellationToken cancellation) =>
        Dispatch(token =>
        {
            try
            {
                return ExportPdf(page, 0, page.PageCount, maxOutputBytes, token);
            }
            catch (NativeRequestException error) when (error.Code == "limitExceeded")
            {
                throw new LivePdfLimitException(PdfOpenContract.ByteLimitMessage(maxOutputBytes), error);
            }
        }, cancellation);

    private static LivePdfLimits? ReadLivePdfLimits()
    {
        using var response = ReadSuccess(RhwpNative.SessionCapabilities());
        return LivePdfContract.Limits(response.RootElement);
    }

    private byte[] ExportPdf(PageInfo page, uint firstPage, uint pageCount, int maxOutputBytes,
        CancellationToken cancellation)
    {
        LivePdfLimits limits = ReadLivePdfLimits() ??
            throw new NotSupportedException("이 Native 라이브러리는 열린 문서의 PDF 출력을 지원하지 않습니다.");
        if (maxOutputBytes <= 0 || maxOutputBytes > limits.MaxOutputBytes)
            throw new ArgumentOutOfRangeException(nameof(maxOutputBytes));
        if (pageCount == 0 || firstPage >= page.PageCount || pageCount > page.PageCount - firstPage)
            throw new ArgumentOutOfRangeException(nameof(page));
        if (pageCount > limits.MaxPages)
            throw new LivePdfLimitException(PdfOpenContract.PageLimitMessage(pageCount, limits.MaxPages));

        JsonElement receipt = Submit(EnsureWorker(), new
        {
            op = "exportPdf",
            target = page.Target,
            page.FontGeneration,
            firstPage,
            pageCount,
            maxOutputBytes,
        }, cancellation);

        ulong buffer = receipt.GetProperty("buffer").GetUInt64();
        try
        {
            cancellation.ThrowIfCancellationRequested();
            int length = LivePdfContract.ValidateReceipt(receipt, page, maxOutputBytes, firstPage, pageCount);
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
