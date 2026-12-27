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
        Dispatch(token => ExportPdf(ReadLivePdfLimits(), page, false, maxOutputBytes, token, null), cancellation,
            cancelAfterSuccess: false).Unwrap();

    public Task<byte[]> ExportDocumentPdfAsync(PageInfo page, int maxOutputBytes, CancellationToken cancellation,
        Action<uint, uint>? reportPages = null) =>
        Dispatch(token => ExportPdf(ReadLivePdfLimits(), page, true, maxOutputBytes, token, reportPages), cancellation,
            cancelAfterSuccess: false).Unwrap();

    private sealed record PendingPdf(ulong RequestId, PageInfo Page, uint FirstPage, uint PageCount, int Budget,
        int? RetryBudget, CancellationToken Cancellation, PdfPageProgress? Progress)
    {
        internal TaskCompletionSource<byte[]> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal JsonElement? Reply { get; set; }
        internal bool CancelSent { get; set; }
    }

    private PendingPdf? pendingPdf;

    private static LivePdfLimits ReadLivePdfLimits()
    {
        using var response = ReadSuccess(RhwpNative.SessionCapabilities());
        return LivePdfContract.Limits(response.RootElement) ??
            throw new NotSupportedException("이 Native 라이브러리는 열린 문서의 PDF 출력을 지원하지 않습니다.");
    }

    private Task<byte[]> ExportPdf(LivePdfLimits limits, PageInfo page, bool document, int maxOutputBytes,
        CancellationToken cancellation, Action<uint, uint>? reportPages)
    {
        int maximum = document
            ? limits.MaxDocumentOutputBytes ?? throw new NotSupportedException("이 Native 라이브러리는 전체 문서의 PDF 출력을 지원하지 않습니다.")
            : limits.MaxOutputBytes;
        if (maxOutputBytes <= 0 || maxOutputBytes > maximum)
            throw new ArgumentOutOfRangeException(nameof(maxOutputBytes));
        if (page.PageCount == 0 || (!document && page.Page >= page.PageCount))
            throw new ArgumentOutOfRangeException(nameof(page));
        if (pendingPdf is not null || pendingSave is not null)
            throw new InvalidOperationException("이전 PDF 출력 또는 저장 요청을 완료해야 합니다.");

        var progress = document && limits.DocumentProgress && reportPages is not null
            ? new PdfPageProgress(page.PageCount, reportPages) : null;
        uint firstPage = document ? 0 : page.Page;
        uint pageCount = document ? page.PageCount : 1;
        if (!limits.Background)
            return Task.FromResult(ExportLegacyPdf(page, document, maxOutputBytes, cancellation, progress, limits.Tagged));

        // The range worker reserves the live-PDF budget (32 MiB), even for
        // all pages. The streaming document command supports up to 128 MiB.
        int budget = Math.Min(maxOutputBytes, limits.MaxOutputBytes);
        using var submitted = Send(new
        {
            op = "workerSubmit",
            worker = EnsureWorker(),
            command = RangePdfCommand("exportPdfBackground", page, firstPage, pageCount, budget, limits.Tagged),
        });
        pendingPdf = new PendingPdf(submitted.RootElement.GetProperty("requestId").GetUInt64(),
            page, firstPage, pageCount, budget, document && budget < maxOutputBytes ? maxOutputBytes : null,
            cancellation, progress);
        return pendingPdf.Completion.Task;
    }

    private static object RangePdfCommand(string op, PageInfo page, uint firstPage, uint pageCount,
        int maxOutputBytes, bool tagged)
    {
        var command = new Dictionary<string, object>
        {
            ["op"] = op, ["target"] = page.Target, ["fontGeneration"] = page.FontGeneration,
            ["firstPage"] = firstPage, ["pageCount"] = pageCount, ["maxOutputBytes"] = maxOutputBytes,
        };
        if (tagged)
            command["tagged"] = true;
        return command;
    }

    private byte[] ExportLegacyPdf(PageInfo page, bool document, int maxOutputBytes,
        CancellationToken cancellation, PdfPageProgress? progress, bool tagged = false)
    {
        object command = document
            ? new { op = "exportDocumentPdf", target = page.Target, page.FontGeneration, maxOutputBytes }
            : RangePdfCommand("exportPdf", page, page.Page, 1, maxOutputBytes, tagged);
        JsonElement receipt = Submit(EnsureWorker(), command, cancellation, pageProgress: progress);
        return ReadPdf(receipt, page, document ? 0 : page.Page, document ? page.PageCount : 1,
            maxOutputBytes, cancellation, progress);
    }

    private JsonDocument PollPdf(ulong handle, PendingPdf pdf)
    {
        if (!pdf.CancelSent && (pdf.Cancellation.IsCancellationRequested || pdf.Progress?.Failure is not null))
        {
            using var cancelled = Send(new { op = "workerCancel", worker = handle, pdf.RequestId });
            pdf.CancelSent = true;
        }
        if (pdf.Progress is null || pdf.CancelSent)
            return PollWorker(handle);

        var polled = ReadSuccess(RhwpNative.WorkerPollWithPageProgress(handle, pdf.RequestId,
            workerWaitAvailable ? PollIntervalMs : 0u));
        pdf.Progress.Read(polled.RootElement, pdf.RequestId);
        return polled;
    }

    private void WaitForPdf(PendingPdf pdf)
    {
        try
        {
            if (pdf.Reply is not { } reply)
            {
                using var polled = PollPdf(EnsureWorker(), pdf);
                JsonElement completion = polled.RootElement.GetProperty("completion");
                if (completion.ValueKind == JsonValueKind.Null) return;
                if (completion.GetProperty("requestId").GetUInt64() != pdf.RequestId)
                    RejectUnknownReply(completion);
                reply = completion.Clone();
            }

            pendingPdf = null;
            byte[] bytes;
            if (pdf.RetryBudget is int retry && !reply.GetProperty("ok").GetBoolean() &&
                reply.TryGetProperty("code", out var code) &&
                code.GetString() == "limitExceeded" && target == pdf.Page.Target)
            {
                pdf.Progress?.Failure?.Throw();
                bytes = ExportLegacyPdf(pdf.Page, true, retry, pdf.Cancellation, pdf.Progress);
            }
            else
            {
                bytes = ReadPdf(reply, pdf.Page, pdf.FirstPage, pdf.PageCount, pdf.Budget, pdf.Cancellation, pdf.Progress);
            }
            pdf.Completion.SetResult(bytes);
        }
        catch (OperationCanceledException)
        {
            pendingPdf = null;
            pdf.Completion.SetCanceled();
        }
        catch (Exception error)
        {
            pendingPdf = null;
            pdf.Completion.SetException(error);
        }
    }

    private void AbandonPendingPdf()
    {
        if (pendingPdf is not { } pdf) return;
        pendingPdf = null;
        pdf.Completion.TrySetCanceled();
        if (pdf.Reply is { } reply && reply.TryGetProperty("buffer", out var buffer))
            ReleaseBuffer(buffer.GetUInt64());
    }

    private byte[] ReadPdf(JsonElement receipt, PageInfo page, uint firstPage, uint pageCount,
        int maxOutputBytes, CancellationToken cancellation, PdfPageProgress? progress)
    {
        try
        {
            CheckClosing();
            cancellation.ThrowIfCancellationRequested();
            progress?.Failure?.Throw();
            GetCompleted(receipt);
            if (target != page.Target)
                throw new InvalidOperationException("PDF로 저장할 문서가 바뀌었습니다.");
            int length = LivePdfContract.ValidateReceipt(receipt, page, firstPage, pageCount, maxOutputBytes);
            byte[] bytes = CopyExactBuffer(receipt.GetProperty("buffer").GetUInt64(), length);
            LivePdfContract.ValidateBytes(bytes);
            cancellation.ThrowIfCancellationRequested();
            return bytes;
        }
        finally
        {
            if (receipt.TryGetProperty("buffer", out var buffer))
                ReleaseBuffer(buffer.GetUInt64());
        }
    }
}
