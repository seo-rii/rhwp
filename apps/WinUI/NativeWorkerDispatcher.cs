using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed class NativeRequestException(string? code, string? detail) : InvalidOperationException($"{detail} ({code})")
{
    public string? Code { get; } = code;
    public bool IsAccessibilityRangeOutsideSection => Code == "invalidArgument" &&
        detail == "accessibility paragraph range is invalid";
    public bool IsUnmappedTextPosition => Code == "invalidArgument" && detail == "text position is outside the document";
    public bool IsUnsupportedTextPosition => Code == "unsupported" && detail is not null &&
        (detail.Contains("inline-object affinity", StringComparison.Ordinal) ||
         detail.Contains("object/textbox hits", StringComparison.Ordinal));
}

// The ABI's worker handle and transferred buffers belong to the OS thread
// that created the handle. Only managed page pixels leave the dispatcher.
internal sealed partial class NativeWorkerDispatcher
{
    private const int MaxDocumentBytes = 128 * 1024 * 1024;
    private const int MaxFrameBytes = PageViewport.MaxRasterDimension * PageViewport.MaxRasterDimension * 4;
    private const int DefaultViewportCacheBytes = 8 * 1024 * 1024;
    private const int ExpandedViewportCacheBytes = 24 * 1024 * 1024;
    private const int PollIntervalMs = 10;
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);
    private static readonly Vector128<byte> BgraShuffle = Vector128.Create(
        (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
    private static readonly Vector128<byte> AlphaShuffle = Vector128.Create(
        (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);

    // Reserve one FIFO position for settling a prepared token, even under input load.
    private const int RequestCapacity = 4;
    private readonly BlockingCollection<Action> requests = new(boundedCapacity: RequestCapacity + 1);
    private readonly object gate = new();
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool closing;
    private volatile bool expandViewportCache;
    private int clearRequested;
    private bool tileSamplingAvailable;

    // These fields are read and written by Run's owning OS thread.
    private ulong? worker;
    private DocumentTarget? target;
    private bool workerWaitAvailable;
    private bool workerClearCachesAvailable;
    private ulong? expandedCacheDocument;
    private bool rasterCacheLimitUnavailable;
    internal bool EditorViewMarksAvailable { get; private set; }

    public NativeWorkerDispatcher()
    {
        new Thread(Run) { IsBackground = true, Name = "RHWP ABI dispatcher" }.Start();
    }

    internal async Task LoadStartupCapabilitiesAsync(params Func<Task>[] readGroups)
    {
        // Leave the bounded ABI queue available for creating or opening the first document
        // while the native DLL and the optional command groups are loading.
        foreach (var read in readGroups)
        {
            if (closing) return;
            await read();
        }
    }

    public Task<PageInfo> OpenAsync(string path, CancellationToken cancellation, bool discardChanges = false) =>
        Dispatch(token => OpenFile(path, discardChanges, token).Page, cancellation, cancelAfterSuccess: false);

    public Task<OpenedDocument> OpenWithLocationAsync(string path, CancellationToken cancellation,
        bool discardChanges = false, DocumentWorkProgress? progress = null, bool pdfEditable = false,
        bool preferViewport = false, string? password = null) =>
        Dispatch(token => OpenFile(path, discardChanges, token, progress, pdfEditable, preferViewport, password),
            cancellation, cancelAfterSuccess: false);

    public Task<PageInfo> GetPageAsync(PageInfo info, uint page, CancellationToken cancellation) =>
        Dispatch(token => ReadPage(EnsureWorker(), info.Target, info.FontGeneration,
            page, info.PageCount, token, info.PageCountComplete, info.LayoutGeneration), cancellation);

    public Task<PageFrame> RenderAsync(PageInfo info, PageViewport viewport, CancellationToken cancellation,
        byte[]? viewportScratch = null, bool whitePaper = false) =>
        Dispatch(token => Render(EnsureWorker(), info, viewport, token, viewportScratch, whitePaper), cancellation);

    internal void SetViewportCacheExpanded(bool expanded)
    {
        if (expandViewportCache == expanded)
            return;

        expandViewportCache = expanded;
        if (!expanded) WakeForTrim();
    }

    internal void TrimForMemoryPressure()
    {
        if (closing) return;
        expandViewportCache = false;
        if (Interlocked.Exchange(ref clearRequested, 1) == 0) WakeForTrim();
    }

    private void WakeForTrim()
    {
        lock (gate)
        {
            // Wake an idle dispatcher without adding work ahead of a queued edit.
            // A full queue already guarantees a trim check after the next job.
            if (!closing && requests.Count == 0)
                requests.TryAdd(TrimViewportCache);
        }
    }

    internal Task SetEditorViewMarksAsync(DocumentTarget expected, bool paragraphMarks, bool controlCodes,
        bool transparentBorders) => Dispatch(token => AdoptInfo(Submit(EnsureWorker(),
            new { op = "setEditorViewMarks", target = expected, paragraphMarks, controlCodes, transparentBorders },
            token), expected), CancellationToken.None);

    internal Task<(PageInfo Page, PageFrame? Frame)> MeasureAndRenderTileAsync(PageInfo document,
        PagePlacement placement, PageViewport viewport, CancellationToken cancellation, byte[]? viewportScratch = null) =>
        Dispatch<(PageInfo, PageFrame?)>(token =>
        {
            ulong handle = EnsureWorker();
            PageInfo measured = ReadPage(handle, document.Target, document.FontGeneration, placement.Index,
                document.PageCount, token, document.PageCountComplete, document.LayoutGeneration);
            // The estimated placement can be wrong for mixed paper sizes.
            // Let the UI reflow before using any pixels for that page.
            if (measured.Width != placement.Width || measured.Height != placement.Height)
                return (measured, null);
            return (measured, Render(handle, measured, viewport, token, viewportScratch));
        }, cancellation);

    public Task CloseDocumentAsync(CancellationToken cancellation, bool discardChanges = false) =>
        Dispatch(token =>
        {
            CheckDirty(discardChanges);
            if (worker is ulong handle && target is DocumentTarget current)
            {
                Submit(handle, new { op = "closeDocument", target = current }, token);
                target = null;
                ResetSaveHistory(initiallyDirty: false);
            }
            return true;
        }, cancellation);

    private Task<T> Dispatch<T>(Func<CancellationToken, T> operation, CancellationToken cancellation,
        bool cancelAfterSuccess = true, bool settleSave = false)
    {
        lock (gate)
        {
            if (closing)
                throw new InvalidOperationException("The native dispatcher is closing.");

            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if ((!settleSave && requests.Count >= RequestCapacity) || !requests.TryAdd(() =>
            {
                try
                {
                    CheckClosing();
                    cancellation.ThrowIfCancellationRequested();
                    T result = operation(cancellation);
                    CheckClosing();
                    if (cancelAfterSuccess)
                        cancellation.ThrowIfCancellationRequested();
                    completion.SetResult(result);
                }
                catch (OperationCanceledException)
                {
                    completion.SetCanceled();
                }
                catch (Exception error)
                {
                    completion.SetException(error);
                }
            }))
            {
                throw new WorkerQueueFullException();
            }

            return completion.Task;
        }
    }

    public Task CloseAsync()
    {
        lock (gate)
        {
            if (!closing)
            {
                closing = true;
                requests.CompleteAdding();
            }
        }

        return stopped.Task;
    }

    private void Run()
    {
        try
        {
            try
            {
                RunRequests();
            }
            finally
            {
                try
                {
                    AbandonPendingSave();
                    AbandonPendingPdf();
                }
                finally { if (worker is ulong handle) CloseWorker(handle); }
            }
            stopped.SetResult();
        }
        catch (Exception error)
        {
            stopped.SetException(error);
        }
        finally
        {
            requests.Dispose();
        }
    }

    private void RunRequests()
    {
        int pendingWait = 0;
        while (!requests.IsCompleted)
        {
            // A foreground poll may have unwound after receiving an export.
            // Its buffer is already ours. Never wait for that request ID twice.
            if (!closing && pendingSave is { Reply: not null } buffered)
                WaitForSave(buffered);
            if (!closing && pendingPdf is { Reply: not null } bufferedPdf)
                WaitForPdf(bufferedPdf);

            bool idle = pendingSave is null && pendingPdf is null;
            if (requests.TryTake(out Action? request, idle ? Timeout.Infinite : pendingWait))
            {
                request();
                TrimViewportCache();
                pendingWait = 0;
            }
            else if (!closing)
            {
                if (pendingSave is { } save) WaitForSave(save);
                else if (pendingPdf is { } pdf) WaitForPdf(pdf);
                // Without workerWait, poll once immediately and then wait on
                // the input queue. Otherwise the native wait is already bounded.
                pendingWait = workerWaitAvailable ? 0 : PollIntervalMs;
            }
        }
    }

    private ulong EnsureWorker() => worker ??= CreateWorker();

    private void TrimViewportCache()
    {
        bool clear = Interlocked.Exchange(ref clearRequested, 0) != 0;
        if (closing || worker is not ulong handle || target is not { } current)
            return;

        try
        {
            if (!expandViewportCache && expandedCacheDocument == current.DocumentId)
                SetViewportCacheLimit(handle, current, DefaultViewportCacheBytes, CancellationToken.None);
            if (clear && workerClearCachesAvailable)
                Submit(handle, new { op = "clearCaches", target = current }, CancellationToken.None);
        }
        catch (OperationCanceledException) when (closing)
        {
        }
        catch (NativeRequestException error)
        {
            // This is an advisory cache request. A stale revision or a rejected
            // command must not stop the document owner or discard queued edits.
            if (error.Code is "unsupported" or "invalidArgument")
                workerClearCachesAvailable = false;
        }
    }

    private void SetViewportCacheLimit(ulong handle, DocumentTarget current, int maxBytes,
        CancellationToken cancellation)
    {
        if (rasterCacheLimitUnavailable)
            return;

        try
        {
            Submit(handle, new { op = "setRasterCacheLimit", target = current, maxBytes },
                cancellation, interactive: true);
            expandedCacheDocument = maxBytes == ExpandedViewportCacheBytes ? current.DocumentId : null;
        }
        catch (NativeRequestException)
        {
            // Older Native libraries can render tiles without exposing this optional command.
            rasterCacheLimitUnavailable = true;
        }
    }

    private ulong CreateWorker()
    {
        using var report = ReadSuccess(RhwpNative.SessionCapabilities());
        JsonElement capabilities = report.RootElement;
        if (capabilities.GetProperty("abiVersion").GetInt32() != 1 ||
            !capabilities.GetProperty("worker").GetBoolean() ||
            !capabilities.GetProperty("renderTiledRegion").GetBoolean())
        {
            throw new InvalidOperationException("Windows x64 native-skia DLL이 필요합니다.");
        }

        bool backgroundSave = HasCapability(capabilities, "workerBackgroundSave");
        bool background = backgroundSave || HasCapability(capabilities, "workerBackgroundPdf");
        using var created = Send(new { op = "workerCreate", config = new { maxOutstanding = background ? 2 : 1 } });
        BackgroundSaveAvailable = backgroundSave;
        workerWaitAvailable = HasCapability(capabilities, "workerWait");
        workerClearCachesAvailable = HasCapability(capabilities, "workerClearCaches");
        ConfigureViewport(capabilities);
        tileSamplingAvailable = HasCapability(capabilities, "workerTileSampling");
        EditorViewMarksAvailable = HasCapability(capabilities, "editorViewMarks");
        drawingObjectSelectionAvailable = HasCapability(capabilities, "drawingObjectSelection");
        EquationPropertiesAvailable = HasCapability(capabilities, "equationObjectProperties");
        ShapePropertiesAvailable = HasCapability(capabilities, "shapeObjectProperties");
        ShapeTextAvailable = HasCapability(capabilities, "shapeTextEditing");
        OriginalPictureAvailable = HasCapability(capabilities, "exportPictureOriginal");
        return created.RootElement.GetProperty("worker").GetUInt64();
    }

    private OpenedDocument OpenFile(string path, bool discardChanges, CancellationToken cancellation,
        DocumentWorkProgress? progress = null, bool pdfEditable = false, bool preferViewport = false,
        string? password = null)
    {
        CheckDirty(discardChanges);
        string fullPath = Path.GetFullPath(path);
        byte[] contents;
        using (var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan))
            contents = ReadDocumentBytes(file, progress, cancellation);
        progress?.SetStage("문서 여는 중…");
        ulong handle = EnsureWorker();
        CheckClosing();
        cancellation.ThrowIfCancellationRequested();
        bool pdf = PdfOpenContract.IsPdf(contents);
        if (pdfEditable && !pdf)
            throw new InvalidOperationException(PdfOpenContract.NotPdfMessage);

        PdfOpenLayout? layout = null;
        if (pdf)
        {
            using var report = ReadSuccess(RhwpNative.SessionCapabilities());
            layout = PdfOpenContract.Select(report.RootElement, pdfEditable);
        }
        // 암호는 이 요청에만 싣고 어디에도 남기지 않는다.
        int[]? secret = password is null ? null : [.. Encoding.UTF8.GetBytes(password).Select(value => (int)value)];
        using var submitted = layout is PdfOpenLayout chosen
            ? Send(new { op = "workerOpen", worker = handle, replace = target,
                pdfLayout = PdfOpenContract.WireName(chosen), password = secret }, contents)
            : Send(new { op = preferViewport && viewportOpenAvailable ? "workerOpenViewport" : "workerOpen",
                worker = handle, replace = target, password = secret }, contents);
        // The accepted worker request already owns its input. Checksum the same
        // file snapshot for conflict detection while Native opens the document.
        DocumentFileLocation location = DocumentFileLocation.FromOpenedBytes(fullPath, contents);
        JsonElement opened = Poll(handle, submitted.RootElement.GetProperty("requestId").GetUInt64(), cancellation);
        // A successful native open has already replaced the document. Its first page
        // must be read and returned even when cancellation arrived after publication.
        try
        {
            return new OpenedDocument(InitialPage(handle, GetCompleted(opened), CancellationToken.None),
                layout is null ? location : location with { PdfLayout = layout });
        }
        catch (NativeRequestException error) when (pdf)
        {
            throw new InvalidOperationException(PdfOpenContract.Explain(error.Message), error);
        }
    }

    private PageInfo InitialPage(ulong handle, JsonElement reply, CancellationToken cancellation)
    {
        NativeDocumentInfo info = AdoptInfo(reply);
        if (info.PageCount == 0)
            throw new InvalidDataException("표시할 쪽이 없습니다.");

        if (!info.PageCountComplete && info.LayoutGeneration is null)
            throw new InvalidDataException("조판 중인 문서의 세대 번호가 없습니다.");
        return ReadPage(handle, info.Target, info.FontGeneration, 0, info.PageCount, cancellation,
            info.PageCountComplete, info.LayoutGeneration, initial: true);
    }

    private void CheckDirty(bool discardChanges)
    {
        if (pendingSave is not null)
            throw new InvalidOperationException("저장할 문서를 준비하고 있습니다.");
        if (IsDirty && !discardChanges)
            throw new InvalidOperationException("문서를 닫기 전에 변경 사항을 저장할지 확인해야 합니다.");
    }

    private NativeDocumentInfo AdoptInfo(JsonElement reply, DocumentTarget? expected = null)
    {
        NativeDocumentInfo info = Read<NativeDocumentInfo>(reply.GetProperty("info"));
        if (expected is not null && info.Target != expected)
            throw new InvalidOperationException("문서가 바뀌었습니다.");

        if (expected is null)
        {
            pageWindow = [];
            ResetSaveHistory(info.IsDirty);
        }

        target = info.Target;
        return info with { IsDirty = IsDirty };
    }

    private PageFrame Render(ulong handle, PageInfo info, PageViewport viewport, CancellationToken cancellation,
        byte[]? viewportScratch = null, bool whitePaper = false)
    {
        if (expandViewportCache && viewport.TilePixels is not null && target == info.Target &&
            expandedCacheDocument != info.Target.DocumentId)
            SetViewportCacheLimit(handle, info.Target, ExpandedViewportCacheBytes, cancellation);

        RasterWindow window = tileSamplingAvailable ? viewport.Pixels : viewport.UnpaddedPixels;
        RenderRegion region = viewport.Region.Width > 0 && viewport.Region.Height > 0 && viewport.Scale > 0
            ? window.ToNativeRegion(viewport.Scale) : viewport.Region;
        object request = tileSamplingAvailable && viewport.TilePixels is not null
            ? new { op = "renderTiledRegion", target = info.Target, info.FontGeneration, info.Page,
                region, viewport.Scale, samplingBorder = PageTile.SamplingBorder }
            : new { op = "renderTiledRegion", target = info.Target, info.FontGeneration, info.Page,
                region, viewport.Scale };
        JsonElement frame = SubmitViewport(handle, request, cancellation, info.Target, info.PageCount,
            info.PageCountComplete ? null : info.LayoutGeneration);
        if (!info.PageCountComplete && frame.GetProperty("kind").GetString() == "skipped" &&
            frame.GetProperty("reason").GetString() == "staleFrame")
            throw new StaleViewportException();
        ulong buffer = frame.GetProperty("buffer").GetUInt64();
        try
        {
            CheckClosing();
            cancellation.ThrowIfCancellationRequested();
            if (info.LayoutGeneration is ulong generation &&
                (!frame.TryGetProperty("layoutGeneration", out var stamp) || stamp.GetUInt64() != generation))
                throw new StaleViewportException();
            if (frame.GetProperty("documentId").GetUInt64() != info.Target.DocumentId ||
                frame.GetProperty("revision").GetUInt64() != info.Target.Revision ||
                frame.GetProperty("fontGeneration").GetUInt64() != info.FontGeneration ||
                frame.GetProperty("pixelFormat").GetString() != "rgba8Premultiplied" ||
                frame.GetProperty("colorSpace").GetString() != "srgb")
            {
                throw new InvalidDataException("문서 또는 픽셀 형식이 렌더링 요청과 일치하지 않습니다.");
            }

            int originX = frame.GetProperty("originX").GetInt32();
            int originY = frame.GetProperty("originY").GetInt32();
            int pixelWidth = frame.GetProperty("width").GetInt32();
            int pixelHeight = frame.GetProperty("height").GetInt32();
            int stride = frame.GetProperty("stride").GetInt32();
            int length = frame.GetProperty("byteLength").GetInt32();
            if (originX != window.Left || originY != window.Top ||
                originX + (double)pixelWidth != window.Right || originY + (double)pixelHeight != window.Bottom ||
                pixelWidth is <= 0 or > PageViewport.MaxRasterDimension ||
                pixelHeight is <= 0 or > PageViewport.MaxRasterDimension ||
                stride < pixelWidth * 4L || length <= 0 || length > MaxFrameBytes ||
                stride * (long)pixelHeight != length)
            {
                throw new InvalidDataException("픽셀 버퍼 크기가 올바르지 않습니다.");
            }

            byte[] bytes = CopyExactBuffer(buffer, length, viewportScratch);
            return new PageFrame(pixelWidth, pixelHeight, originX, originY, viewport.DeviceScale,
                whitePaper ? ToPrintBgra(bytes, pixelWidth, pixelHeight, stride)
                           : ToBgra(bytes, pixelWidth, pixelHeight, stride));
        }
        finally
        {
            ReleaseBuffer(buffer);
        }
    }

    internal static byte[] ReadDocumentBytes(Stream file, DocumentWorkProgress? progress, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        long length = file.Length;
        if (length <= 0 || length > MaxDocumentBytes)
            throw new InvalidDataException("문서 크기는 1바이트부터 128MiB까지 지원합니다.");

        byte[] bytes = new byte[(int)length];
        int read = 0;
        progress?.ReportBytes(0, (uint)length);
        while (read < bytes.Length)
        {
            cancellation.ThrowIfCancellationRequested();
            int count = file.Read(bytes, read, Math.Min(256 * 1024, bytes.Length - read));
            if (count == 0) throw new EndOfStreamException("문서를 읽는 중에 파일이 짧아졌습니다.");
            read += count;
            progress?.ReportBytes((uint)read, (uint)length);
        }
        cancellation.ThrowIfCancellationRequested();
        if (file.ReadByte() != -1)
            throw new IOException("파일을 읽는 중에 파일 크기가 바뀌었습니다.");

        return bytes;
    }

    internal static byte[] ToBgra(byte[] rgba, int width, int height, int stride)
    {
        int rowBytes = width * 4;
        int pixelBytes = rowBytes * height;
        byte[] bgra = stride == rowBytes ? rgba : new byte[pixelBytes];
        if (stride != rowBytes)
            for (int row = 0; row < height; row++)
                Buffer.BlockCopy(rgba, row * stride, bgra, row * rowBytes, rowBytes);

        int offset = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            ref byte first = ref MemoryMarshal.GetArrayDataReference(bgra);
            for (; offset <= pixelBytes - Vector128<byte>.Count; offset += Vector128<byte>.Count)
            {
                Vector128<byte> pixels = Vector128.LoadUnsafe(ref first, (nuint)offset);
                Vector128.Shuffle(pixels, BgraShuffle).StoreUnsafe(ref first, (nuint)offset);
            }
        }
        for (; offset < pixelBytes; offset += 4)
            (bgra[offset], bgra[offset + 2]) = (bgra[offset + 2], bgra[offset]);

        int offset = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            ref byte first = ref MemoryMarshal.GetArrayDataReference(bgra);
            for (; offset <= pixelBytes - Vector128<byte>.Count; offset += Vector128<byte>.Count)
            {
                Vector128<byte> pixels = Vector128.LoadUnsafe(ref first, (nuint)offset);
                Vector128.Shuffle(pixels, BgraShuffle).StoreUnsafe(ref first, (nuint)offset);
            }
        }
        for (; offset < pixelBytes; offset += 4)
            (bgra[offset], bgra[offset + 2]) = (bgra[offset + 2], bgra[offset]);

        return bgra;
    }

    // BI_RGB ignores alpha. For premultiplied RGBA, adding 255 - A to each
    // shuffled channel also makes A opaque. Read and write each pixel once.
    private static byte[] ToPrintBgra(byte[] rgba, int width, int height, int stride)
    {
        int rowBytes = width * 4;
        byte[] bgra = stride == rowBytes ? rgba : new byte[rowBytes * height];
        for (int row = 0; row < height; row++)
        {
            ReadOnlySpan<byte> source = rgba.AsSpan(row * stride, rowBytes);
            Span<byte> output = bgra.AsSpan(row * rowBytes, rowBytes);
            int offset = 0;
            if (Vector128.IsHardwareAccelerated)
            {
                for (; offset <= rowBytes - Vector128<byte>.Count; offset += Vector128<byte>.Count)
                {
                    var pixels = MemoryMarshal.Read<Vector128<byte>>(source[offset..]);
                    var paper = Vector128.Shuffle(pixels, BgraShuffle) + ~Vector128.Shuffle(pixels, AlphaShuffle);
                    MemoryMarshal.Write(output[offset..], in paper);
                }
            }
            for (; offset < rowBytes; offset += 4)
            {
                int white = 255 - source[offset + 3];
                byte red = source[offset]; // Packed rows are converted in place.
                output[offset] = (byte)(source[offset + 2] + white);
                output[offset + 1] = (byte)(source[offset + 1] + white);
                output[offset + 2] = (byte)(red + white);
                output[offset + 3] = 255;
            }
        }
        return bgra;
    }

    private JsonElement Submit(ulong handle, object command, CancellationToken cancellation, bool interactive = false,
        PdfPageProgress? pageProgress = null)
    {
        CheckClosing();
        cancellation.ThrowIfCancellationRequested();
        using var submitted = Send(new { op = "workerSubmit", worker = handle, command });
        return GetCompleted(Poll(handle, submitted.RootElement.GetProperty("requestId").GetUInt64(), cancellation,
            interactive, pageProgress));
    }

    private static JsonElement GetCompleted(JsonElement completion)
    {
        RequireSuccess(completion);
        if (completion.GetProperty("kind").GetString() == "cancelled")
            throw new OperationCanceledException();
        return completion;
    }

    private JsonElement Poll(ulong handle, ulong requestId, CancellationToken cancellation, bool interactive = false,
        PdfPageProgress? pageProgress = null)
    {
        bool cancelSent = false;
        // The first replies for caret and input usually arrive before the regular polling interval.
        int shortWaitsRemaining = interactive ? 3 : 0;
        while (true)
        {
            CheckClosing();
            // An accepted open may finish despite cancellation. Drain the
            // completion so the next open can replace the actual target.
            if (cancellation.IsCancellationRequested && !cancelSent)
            {
                using var cancelled = Send(new { op = "workerCancel", worker = handle, requestId });
                cancelSent = true;
            }

            using var polled = worker == handle && pendingPdf is { Reply: null } pdf
                ? PollPdf(handle, pdf)
                : pageProgress is null ? PollWorker(handle)
                    : ReadSuccess(RhwpNative.WorkerPollWithPageProgress(handle, requestId, workerWaitAvailable ? PollIntervalMs : 0u));
            if (!cancelSent)
                pageProgress?.Read(polled.RootElement, requestId);
            JsonElement completion = polled.RootElement.GetProperty("completion");
            if (completion.ValueKind == JsonValueKind.Null)
            {
                if (workerWaitAvailable)
                    continue;
                if (shortWaitsRemaining > 0)
                {
                    shortWaitsRemaining--;
                    Thread.Sleep(1);
                }
                else
                {
                    Thread.Sleep(PollIntervalMs);
                }
                continue;
            }

            ulong id = completion.GetProperty("requestId").GetUInt64();
            if (id != requestId)
            {
                if (pendingSave is { Reply: null } pending && pending.RequestId == id)
                {
                    // Validation may submit cancelSave or await a native saveCleanup.
                    // Drain the foreground request first to avoid consuming its reply there.
                    pending.Reply = completion.Clone();
                    continue;
                }
                if (pendingPdf is { Reply: null } export && export.RequestId == id)
                {
                    // Adopt the foreground edit's target before accepting PDF
                    // bytes or retrying the streaming document command.
                    export.Reply = completion.Clone();
                    continue;
                }
                RejectUnknownReply(completion);
            }

            if (pendingSave is { Reply: not null } save)
                WaitForSave(save);
            return completion.Clone();
        }
    }

    private JsonDocument PollWorker(ulong handle) => workerWaitAvailable
        ? Send(new { op = "workerPoll", worker = handle, waitMs = PollIntervalMs })
        : Send(new { op = "workerPoll", worker = handle });

    private void CheckClosing()
    {
        if (closing)
            throw new OperationCanceledException();
    }

    private static void CloseWorker(ulong worker)
    {
        using var closed = Send(new { op = "workerClose", worker });
        bool finished = closed.RootElement.GetProperty("isFinished").GetBoolean();
        while (!finished)
        {
            Thread.Sleep(PollIntervalMs);
            using var status = Send(new { op = "workerStatus", worker });
            finished = status.RootElement.GetProperty("isFinished").GetBoolean();
        }

        using var released = Send(new { op = "workerRelease", worker });
    }

    private static byte[] CopyExactBuffer(ulong buffer, int length, byte[]? scratch = null)
    {
        byte[] bytes = scratch is not null && scratch.Length >= length ? scratch : new byte[length];
        using var copied = ReadSuccess(RhwpNative.SessionBufferCopy(buffer, bytes));
        if (copied.RootElement.GetProperty("byteLength").GetInt32() != length)
            throw new InvalidDataException("네이티브 버퍼가 잘렸습니다.");

        return bytes;
    }

    private static void ReleaseBuffer(ulong buffer)
    {
        using var released = ReadSuccess(RhwpNative.SessionBufferRelease(buffer));
    }

    private static JsonDocument Send(object request, byte[]? bytes = null) =>
        ReadSuccess(RhwpNative.HostRequest(JsonSerializer.Serialize(request, WireJson), bytes));

    private static JsonDocument ReadSuccess(string json)
    {
        JsonDocument result = JsonDocument.Parse(json);
        try
        {
            RequireSuccess(result.RootElement);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static void RequireSuccess(JsonElement result)
    {
        if (!result.GetProperty("ok").GetBoolean())
            throw new NativeRequestException(result.GetProperty("code").GetString(), result.GetProperty("error").GetString());
    }

}
