namespace Rhwp.WinUI;

internal static class ViewportOpenSmoke
{
    internal static async Task RunAsync(string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        var worker = new NativeWorkerDispatcher();
        try
        {
            Require(!NativeWorkerDispatcher.CanBatchPageSizes(256, initial: true, complete: false) &&
                NativeWorkerDispatcher.CanBatchPageSizes(256, initial: false, complete: false) &&
                NativeWorkerDispatcher.CanBatchPageSizes(256, initial: true, complete: true) &&
                !NativeWorkerDispatcher.CanBatchPageSizes(1, initial: false, complete: true),
                "a shrinking provisional prefix cannot reject the first page");
            var initial = (await worker.OpenWithLocationAsync(path, token, preferViewport: true)).Page;
            Require(initial.Page == 0 && initial.PageCount > 0 && !initial.PageCountComplete &&
                initial.LayoutGeneration is not null && initial.PageLabel == "1 / ?쪽", "provisional open");
            var access = new DocumentViewAccess(initial, Busy: false, Saving: false, Exporting: false);
            ulong file = initial.Target.DocumentId;
            Require(access.CanView && access.CanTransferView(true, false) && !access.CanUseDocument &&
                access.CanUsePartialFile(file, dirty: false), "provisional tab can leave but cannot edit/save/export");
            Require(access.CanZoom && !access.CanJumpByNumber, "zoom before the final page range is known");
            var empty = access with { Page = null };
            Require(!empty.CanZoom && !empty.CanJumpByNumber, "number entry requires a displayed page");
            Require(!access.CanTransferView(false, false) && !access.CanTransferView(true, true) &&
                !access.CanUsePartialFile(null, false) && !access.CanUsePartialFile(file + 1, false) &&
                !access.CanUsePartialFile(file, dirty: true), "busy, untitled, replaced and dirty tabs protected");
            foreach (var blocked in new[] { access with { Busy = true }, access with { Saving = true },
                access with { Exporting = true } })
                Require(!blocked.CanView && !blocked.CanTransferView(true, false) && !blocked.CanUseDocument &&
                    !blocked.CanUsePartialFile(file, false) && !blocked.CanZoom && !blocked.CanJumpByNumber,
                    "active operations block departure and number entry");
            var layout = new ContinuousPageLayout();
            layout.UpdateDocument(initial, 1200);
            var view = PageViewport.Visible(initial, 0, 0, 256, 256, 1, 1)!;
            try
            {
                Require((await worker.RenderAsync(initial, view, token)).BgraLength > 0, "initial tile");
            }
            catch (StaleViewportException)
            {
                // A short document may already have settled its total-page fields.
            }

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try
            {
                await worker.RefreshViewportAsync(initial, cancelled.Token);
                throw new InvalidOperationException("cancelled layout request was accepted");
            }
            catch (OperationCanceledException) { }
            Require(await worker.CanLeaveCleanViewportAsync(initial.Target, token), "cancelled progress query");

            var current = initial;
            while (!current.PageCountComplete)
            {
                await Task.Delay(30, token);
                current = await worker.RefreshViewportAsync(current, token) ?? current;
                Require(current.Target == initial.Target && current.PageCount > current.Page, "valid page prefix");
            }
            Require(current.LayoutGeneration > initial.LayoutGeneration &&
                current.PageLabel == $"1 / {current.PageCount}쪽", "final page generation");
            var complete = access with { Page = current };
            Require(complete.CanUseDocument && !complete.CanUsePartialFile(file, false), "normal save prompt restored");
            Require(complete.CanZoom && complete.CanJumpByNumber, "page and section entry after layout");
            layout.UpdateDocument(current, 1200);
            Require(!layout.Matches(initial) && layout.Measured(initial, 0) is null &&
                layout.Measured(current, 0) == current, "old geometry invalidated");
            try
            {
                await worker.RenderAsync(initial, view, token);
                throw new InvalidOperationException("pre-finalization frame was reused");
            }
            catch (StaleViewportException) { }

            // Replay a provisional prefix against the settled worker so that a
            // size batch and an already measured page fail without a timing race.
            var prefix = current with { PageCountComplete = false, PageCount = current.PageCount + 1 };
            uint batchPage = current.PageCount % 256 == 0 ? current.PageCount : current.PageCount - 1;
            var placement = new PagePlacement(batchPage, 0, 0, current.Width, current.Height);
            await ExpectTileRejection(worker.MeasureAndRenderTileAsync(prefix, placement, view, token), stale: true);
            var removed = prefix with { Page = current.PageCount };
            await ExpectTileRejection(worker.RenderAsync(removed, view, token), stale: true);
            await ExpectTileRejection(worker.RenderAsync(removed with { PageCountComplete = true }, view, token),
                stale: false);

            // A changed generation invalidates old geometry even at the same count.
            // The identical error on an unchanged prefix must reach the caller.
            var invalid = view with { Region = view.Region with { Width = -1 } };
            var provisional = current with { PageCountComplete = false };
            await ExpectTileRejection(worker.RenderAsync(provisional with { LayoutGeneration = initial.LayoutGeneration },
                invalid, token), stale: true);
            await ExpectTileRejection(worker.RenderAsync(provisional, invalid, token), stale: false);

            var pixels = await worker.RenderAsync(current, view, token);
            var last = await worker.GetPageAsync(current, current.PageCount - 1, token);
            Require(last.Section is not null && last.LayoutGeneration == current.LayoutGeneration, "batch metadata");
            if (current.PageCount > 256)
            {
                foreach (uint page in new uint[] { 255, 256, 255 })
                    Require((await worker.GetPageAsync(current, page, token)).Page == page, "batch boundary");
            }

            var full = await worker.OpenAsync(path, token);
            Require(full.PageCountComplete && full.PageCount == current.PageCount &&
                full.Target != initial.Target, "synchronous open");
            await ExpectTileRejection(worker.RenderAsync(removed, view, token), stale: false);
            var expected = await worker.RenderAsync(full, view, token);
            Require(pixels.Bgra.AsSpan(0, pixels.BgraLength).SequenceEqual(expected.Bgra.AsSpan(0, expected.BgraLength)),
                "first-page pixels after finalization");
            var final = await worker.GetPageAsync(full, full.PageCount - 1, token);
            Require(final.Width == last.Width && final.Height == last.Height && final.Section == last.Section,
                "final page dimensions");
            var reopened = (await worker.OpenWithLocationAsync(path, token, preferViewport: true)).Page;
            try
            {
                await worker.RefreshViewportAsync(initial, token);
                throw new InvalidDataException("replaced document resumed layout");
            }
            catch (InvalidOperationException) { }
            Require(!await worker.CanLeaveCleanViewportAsync(initial.Target, token) &&
                await worker.CanLeaveCleanViewportAsync(reopened.Target, token), "close after a stale progress query");
            await worker.CloseDocumentAsync(token);
            Require(!await worker.CanLeaveCleanViewportAsync(reopened.Target, token), "closed target is stale");

            var blank = await worker.NewAsync(token);
            var prepared = await worker.PrepareSaveAsync(blank.Target, DocumentFormat.Hwpx, token);
            Require(!await worker.CanLeaveCleanViewportAsync(blank.Target, token), "unsettled save");
            await worker.CancelSaveAsync(prepared);
            Require(await worker.CanLeaveCleanViewportAsync(blank.Target, token), "save settled on worker");
            var origin = new TextPosition(0, 0, 0, []);
            await worker.BeginEditAsync(blank.Target, new(origin, origin), token);
            var edit = await worker.ReplaceAsync(blank.Target, "한글", token);
            Require(!await worker.CanLeaveCleanViewportAsync(edit.Target, token), "worker rejects unreported edits");
            Console.WriteLine($"Viewport OK: {initial.PageCount} -> {current.PageCount}, generations {initial.LayoutGeneration} -> {current.LayoutGeneration}.");
        }
        finally
        {
            await worker.CloseAsync();
        }
    }

    private static async Task ExpectTileRejection(Task request, bool stale)
    {
        try { await request; }
        catch (StaleViewportException) when (stale) { return; }
        catch (NativeRequestException error) when (!stale && error.Code == "invalidArgument") { return; }
        throw new InvalidOperationException("Invalid tile was accepted.");
    }

    private static void Require(bool valid, string step)
    {
        if (!valid) throw new InvalidOperationException($"Viewport smoke failed: {step}");
    }
}
