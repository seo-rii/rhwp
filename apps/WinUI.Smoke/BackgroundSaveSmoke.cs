namespace Rhwp.WinUI;

internal sealed partial class NativeWorkerDispatcher
{
    internal Task UseLegacyPollAsync() => QueueStartupSmokeAction(() => workerWaitAvailable = false);

    // Simulate a foreground callback failing just after workerPoll transferred
    // the save buffer. The next owner turn must use the buffered reply.
    internal Task InterruptAfterSaveReplyAsync(Action<ulong> transferred, bool shutdown) =>
        QueueStartupSmokeAction(() =>
        {
            var save = pendingSave ?? throw new InvalidOperationException("No accepted save");
            save.Reply = Poll(EnsureWorker(), save.RequestId, default);
            transferred(save.Reply.Value.GetProperty("buffer").GetUInt64());
            if (shutdown) _ = CloseAsync();
            else throw new IOException("Interrupted foreground operation");
        });

    internal Task CheckBufferReleasedAsync(ulong buffer, int length) =>
        QueueStartupSmokeAction(() =>
        {
            try { CopyExactBuffer(buffer, length); }
            catch (NativeRequestException error) when (error.Code == "invalidArgument") { return; }
            throw new InvalidOperationException("Retained a transferred save buffer.");
        });
}

internal static class BackgroundSaveSmoke
{
    private static readonly TextPosition Start = new(0, 0, 0, []);
    private static readonly TextSelection Caret = new(Start, Start);
    private const string Body = "저장 전 한글😀";

    internal static async Task RunAsync()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("rhwp-background-");
        var worker = new NativeWorkerDispatcher();
        try
        {
            PageInfo page = await worker.NewAsync(default);
            Assert(worker.BackgroundSaveAvailable, "This contract requires workerBackgroundSave.");
            await worker.BeginEditAsync(page.Target, Caret, default);
            DocumentTarget current = (await worker.ReplaceAsync(page.Target, Body, default)).Target;
            foreach (DocumentFormat format in Enum.GetValues<DocumentFormat>())
            {
                string path = Path.Combine(directory.FullName, $"{format}.{format.ToString().ToLowerInvariant()}");
                current = await CheckFileAsync(worker, page with { Target = current }, format, path);
                if (format == DocumentFormat.Hwp) await worker.UseLegacyPollAsync();
            }

            current = await CheckBranchAsync(worker, current);
            current = await CheckCompositionAsync(worker, current);
            await CheckCancellationAsync(worker, current);
            await CheckBufferedSaveAsync(worker, current, shutdown: false);
            await CheckBufferedSaveAsync(worker, current, shutdown: true);
        }
        finally
        {
            await worker.CloseAsync();
            directory.Delete(recursive: true);
        }
        Console.WriteLine("Background HWP/HWPX, concurrent tile and edit, backup, history, IME, cancellation and shutdown PASS");
    }

    private static async Task<DocumentTarget> CheckFileAsync(NativeWorkerDispatcher worker, PageInfo page,
        DocumentFormat format, string path)
    {
        var viewport = new PageViewport(new RenderRegion(0, 0, 512, 512), 1, 1);
        var pixels = await worker.RenderAsync(page, viewport, default);
        var reference = await worker.PrepareSaveAsync(page.Target, format, default);
        await worker.CancelSaveAsync(reference);

        // Queue as a batch on the owner so the tile is submitted before the idle
        // receiver can collect the save. Either native completion may arrive first.
        Task<PreparedDocumentSave> save = null!;
        Task<PageFrame> tile = null!;
        Task<EditResult> edit = null!;
        Task duplicate = null!;
        await worker.QueueStartupSmokeAction(() =>
        {
            save = worker.PrepareBackgroundSaveAsync(page.Target, format);
            duplicate = worker.PrepareBackgroundSaveAsync(page.Target, format);
            tile = worker.RenderAsync(page, viewport, default);
            edit = worker.ReplaceAsync(page.Target, " 나중", default);
        });
        await ExpectAsync<InvalidOperationException>(duplicate);
        DocumentTarget later = (await edit).Target;
        var prepared = await save;
        Assert((await tile).Bgra.SequenceEqual(pixels.Bgra), "tile buffer changed during save");
        Assert(prepared.Target == page.Target && prepared.Token != reference.Token &&
            prepared.Bytes.SequenceEqual(reference.Bytes) && prepared.Report.Count == 0 &&
            prepared.Report.OutputFormat == reference.Report.OutputFormat, "snapshot differs from synchronous save");
        await ExpectAsync<InvalidOperationException>(worker.PrepareSaveAsync(later, format, default));
        var published = await DocumentSaveCopy.PublishAsync(worker, prepared, path, Decline, default);
        Assert(published is not null && published.Status.Dirty && published.Status.Revision == later.Revision &&
            published.Status.SavedRevision == page.Target.Revision, "late publication cleared a later edit");
        await ExpectAsync<NativeRequestException>(worker.CancelSaveAsync(prepared));
        await ReopenAsync(path, format);
        Assert(File.ReadAllBytes(Path.ChangeExtension(path, ".bak")).SequenceEqual(reference.Bytes),
            "backup must contain the previous file");

        DocumentTarget undo = (await worker.UndoAsync(later, default)).Target;
        Assert(!(await worker.GetDocumentInfoAsync(undo, default)).IsDirty, "undo did not return to the saved position");

        var conflict = await worker.PrepareBackgroundSaveAsync(undo, format);
        var foreign = File.ReadAllBytes(path);
        var fingerprint = DocumentFileFingerprint.FromBytes(foreign);
        foreign[^1] ^= 1;
        File.WriteAllBytes(path, foreign);
        await ExpectAsync<DocumentFileConflictException>(DocumentSaveCopy.PublishAsync(worker, conflict, path,
            Decline, default, fingerprint, keepPreviousVersion: true));
        Assert(File.ReadAllBytes(path).SequenceEqual(foreign) &&
            File.ReadAllBytes(Path.ChangeExtension(path, ".bak")).SequenceEqual(reference.Bytes),
            "external conflict disturbed the file or its backup");
        await ExpectAsync<NativeRequestException>(worker.AcknowledgeSaveAsync(conflict));
        return undo;
    }

    private static async Task ReopenAsync(string path, DocumentFormat format)
    {
        var reader = new NativeWorkerDispatcher();
        try
        {
            for (int cycle = 0; cycle < 2; cycle++)
            {
                var opened = await reader.OpenWithLocationAsync(path, default);
                var info = await reader.BeginEditAsync(opened.Page.Target, Caret, default);
                var context = await reader.ReadImeEditContextAsync(info.Target, default);
                Assert(!info.IsDirty && context.Context.Text == Body, "reopen mixed in later edits");
                if (cycle == 0)
                {
                    var prepared = await reader.PrepareBackgroundSaveAsync(info.Target, format);
                    var saved = await DocumentSaveCopy.PublishAsync(reader, prepared, path, Decline, default,
                        opened.Location.Fingerprint, keepPreviousVersion: true);
                    Assert(saved is not null && !saved.Status.Dirty, "replacement failed");
                }
            }
        }
        finally { await reader.CloseAsync(); }
    }

    private static async Task<DocumentTarget> CheckBranchAsync(NativeWorkerDispatcher worker, DocumentTarget target)
    {
        var original = await worker.ReplaceAsync(target, " 이전", default);
        var save = worker.PrepareBackgroundSaveAsync(original.Target, DocumentFormat.Hwpx);
        var back = await worker.UndoAsync(original.Target, default);
        var branch = await worker.ReplaceAsync(back.Target, " 분기", default);
        var status = await worker.AcknowledgeSaveAsync(await save);
        Assert(status.Dirty && status.SavedRevision == original.Target.Revision, "fork reused discarded history");
        return branch.Target;
    }

    private static async Task<DocumentTarget> CheckCompositionAsync(NativeWorkerDispatcher worker, DocumentTarget target)
    {
        var save = worker.PrepareBackgroundSaveAsync(target, DocumentFormat.Hwp);
        var started = await worker.BeginCompositionAsync(target, default);
        ulong id = started.Outcome.CompositionId ?? throw new InvalidOperationException("No composition");
        var preview = await worker.UpdateCompositionAsync(started.Target, id, "쓸", default);
        var status = await worker.AcknowledgeSaveAsync(await save);
        Assert(status.Revision == preview.Target.Revision && status.SavedRevision == target.Revision,
            "save completion replaced the IME target");
        // Snapshot rejection is synchronous on the native owner and must
        // precede the following info response, even on an idle machine.
        Task rejected = null!;
        Task<NativeDocumentInfo> info = null!;
        await worker.QueueStartupSmokeAction(() =>
        {
            rejected = worker.PrepareBackgroundSaveAsync(preview.Target, DocumentFormat.Hwpx);
            info = worker.GetDocumentInfoAsync(preview.Target, default);
        });
        await ExpectAsync<NativeRequestException>(rejected);
        Assert((await info).CompositionId == id, "a save error consumed the foreground response");
        var committed = await worker.CommitCompositionAsync(preview.Target, id, default);
        Assert((await worker.GetDocumentInfoAsync(committed.Target, default)).IsDirty,
            "IME commit was included in the old checkpoint");
        return committed.Target;
    }

    private static async Task CheckCancellationAsync(NativeWorkerDispatcher worker, DocumentTarget target)
    {
        var prepared = await worker.PrepareBackgroundSaveAsync(target, DocumentFormat.Hwpx);
        var order = new List<int>();
        Task<DocumentSaveStatus> cancelled = null!;
        await worker.QueueStartupSmokeAction(() =>
        {
            foreach (int item in Enumerable.Range(0, 4))
                _ = worker.QueueStartupSmokeAction(() => order.Add(item));
            cancelled = worker.CancelSaveAsync(prepared);
        });
        Assert((await cancelled).Dirty && order.SequenceEqual([0, 1, 2, 3]), "token cleanup bypassed queued input");
        await ExpectAsync<NativeRequestException>(worker.AcknowledgeSaveAsync(prepared));
    }

    private static async Task CheckBufferedSaveAsync(NativeWorkerDispatcher worker, DocumentTarget target,
        bool shutdown)
    {
        Task<PreparedDocumentSave> save = null!;
        Task foreground = null!;
        ulong transferred = 0;
        await worker.QueueStartupSmokeAction(() =>
        {
            save = worker.PrepareBackgroundSaveAsync(target, DocumentFormat.Hwp);
            foreground = worker.InterruptAfterSaveReplyAsync(buffer => transferred = buffer, shutdown);
        });
        if (shutdown)
        {
            await ExpectAsync<OperationCanceledException>(foreground);
            await ExpectAsync<OperationCanceledException>(save);
            await worker.CloseAsync();
            return;
        }

        await ExpectAsync<IOException>(foreground);
        var prepared = await save;
        await worker.CheckBufferReleasedAsync(transferred, prepared.Bytes.Length);
        await worker.CancelSaveAsync(prepared);
    }

    private static Task<bool> Decline(SaveLossReport _) => Task.FromResult(false);

    private static async Task ExpectAsync<T>(Task operation) where T : Exception
    {
        try { await operation; }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Assert(bool matches, string reason)
    {
        if (!matches) throw new InvalidOperationException("Background save: " + reason);
    }
}
