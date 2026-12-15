using Microsoft.UI.Dispatching;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private DispatcherQueueTimer? originalSaveTimer;
    private ulong? pendingOriginalSave;
    private TaskCompletionSource? backgroundAutoSave;

    // A window prompts one tab at a time. Keep the earlier decisions intact
    // until all tabs close, or the user cancels and the timer can retry.
    private bool PauseOriginalAutoSave => confirmingClose || updateSuspended || owner?.IsClosingWindow == true;

    private void ScheduleOriginalAutoSave()
    {
        if (backgroundAutoSave is not null || !preferences.AutoSaveOriginal || closing || editorInfo is not { IsDirty: true } info ||
            saveLocation is not { Location.Format: not null } saved || saved.DocumentId != info.DocumentId ||
            pendingOriginalSave == info.DocumentId)
            return;

        if (originalSaveTimer is null)
        {
            originalSaveTimer = DispatcherQueue.CreateTimer();
            originalSaveTimer.IsRepeating = false;
            originalSaveTimer.Tick += OnOriginalSaveDue;
        }
        pendingOriginalSave = info.DocumentId;
        originalSaveTimer.Interval = TimeSpan.FromMinutes(preferences.AutoSaveIntervalMinutes);
        originalSaveTimer.Start();
    }

    private async void OnOriginalSaveDue(DispatcherQueueTimer sender, object args)
    {
        if (pendingOriginalSave is not ulong expected || closing || !preferences.AutoSaveOriginal ||
            editorInfo is not { IsDirty: true } info || info.DocumentId != expected)
        {
            StopOriginalAutoSave();
            return;
        }
        if (!DocumentActionsAvailable || PauseOriginalAutoSave || dragPointer is not null || PinchOwnsViewport)
        {
            sender.Interval = TimeSpan.FromSeconds(3);
            sender.Start();
            return;
        }
        StopOriginalAutoSave();
        if (worker.BackgroundSaveAvailable && SaveTarget is { } target && target.DocumentId == expected &&
            saveLocation is { } saved && saved.DocumentId == expected && saved.Location.Format is { } format)
        {
            await PrepareOriginalAutoSaveAsync(target, saved.Location, format);
        }
        else
        {
            await EnqueueDirectEdit(() => SaveDocumentAsync(saveAs: false, autoSaveDocument: expected));
        }
        // Retry at the normal interval after a transient I/O error. A newer
        // edit or a different document already owns its own schedule.
        if (editorInfo?.DocumentId == expected)
            ScheduleOriginalAutoSave();
    }

    private async Task PrepareOriginalAutoSaveAsync(DocumentTarget target, DocumentFileLocation location,
        DocumentFormat format)
    {
        // Keep the direct input queue free while the owner serializes its snapshot.
        // Only publication joins the queue, in order with recovery checkpoints.
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backgroundAutoSave = finished;
        try
        {
            RefreshButtons();
            var prepared = await worker.PrepareBackgroundSaveAsync(target, format);
            bool publishing = false;
            try
            {
                await EnqueueDirectEdit(async () =>
                {
                    if (!preferences.AutoSaveOriginal || saveLocation != (target.DocumentId, location))
                        return;
                    await SaveDocumentAsync(saveAs: false, autoSaveDocument: target.DocumentId, takeSnapshot: () =>
                    {
                        publishing = true;
                        return prepared;
                    });
                });
            }
            finally
            {
                // A canceled queue turn, new composition or stale document can
                // decline the snapshot before PublishAsync takes its token.
                if (!publishing)
                    await worker.CancelSaveAsync(prepared);
            }
        }
        catch (Exception error)
        {
            if (!closing && editorInfo?.DocumentId == target.DocumentId)
                StatusText.Text = "자동 저장을 준비할 수 없습니다. " + error.Message;
        }
        finally
        {
            backgroundAutoSave = null;
            finished.TrySetResult();
            if (!closing) RefreshButtons();
        }
    }

    private void StopOriginalAutoSave()
    {
        originalSaveTimer?.Stop();
        pendingOriginalSave = null;
    }
}
