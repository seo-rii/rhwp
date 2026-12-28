using Rhwp.WinUI;

internal static class RecoverySmoke
{
    public static async Task RunAsync()
    {
        const string editedText = "저장하지 않은 가나다😀";
        CancellationToken token = CancellationToken.None;
        string directory = Directory.CreateTempSubdirectory("rhwp-recovery-").FullName;
        var store = new DocumentRecoveryStore(directory);
        var source = new NativeWorkerDispatcher();
        try
        {
            using (var live = await store.CreateAsync())
            {
                PageInfo page = await source.NewAsync(token);
                var start = new TextPosition(0, 0, 0, []);
                await source.BeginEditAsync(page.Target, new(start, start), token);
                EditResult edit = await source.ReplaceAsync(page.Target, editedText, token);
                NativeDocumentInfo beforeSnapshot = await source.GetDocumentInfoAsync(edit.Target, token);
                PreparedDocumentSave pendingSave = await source.PrepareSaveAsync(edit.Target, DocumentFormat.Hwpx, token);
                DocumentSnapshot snapshot;
                try
                {
                    snapshot = await source.CaptureSnapshotAsync(edit.Target, token);
                    DocumentRecoverySnapshot independent = await source.ExportRecoverySnapshotAsync(edit.Target, DocumentFormat.Hwpx, token);
                    Assert(independent.Target == edit.Target && independent.Report.Count == 0,
                        "a read-only recovery export preserves the source target");
                }
                finally
                {
                    DocumentSaveStatus preserved = await source.CancelSaveAsync(pendingSave);
                    Assert(preserved.Dirty && preserved.Revision == edit.Target.Revision,
                        "history and recovery leave the already pending user save token valid");
                }
                NativeDocumentInfo afterSnapshot = await source.GetDocumentInfoAsync(edit.Target, token);
                Assert(beforeSnapshot.Target == afterSnapshot.Target && beforeSnapshot.IsDirty == afterSnapshot.IsDirty,
                    "recording a version preserves the live revision and dirty state");
                var history = new DocumentHistoryStore(Path.Combine(directory, "history"));
                var entry = await history.SaveAsync("새 탭", "원본.hwpx", [], token, snapshot);
                DocumentSnapshot historySnapshot = await history.LoadSnapshotAsync(entry.Id, token);
                var historyWorker = new NativeWorkerDispatcher();
                try
                {
                    RecoveredDocument version = await historyWorker.OpenRecoveryAsync(historySnapshot.Bytes, token);
                    Assert(version.Info.IsDirty && version.Page.Target.DocumentId != edit.Target.DocumentId,
                        "an independent history version opens as a separate unsaved document");
                    var origin = new TextPosition(0, 0, 0, []);
                    await historyWorker.BeginEditAsync(version.Page.Target, new(origin, origin), token);
                    Assert((await historyWorker.ReadImeEditContextAsync(version.Page.Target, token)).Context.Text == editedText,
                        "the independent restored document keeps the recorded Unicode contents");
                }
                finally { await historyWorker.CloseAsync(); }
                PreparedDocumentSave prepared = await source.PrepareSaveAsync(edit.Target, DocumentFormat.Hwpx, token);
                try
                {
                    Assert(prepared.Report.Count == 0, "fixture has a lossless HWPX snapshot");
                    await live.SaveAsync(edit.Target.Revision, DocumentFormat.Hwpx, "원본.hwpx", prepared.Bytes);
                    Assert(await store.TryClaimLatestAsync() is null, "a second window cannot claim a live checkpoint");

                    try
                    {
                        await live.SaveAsync(edit.Target.Revision + 1, DocumentFormat.Hwpx, "원본.hwpx", []);
                        throw new InvalidOperationException("An empty snapshot replaced a verified checkpoint.");
                    }
                    catch (InvalidDataException)
                    {
                    }
                }
                finally
                {
                    DocumentSaveStatus status = await source.CancelSaveAsync(prepared);
                    Assert(status.Dirty && status.Revision == edit.Target.Revision,
                        "recovery never acknowledges the user's save");
                }
            }
            await source.CloseAsync();

            RecoveryCandidate candidate = await store.TryClaimLatestAsync()
                ?? throw new InvalidOperationException("A complete abandoned checkpoint was not found.");
            using (candidate.Lease)
            {
                Assert(candidate.Header.Revision == 1 && candidate.Header.Name == "원본.hwpx",
                    "the last verified checkpoint survives a failed update");
                byte[] bytes = await candidate.Lease.LoadAsync(candidate.Header);
                using (var other = await store.CreateAsync())
                    await other.SaveAsync(2, DocumentFormat.Hwpx, "두 번째.hwpx", bytes);
                RecoveryCandidate second = await store.TryClaimLatestAsync()
                    ?? throw new InvalidOperationException("The next recovery window could not claim its checkpoint.");
                using (second.Lease)
                {
                    Assert(second.Header.Name == "두 번째.hwpx", "the next launch claims a distinct checkpoint");
                    Assert(await store.TryClaimLatestAsync() is null, "both windows retain their leases");
                    await second.Lease.DeleteAsync();
                }
                var recovered = new NativeWorkerDispatcher();
                try
                {
                    RecoveredDocument restored = await recovered.OpenRecoveryAsync(bytes, token);
                    Assert(restored.Info.IsDirty, "restored bytes open as an unsaved document");
                    var start = new TextPosition(0, 0, 0, []);
                    await recovered.BeginEditAsync(restored.Page.Target, new(start, start), token);
                    ImeEditContext context = await recovered.ReadImeEditContextAsync(restored.Page.Target, token);
                    Assert(context.Context.Text == editedText, "restored text matches the unacknowledged edit");
                }
                finally
                {
                    await recovered.CloseAsync();
                }

                string checkpoint = Directory.GetFiles(directory, "*.rhwp-recovery").Single();
                using (var file = new FileStream(checkpoint, FileMode.Open, FileAccess.ReadWrite))
                {
                    file.Position = file.Length - 1;
                    int last = file.ReadByte();
                    file.Position--;
                    file.WriteByte((byte)(last ^ 1));
                }
                try
                {
                    await candidate.Lease.LoadAsync(candidate.Header);
                    throw new InvalidOperationException("A corrupted recovery payload was accepted.");
                }
                catch (InvalidDataException)
                {
                }

                await candidate.Lease.DeleteAsync();
            }
            Assert(await store.TryClaimLatestAsync() is null, "confirmed cleanup removes the owned checkpoint");
            Console.WriteLine("Recovery: live lease, failed update, dirty Native restore, checksum and cleanup passed.");
        }
        finally
        {
            await source.CloseAsync();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
