using Microsoft.UI.Xaml;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private NativeDocumentInfo? editorInfo;
    private bool editorBusy;
    private ulong? pendingRecoveryDocument;
    private long? recoveryIntervalDue;
    private long? recoveryIdleDue;
    private long? recoverySavedAt;

    private async void OnUndoClicked(object sender, RoutedEventArgs args) =>
        await RunHistoryActionAsync(redo: false);

    private async void OnRedoClicked(object sender, RoutedEventArgs args) =>
        await RunHistoryActionAsync(redo: true);

    private Task RunHistoryActionAsync(bool redo)
    {
        if (!DocumentActionsAvailable)
            return Task.CompletedTask;

        return EnqueueDirectEdit(() => EditHistoryAsync(redo));
    }

    private async Task EditHistoryAsync(bool redo)
    {
        if (page is not PageInfo current ||
            (redo ? editorInfo?.CanRedo : editorInfo?.CanUndo) != true)
            return;

        CancellationToken token = CancellationToken.None;
        EditResult edit = redo
            ? await worker.RedoAsync(current.Target, token)
            : await worker.UndoAsync(current.Target, token);
        await RefreshEditedPageAsync(current, edit);
        if (directEditing)
            await UpdateDirectGeometryAsync(followCaret: true);
    }

    private async Task RefreshEditedPageAsync(PageInfo previous, EditResult edit)
    {
        PageCaret? editCaret = directGeometry?.Caret ?? (pendingEditPaint?.Target == previous.Target ? pendingEditPaint?.Caret : null);
        if (edit.Target != previous.Target)
        {
            // Keep the last good image while a new layout and raster are requested.
            // Any in-flight image or accessibility response belongs to the old revision.
            pendingEditPaint = editCaret is null ? null : (edit.Target, editCaret);
            renderRequest?.Cancel();
            renderTimer.Stop();
            viewVersion++;
            UpdateAutomationDocument(null);
            DrawSearchHighlight(null);
            ClearDirectGeometry();
            ClearTableCellBlock();
        }

        page = previous with { Target = edit.Target };
        if (editorInfo is NativeDocumentInfo prior && prior.DocumentId == edit.Target.DocumentId)
        {
            // A selection change can keep the same revision. Composition changes
            // sometimes advance the render revision without changing committed history.
            editorInfo = prior with
            {
                Revision = edit.Target.Revision,
                Selection = edit.Outcome.Selection,
                CompositionId = edit.Outcome.CompositionId,
            };
            if (edit.Target == previous.Target && !edit.Outcome.HistoryChanged)
                return;
        }

        var (info, updated) = await worker.ReadEditedPageAsync(previous, edit.Target, CancellationToken.None);
        editorInfo = info;
        documentError = null;
        UpdateTitle();
        if (edit.Outcome.HistoryChanged)
        {
            if (info.IsDirty)
                ScheduleCommittedRecovery();
            else
                await ClearRecoveryAsync();
        }

        if (updated is null)
            return;

        page = updated;
        SetPageSize(updated);
        QueueRender(priorityPage: editCaret?.Page ?? updated.Page);
    }

    private void ScheduleCommittedRecovery()
    {
        ScheduleOriginalAutoSave();
        if (editorInfo is not { IsDirty: true } info || checkpointTarget == info.Target ||
            (!preferences.RecoveryEnabled && !preferences.IdleSaveEnabled))
            return;

        if (pendingRecoveryDocument != info.DocumentId)
        {
            ResetRecoverySchedule();
            pendingRecoveryDocument = info.DocumentId;
        }

        long now = Environment.TickCount64;
        if (preferences.RecoveryEnabled)
            recoveryIntervalDue ??= (recoverySavedAt ?? now) + preferences.RecoveryIntervalMinutes * 60_000L;
        if (preferences.IdleSaveEnabled)
            recoveryIdleDue = now + preferences.IdleDelaySeconds * 1_000L;

        long due = Math.Min(recoveryIntervalDue ?? long.MaxValue, recoveryIdleDue ?? long.MaxValue);
        recoveryTimer.Stop();
        recoveryTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, due - now));
        recoveryTimer.Start();
    }

    private void ResetRecoverySchedule()
    {
        recoveryTimer.Stop();
        pendingRecoveryDocument = null;
        recoveryIntervalDue = null;
        recoveryIdleDue = null;
    }

    private void RefreshRecoverySchedule()
    {
        ResetRecoverySchedule();
        ScheduleCommittedRecovery();
    }

    private void OnRecoveryTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (closing || pendingRecoveryDocument is not ulong expected)
            return;
        if (!DocumentActionsAvailable)
        {
            recoveryTimer.Interval = TimeSpan.FromMilliseconds(650);
            recoveryTimer.Start();
            return;
        }

        ResetRecoverySchedule();
        if (editorInfo is { IsDirty: true, CompositionId: null } info && info.DocumentId == expected)
            EnqueueDirectEdit(() => CheckpointRecoveryAsync(info));
    }

    private void UpdateTitle()
    {
        if (owner is { } window)
            window.UpdateTitle(this);
    }
}
