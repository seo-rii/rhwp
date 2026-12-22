using System.Security.Cryptography;
using System.Text.Json;
using Rhwp.WinUI;

namespace Rhwp.WinUI
{
    internal sealed partial class NativeWorkerDispatcher
    {
        // Exercise a small background quota and the older ABI with the same
        // real native library. No large PDF fixture is needed for the retry.
        internal Task<byte[]> ExportWithLimitsAsync(LivePdfLimits limits, PageInfo page, int budget) =>
            Dispatch(token => ExportPdf(limits, page, true, budget, token, null), default).Unwrap();
    }
}

internal static class LivePdfSmoke
{
    public static async Task RunAsync(bool expectExport, string? multipageDocument = null)
    {
        var page = new PageInfo(new DocumentTarget(7, 3), 8, 1, 2, 100, 100);
        CheckValidators(page);
        var worker = new NativeWorkerDispatcher();
        try
        {
            var (limits, _, _) = await worker.GetDocumentExportCapabilitiesAsync(CancellationToken.None);
            if (!expectExport)
            {
                Assert(limits is null, "native library must advertise PDF as unavailable");
                try
                {
                    await worker.ExportPagePdfAsync(page, 1024, CancellationToken.None);
                    throw new Exception("Unavailable PDF export was accepted.");
                }
                catch (NotSupportedException)
                {
                }

                Console.WriteLine("Live PDF: capability disabled and invalid receipt/bytes rejected.");
                return;
            }

            Assert(limits is not null && multipageDocument is not null, "P146 Skia library required");
            await CheckNativeExport(worker, limits!, multipageDocument!);
        }
        finally
        {
            await worker.CloseAsync();
        }
    }

    private static void CheckValidators(PageInfo page)
    {
        using var missing = JsonDocument.Parse("{}");
        using var disabled = JsonDocument.Parse("""{"livePdfExport":false,"maxLivePdfPages":32,"maxLivePdfBytes":10000}""");
        using var invalid = JsonDocument.Parse("""{"livePdfExport":true,"maxLivePdfPages":32,"maxLivePdfBytes":"10000"}""");
        using var valid = JsonDocument.Parse("""{"livePdfExport":true,"maxLivePdfPages":32,"maxLivePdfBytes":10000}""");
        using var document = JsonDocument.Parse("""{"livePdfExport":true,"maxLivePdfPages":32,"maxLivePdfBytes":10000,"documentPdfExport":true,"maxDocumentPdfBytes":50000}""");
        using var background = JsonDocument.Parse("""{"livePdfExport":true,"maxLivePdfPages":32,"maxLivePdfBytes":10000,"documentPdfExport":true,"maxDocumentPdfBytes":50000,"workerBackgroundPdf":true}""");
        Assert(LivePdfContract.Limits(missing.RootElement) is null &&
            LivePdfContract.Limits(disabled.RootElement) is null &&
            LivePdfContract.Limits(invalid.RootElement) is null &&
            LivePdfContract.Limits(valid.RootElement) is { MaxOutputBytes: 10000, MaxDocumentOutputBytes: null } &&
            LivePdfContract.Limits(document.RootElement) is { MaxOutputBytes: 10000, MaxDocumentOutputBytes: 50000, DocumentProgress: false, Background: false } &&
            LivePdfContract.Limits(background.RootElement) is { Background: true, MaxOutputBytes: 10000, MaxDocumentOutputBytes: 50000 },
            "PDF availability and negotiated budget");

        Assert(LivePdfContract.IsCurrent(page, page with { Page = 0 }) &&
            !LivePdfContract.IsCurrent(page, null) &&
            !LivePdfContract.IsCurrent(page, page with { Target = new DocumentTarget(8, 3) }) &&
            !LivePdfContract.IsCurrent(page, page with { Target = new DocumentTarget(7, 4) }) &&
            !LivePdfContract.IsCurrent(page, page with { FontGeneration = 9 }) &&
            !LivePdfContract.IsCurrent(page, page with { PageCount = 3 }),
            "whole-document PDF ignores navigation but rejects a different document, revision, font or count");

        var reports = new List<(uint Done, uint Total)>();
        var progress = new PdfPageProgress(4, (done, total) => reports.Add((done, total)));
        var envelopes = new[]
        {
            "{}", """{"progress":null}""", """{"progress":{"requestId":15,"completedPages":1,"totalPages":4}}""",
            """{"progress":{"requestId":14,"completedPages":1,"totalPages":5}}""",
            """{"progress":{"requestId":14,"completedPages":"1","totalPages":4}}""",
            """{"progress":{"requestId":14,"completedPages":5,"totalPages":4}}""",
            """{"progress":{"requestId":14,"completedPages":0,"totalPages":4}}""",
            """{"progress":{"requestId":14,"completedPages":2,"totalPages":4}}""",
            """{"progress":{"requestId":14,"completedPages":2,"totalPages":4}}""",
            """{"progress":{"requestId":14,"completedPages":1,"totalPages":4}}""",
            """{"progress":{"requestId":14,"completedPages":4,"totalPages":4}}""",
        };
        foreach (string envelope in envelopes)
        {
            using var response = JsonDocument.Parse(envelope);
            progress.Read(response.RootElement, 14);
        }
        Assert(reports.SequenceEqual([(0u, 4u), (2u, 4u), (4u, 4u)]),
            "only matching, valid, monotonically increasing page completions are displayed");

        JsonElement receipt = Receipt(7, 3, 8, 1, 1, 31);
        Assert(LivePdfContract.ValidateReceipt(receipt, page, 1, 1, 1000) == 31, "valid response metadata");
        JsonElement wholeDocument = Receipt(7, 3, 8, 0, 2, 31);
        Assert(LivePdfContract.ValidateReceipt(wholeDocument, page, 0, 2, 1000) == 31,
            "whole-document response starts at the first page even when the second page is active");
        RejectInvalid(() => LivePdfContract.ValidateReceipt(receipt, page, 0, 2, 1000));
        foreach (JsonElement invalidReceipt in new[]
        {
            Receipt(6, 3, 8, 1, 1, 31), Receipt(7, 4, 8, 1, 1, 31),
            Receipt(7, 3, 9, 1, 1, 31), Receipt(7, 3, 8, 0, 1, 31),
            Receipt(7, 3, 8, 1, 2, 31), Receipt(7, 3, 8, 1, 1, 0),
            Receipt(7, 3, 8, 1, 1, 1001),
        })
        {
            RejectInvalid(() => LivePdfContract.ValidateReceipt(invalidReceipt, page, 1, 1, 1000));
        }

        LivePdfContract.ValidateBytes("%PDF-1.4\nxref\nstartxref\n9\n%%EOF\r\n"u8);
        RejectInvalid(() => LivePdfContract.ValidateBytes("bogus"u8));
        RejectInvalid(() => LivePdfContract.ValidateBytes("%PDF-1.4\n%%EOF\n"u8));
        RejectInvalid(() => LivePdfContract.ValidateBytes("%PDF-1.4\nxref\nstartxref\n999\n%%EOF\n"u8));
        RejectInvalid(() => LivePdfContract.ValidateBytes("%PDF-1.4\nxref\nstartxref\n9\n"u8));
    }

    private static JsonElement Receipt(ulong document, ulong revision, ulong font, uint firstPage,
        uint pageCount, int byteLength) => JsonSerializer.SerializeToElement(new
    {
        kind = "exportedPdf", target = new { documentId = document, revision },
        fontGeneration = font, firstPage, pageCount, byteLength,
    });

    private static async Task CheckNativeExport(NativeWorkerDispatcher worker, LivePdfLimits limits,
        string multipageDocument)
    {
        CancellationToken token = CancellationToken.None;
        PageInfo blank = await worker.NewAsync(token);
        var start = new TextPosition(0, 0, 0, []);
        await worker.BeginEditAsync(blank.Target, new TextSelection(start, start), token);
        const string unsaved = "Unsaved Worker PDF 한글";
        EditResult edit = await worker.ReplaceAsync(blank.Target, unsaved, token);
        NativeDocumentInfo before = await worker.GetDocumentInfoAsync(edit.Target, token);
        PageInfo current = await worker.GetPageAsync(blank with { Target = edit.Target }, 0, token);
        PreparedDocumentSave pending = await worker.PrepareSaveAsync(edit.Target, DocumentFormat.Hwpx, token);
        Assert(before.IsDirty && before.CanUndo && !before.CanRedo, "editable unsaved revision");
        await RejectNative(worker.ExportPagePdfAsync(blank, limits.MaxOutputBytes, token), "staleRevision");
        await RejectNative(worker.ExportPagePdfAsync(current with { FontGeneration = current.FontGeneration + 1 },
            limits.MaxOutputBytes, token), "stale font generation");
        await RejectNative(worker.ExportPagePdfAsync(current, 1, token), "limitExceeded");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await worker.ExportPagePdfAsync(current, limits.MaxOutputBytes, cancelled.Token);
            throw new Exception("Cancelled PDF export was accepted.");
        }
        catch (OperationCanceledException)
        {
        }

        byte[] pdf = await worker.ExportPagePdfAsync(current, limits.MaxOutputBytes, token);
        await CheckPublishedAsync(pdf, token);
        NativeDocumentInfo after = await worker.GetDocumentInfoAsync(edit.Target, token);
        Assert(after.Target == before.Target && after.FontGeneration == before.FontGeneration &&
            after.IsDirty == before.IsDirty && after.CanUndo == before.CanUndo && after.CanRedo == before.CanRedo,
            "export preserves revision, font, dirty state, and history");
        Assert((await worker.ReadImeEditContextAsync(edit.Target, token)).Context.Text == unsaved,
            "unsaved text remains live");
        DocumentSaveStatus cancelledSave = await worker.CancelSaveAsync(pending);
        Assert(cancelledSave.Dirty && cancelledSave.Revision == edit.Target.Revision,
            "export leaves unrelated pending save token usable");
        EditResult undo = await worker.UndoAsync(edit.Target, token);
        Assert((await worker.ReadImeEditContextAsync(undo.Target, token)).Context.Text.Length == 0,
            "undo still targets the actual edit");
        if (limits.Background && limits.MaxDocumentOutputBytes is int budget)
            await CheckBackgroundAsync(worker, current with { Target = undo.Target }, limits, budget);

        await worker.CloseDocumentAsync(token, discardChanges: true);
        PageInfo first = await worker.OpenAsync(multipageDocument, token);
        PageInfo second = await worker.GetPageAsync(first, 1, token);
        byte[] next = await worker.ExportPagePdfAsync(second, limits.MaxOutputBytes, token);
        Assert(next.Length > 0, "export the current second page");
        if (limits.MaxDocumentOutputBytes is int documentBudget)
        {
            var pages = new List<(uint Done, uint Total)>();
            byte[] document = await worker.ExportDocumentPdfAsync(second, documentBudget, token,
                (done, total) => pages.Add((done, total)));
            if (limits.DocumentProgress)
            {
                Assert(pages.Count > 0 && pages[^1] == (second.PageCount, second.PageCount) &&
                    pages.All(p => p.Total == second.PageCount && p.Done <= p.Total) &&
                    pages.Zip(pages.Skip(1)).All(pair => pair.First.Done < pair.Second.Done),
                    "the native full-document PDF reports actual monotonic progress through its last page");
            }
            else
                Assert(pages.Count == 0, "earlier native libraries keep whole-document export indeterminate");
            Assert(!document.AsSpan().SequenceEqual(next), "export all pages from the second-page viewport");
            await CheckPublishedAsync(document, token);
            if (limits.Background)
                await CheckShutdownAsync(worker, second, documentBudget);
        }
        Console.WriteLine($"Live PDF: current second page; unpublished edit export SHA256 {Convert.ToHexString(SHA256.HashData(pdf))}");
    }

    private static async Task CheckBackgroundAsync(NativeWorkerDispatcher worker, PageInfo page,
        LivePdfLimits limits, int budget)
    {
        var viewport = new PageViewport(new RenderRegion(0, 0, 128, 128), 1, 1);
        var reference = await worker.RenderAsync(page, viewport, default);
        Task<byte[]> pdf = null!;
        Task duplicate = null!;
        Task save = null!;
        Task<PageFrame> tile = null!;
        // Queue together so the dispatcher cannot collect the PDF before the
        // second submission. Either the tile or the PDF may finish first.
        await worker.QueueStartupSmokeAction(() =>
        {
            pdf = worker.ExportDocumentPdfAsync(page, budget, default);
            duplicate = worker.ExportPagePdfAsync(page, 1024 * 1024, default);
            save = worker.PrepareSaveAsync(page.Target, DocumentFormat.Hwpx, default);
            tile = worker.RenderAsync(page, viewport, default);
        });
        await RejectNative(duplicate, "PDF");
        await RejectNative(save, "PDF");
        LivePdfContract.ValidateBytes(await pdf);
        Assert((await tile).Bgra.SequenceEqual(reference.Bgra), "tile during background PDF");

        using var cancel = new CancellationTokenSource();
        await worker.QueueStartupSmokeAction(() =>
        {
            pdf = worker.ExportDocumentPdfAsync(page, budget, cancel.Token);
            _ = worker.QueueStartupSmokeAction(cancel.Cancel);
            tile = worker.RenderAsync(page, viewport, default);
        });
        try
        {
            await pdf;
            throw new Exception("Cancelled background PDF was returned.");
        }
        catch (OperationCanceledException) { }
        Assert((await tile).Bgra.SequenceEqual(reference.Bgra), "tile after PDF cancellation");

        if (limits.DocumentProgress)
        {
            await worker.QueueStartupSmokeAction(() =>
            {
                pdf = worker.ExportDocumentPdfAsync(page, budget, default,
                    (_, _) => throw new IOException("progress interrupted"));
                tile = worker.RenderAsync(page, viewport, default);
            });
            try
            {
                await pdf;
                throw new Exception("A progress callback failure was lost.");
            }
            catch (IOException error) when (error.Message == "progress interrupted") { }
            Assert((await tile).Bgra.SequenceEqual(reference.Bgra), "PDF callback interrupted a tile");
        }

        await worker.UseLegacyPollAsync();
        LivePdfContract.ValidateBytes(await worker.ExportWithLimitsAsync(limits with { MaxOutputBytes = 1 }, page, budget));
        LivePdfContract.ValidateBytes(await worker.ExportWithLimitsAsync(limits with { Background = false }, page, budget));
        await RejectNative(worker.ExportDocumentPdfAsync(page, 1, default), "limitExceeded");

        Task<EditResult> edit = null!;
        await worker.QueueStartupSmokeAction(() =>
        {
            pdf = worker.ExportDocumentPdfAsync(page, budget, default);
            edit = worker.ReplaceAsync(page.Target, "새 편집", default);
        });
        DocumentTarget later = (await edit).Target;
        await RejectNative(pdf, "PDF");
        Assert((await worker.ReadImeEditContextAsync(later, default)).Context.Text == "새 편집",
            "late PDF completion preserves the newer edit");
    }

    private static async Task CheckShutdownAsync(NativeWorkerDispatcher worker, PageInfo page, int budget)
    {
        Task pdf = null!;
        await worker.QueueStartupSmokeAction(() =>
        {
            pdf = worker.ExportDocumentPdfAsync(page, budget, default);
            _ = worker.QueueStartupSmokeAction(() => _ = worker.CloseAsync());
        });
        try
        {
            await pdf;
            throw new Exception("A pending PDF survived worker shutdown.");
        }
        catch (OperationCanceledException) { }
        await worker.CloseAsync();
    }

    private static async Task CheckPublishedAsync(byte[] pdf, CancellationToken token)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("rhwp-live-pdf-");
        try
        {
            string destination = Path.Combine(directory.FullName, "현재 쪽.pdf");
            DocumentFileReceipt receipt = await DocumentFileStore.PublishAsync(destination, pdf,
                expectedDestination: null, cancellationToken: token);
            Assert(receipt.Fingerprint == DocumentFileFingerprint.FromBytes(pdf) &&
                (await File.ReadAllBytesAsync(destination, token)).AsSpan().SequenceEqual(pdf),
                "verified exact new PDF bytes");
            try
            {
                await DocumentFileStore.PublishAsync(destination, pdf,
                    expectedDestination: null, cancellationToken: token);
                throw new Exception("Existing PDF path was overwritten.");
            }
            catch (DocumentFileConflictException)
            {
                Assert(await DocumentFileStore.ReadFingerprintAsync(destination, token) == receipt.Fingerprint,
                    "existing PDF remains intact");
            }
            try
            {
                await DocumentFileStore.PublishAsync(destination, "cancelled"u8.ToArray(),
                    receipt.Fingerprint, new CancellationToken(canceled: true));
                throw new Exception("A cancelled replacement changed the destination.");
            }
            catch (OperationCanceledException)
            {
                Assert(await DocumentFileStore.ReadFingerprintAsync(destination, token) == receipt.Fingerprint &&
                    Directory.GetFiles(directory.FullName).Length == 1, "cancelled PDF kept the original and no staging file");
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void RejectInvalid(Action action)
    {
        try
        {
            action();
            throw new Exception("Invalid PDF was accepted.");
        }
        catch (InvalidDataException)
        {
        }
    }

    private static async Task RejectNative(Task action, string failure)
    {
        try
        {
            await action;
            throw new Exception("Expected PDF rejection: " + failure);
        }
        catch (InvalidOperationException error) when (error.Message.Contains(failure, StringComparison.Ordinal))
        {
        }
    }

    private static void Assert(bool condition, string check)
    {
        if (!condition)
            throw new InvalidOperationException("Live PDF: " + check);
    }
}
