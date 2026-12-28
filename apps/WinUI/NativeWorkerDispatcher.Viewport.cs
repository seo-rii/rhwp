using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed class WorkerQueueFullException() : InvalidOperationException("이전 파일 요청을 처리하고 있습니다.");

// A partial viewer may publish fewer pages after a table reflows. Finalizing
// total-page fields can also change pixels while the source revision stays put.
internal sealed class StaleViewportException() : InvalidOperationException("문서 조판이 갱신되었습니다.");

internal sealed partial class NativeWorkerDispatcher
{
    private bool viewportOpenAvailable;
    private uint pageSizeBatch;
    // Owned by the dispatch thread. Never share sizes with the equation preview worker.
    private PageInfo[] pageWindow = [];

    private void ConfigureViewport(JsonElement capabilities)
    {
        viewportOpenAvailable = HasCapability(capabilities, "workerOpenViewport");
        pageSizeBatch = HasCapability(capabilities, "pageSizes") &&
            capabilities.TryGetProperty("maxPageSizes", out var limit) && limit.TryGetUInt32(out uint count)
            ? Math.Min(count, 256u) : 0;
        pageWindow = [];
    }

    // A layout failure can also break native info queries. Consult the same
    // serialized save history as CheckDirty without asking for more layout.
    internal Task<bool> CanLeaveCleanViewportAsync(DocumentTarget expected, CancellationToken cancellation) =>
        Dispatch(_ => target == expected && !IsDirty && !unsettledSave && pendingSave is null && pendingPdf is null,
            cancellation);

    internal Task<PageInfo?> RefreshViewportAsync(PageInfo previous, CancellationToken cancellation) =>
        Dispatch<PageInfo?>(token =>
        {
            ulong handle = EnsureWorker();
            var info = AdoptInfo(Submit(handle, new { op = "info" }, token, interactive: true), previous.Target);
            if (info.PageCount == 0 && !info.PageCountComplete)
                return null;
            if (info.PageCount == 0 || info.LayoutGeneration is null ||
                info.LayoutGeneration < previous.LayoutGeneration)
                throw new InvalidDataException("문서 조판 진행 정보가 올바르지 않습니다.");
            if (info.PageCount == previous.PageCount && info.PageCountComplete == previous.PageCountComplete &&
                info.FontGeneration == previous.FontGeneration && info.LayoutGeneration == previous.LayoutGeneration)
                return null;

            // A retracted page can disappear between Info and PageSizes. The UI
            // will retry with fresh progress instead of publishing its geometry.
            try
            {
                return ReadPage(handle, info.Target, info.FontGeneration, Math.Min(previous.Page, info.PageCount - 1),
                    info.PageCount, token, info.PageCountComplete, info.LayoutGeneration);
            }
            catch (StaleViewportException)
            {
                return null;
            }
        }, cancellation);

    // A page or the end of a size window may disappear before Native processes
    // the request. Only probe on failure, without adopting a different document.
    private JsonElement SubmitViewport(ulong handle, object command, CancellationToken cancellation,
        DocumentTarget expected, uint pageCount, ulong? provisionalGeneration, bool interactive = false)
    {
        try
        {
            return Submit(handle, command, cancellation, interactive);
        }
        catch (NativeRequestException error) when (error.Code == "invalidArgument" &&
            provisionalGeneration is ulong generation && handle == worker && target == expected)
        {
            var reply = Submit(handle, new { op = "info" }, cancellation, interactive: true);
            var latest = Read<NativeDocumentInfo>(reply.GetProperty("info"));
            if (latest.Target == expected && latest.LayoutGeneration is ulong current &&
                (current > generation || (current == generation && latest.PageCount < pageCount)))
                throw new StaleViewportException();
            throw;
        }
    }

    // Native has already replaced the document when InitialPage runs. Only
    // page zero is stable if a table retracts the rest of the initial prefix.
    internal static bool CanBatchPageSizes(uint limit, bool initial, bool complete) =>
        limit >= 2 && (!initial || complete);

    private PageInfo ReadPage(ulong handle, DocumentTarget current, ulong fontGeneration, uint page,
        uint pageCount, CancellationToken cancellation, bool complete = true, ulong? layoutGeneration = null,
        bool initial = false)
    {
        if (page >= pageCount)
            throw new ArgumentOutOfRangeException(nameof(page));
        cancellation.ThrowIfCancellationRequested();
        PageInfo Parse(JsonElement size, uint number)
        {
            double width = size.GetProperty("width").GetDouble();
            double height = size.GetProperty("height").GetDouble();
            if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
                throw new InvalidDataException("쪽 크기가 올바르지 않습니다.");

            var info = new PageInfo(current, fontGeneration, number, pageCount, width, height)
            {
                PageCountComplete = complete, LayoutGeneration = layoutGeneration
            };
            if (size.TryGetProperty("section", out JsonElement sectionValue) && sectionValue.TryGetUInt32(out uint section) &&
                size.TryGetProperty("sectionCount", out JsonElement countValue) && countValue.TryGetUInt32(out uint count) &&
                section < count)
                info = info with { Section = section, SectionCount = count };
            return info;
        }

        ulong? provisionalGeneration = complete || initial ? null : layoutGeneration;
        if (handle != worker || !CanBatchPageSizes(pageSizeBatch, initial, complete))
        {
            var reply = SubmitViewport(handle, new { op = "pageSize", target = current, page },
                cancellation, current, pageCount, provisionalGeneration, interactive: true);
            return Parse(reply.GetProperty("size"), page);
        }

        uint firstPage = page - page % pageSizeBatch;
        uint index = page - firstPage;
        if (current == target && index < pageWindow.Length)
        {
            PageInfo cached = pageWindow[index];
            if (cached.Target == current && cached.FontGeneration == fontGeneration && cached.Page == page &&
                cached.PageCount == pageCount && cached.PageCountComplete == complete &&
                cached.LayoutGeneration == layoutGeneration)
                return cached;
        }

        uint length = Math.Min(pageSizeBatch, pageCount - firstPage);
        JsonElement result = SubmitViewport(handle, new { op = "pageSizes", target = current, firstPage, pageCount = length },
            cancellation, current, pageCount, provisionalGeneration, interactive: true);
        var sizes = result.GetProperty("sizes");
        if (result.GetProperty("firstPage").GetUInt32() != firstPage ||
            Read<DocumentTarget>(result.GetProperty("target")) != current || sizes.GetArrayLength() != length)
            throw new InvalidDataException("쪽 크기 응답 범위가 요청과 다릅니다.");

        var window = new PageInfo[length];
        for (uint i = 0; i < length; i++)
            window[i] = Parse(sizes[(int)i], firstPage + i);
        pageWindow = window;
        return window[index];
    }
}
