using Microsoft.UI.Dispatching;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private DispatcherQueueTimer? originalSaveTimer;
    private ulong? pendingOriginalSave;

    private void ScheduleOriginalAutoSave()
    {
        if (!preferences.AutoSaveOriginal || closing || editorInfo is not { IsDirty: true } info ||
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
        if (!DocumentActionsAvailable || confirmingClose || dragPointer is not null || PinchOwnsViewport)
        {
            sender.Interval = TimeSpan.FromSeconds(3);
            sender.Start();
            return;
        }
        StopOriginalAutoSave();
        // Serialize publication with recovery checkpoints and keep collecting
        // keystrokes while file I/O is in progress. The queue owns editorBusy.
        await EnqueueDirectEdit(() => SaveDocumentAsync(saveAs: false, autoSaveDocument: expected));
        // Retry at the normal interval after a transient I/O error. A newer
        // edit or a different document already owns its own schedule.
        if (editorInfo?.DocumentId == expected)
            ScheduleOriginalAutoSave();
    }

    private void StopOriginalAutoSave()
    {
        originalSaveTimer?.Stop();
        pendingOriginalSave = null;
    }
}
