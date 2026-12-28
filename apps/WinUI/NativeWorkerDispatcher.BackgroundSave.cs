using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed partial class NativeWorkerDispatcher
{
    // The worker and the transferred buffer pool each have a 128 MiB budget.
    // Leave room for one full 2048 x 2048 frame while the snapshot is pending.
    private const int BackgroundSaveBytes = MaxDocumentBytes - MaxFrameBytes;
    private sealed record PendingSave(ulong RequestId, DocumentTarget Target, string Format)
    {
        internal TaskCompletionSource<PreparedDocumentSave> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal JsonElement? Reply { get; set; }
    }

    private PendingSave? pendingSave;
    internal bool BackgroundSaveAvailable { get; private set; }

    internal Task<PreparedDocumentSave> PrepareBackgroundSaveAsync(DocumentTarget expected, DocumentFormat format) =>
        Dispatch(_ =>
        {
            ulong handle = EnsureWorker();
            if (!BackgroundSaveAvailable)
                throw new NotSupportedException("현재 문서 엔진에서 백그라운드 저장을 지원하지 않습니다.");
            CheckSaveSlot();
            string name = SaveFormatName(format);
            using var submitted = Send(new
            {
                op = "workerSubmit",
                worker = handle,
                command = new { op = "prepareSaveBackground", target = expected, format = name,
                    maxOutputBytes = BackgroundSaveBytes },
            });
            pendingSave = new PendingSave(submitted.RootElement.GetProperty("requestId").GetUInt64(), expected, name);
            // Committed edits can now advance history, or discard this position on a fork.
            preparedPosition = historyPosition;
            return pendingSave.Completion.Task;
        }, CancellationToken.None).Unwrap();

    private static void RejectUnknownReply(JsonElement reply)
    {
        if (reply.TryGetProperty("buffer", out JsonElement buffer))
            ReleaseBuffer(buffer.GetUInt64());
        throw new InvalidDataException("Unexpected native worker request ID.");
    }

    // All calls into the ABI, including waits and buffer release, stay on Run's thread.
    private void WaitForSave(PendingSave save)
    {
        try
        {
            if (save.Reply is not { } reply)
            {
                using var polled = PollWorker(EnsureWorker());
                JsonElement completion = polled.RootElement.GetProperty("completion");
                if (completion.ValueKind == JsonValueKind.Null) return;
                if (completion.GetProperty("requestId").GetUInt64() != save.RequestId)
                    RejectUnknownReply(completion);
                reply = completion.Clone();
            }

            // Do not route the same response recursively during saveCleanup.
            pendingSave = null;
            var prepared = ReadPreparedSave(EnsureWorker(), save.Target, save.Format, reply,
                BackgroundSaveBytes, CancellationToken.None);
            save.Completion.SetResult(prepared);
        }
        catch (OperationCanceledException)
        {
            pendingSave = null;
            preparedPosition = null;
            save.Completion.SetCanceled();
        }
        catch (Exception error)
        {
            pendingSave = null;
            preparedPosition = null;
            save.Completion.SetException(error);
        }
    }

    private void AbandonPendingSave()
    {
        if (pendingSave is not { } save) return;
        pendingSave = null;
        save.Completion.TrySetCanceled();
        // workerClose drops queued results and unacknowledged tokens. A reply
        // already transferred by workerPoll is owned by this dispatcher.
        if (save.Reply is { } reply && reply.TryGetProperty("buffer", out var buffer))
            ReleaseBuffer(buffer.GetUInt64());
    }
}
