using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private bool chatBatchQueued;

    private void QueueAutomaticChatApprovals(LocalAgentReview review)
    {
        if (chatBatchQueued) return;
        var available = review.Edits.Where(e => e.Status == LocalAgentEditStatus.Pending && !queuedChatApprovals.Contains(e)).ToArray();
        var together = available.Where(LocalAgentBatchPlan.CanCombine).ToArray();
        if (together.Length > 1) { QueueChatBatchApproval(review, together); return; }
        foreach (var edit in available) QueueChatApproval(review, edit, automatic: true);
    }

    private void OnApproveChatBatchClicked(object sender, RoutedEventArgs args)
    {
        if (chatReview is { } review) QueueChatBatchApproval(review,
            review.Edits.Where(e => e.Status == LocalAgentEditStatus.Pending && LocalAgentBatchPlan.CanCombine(e)).ToArray());
    }

    private async void OnPreviewChatBatchClicked(object sender, RoutedEventArgs args)
    {
        if (chatReview is not { } review || page is not { } current || chatBatchQueued) return;
        var entries = review.Edits.Where(e => e.Status == LocalAgentEditStatus.Pending && LocalAgentBatchPlan.CanCombine(e)).ToArray();
        if (entries.Length < 2) return;
        ChatPreviewBatch.IsEnabled = false;
        await ShowAgentPageComparisonAsync(review, entries, current, ChatPreviewBatch);
        RefreshChatBatchActions();
    }

    private async void QueueChatBatchApproval(LocalAgentReview review, LocalAgentEdit[] entries)
    {
        if (closing || chatBatchQueued || !CanQueueDirectEdit || chatReview != review || entries.Length == 0 ||
            entries.Any(queuedChatApprovals.Contains)) return;
        try { _ = LocalAgentBatchPlan.Create(review.Context, entries); }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException) { SetChatStatus(error.Message); return; }
        chatBatchQueued = true;
        RefreshLocalAgentChat();
        try { await EnqueueDirectEdit(Apply); }
        finally { chatBatchQueued = false; RefreshLocalAgentChat(); }

        async Task Apply()
        {
            if (closing || review != chatReview || HasActiveComposition || page is not { } current ||
                current.Target != review.Context.Source || current.FontGeneration != review.Context.FontGeneration || !review.BeginBatch(entries)) return;
            bool committed = false;
            PreparedAgentBatch? prepared = null;
            try
            {
                var context = review.Context;
                prepared = TakeAgentPageComparison(review, entries) ??
                    await worker.PrepareAgentBatchAsync(current, context, entries, CancellationToken.None);
                if (prepared.After.Target.Revision == 0)
                {
                    review.FinishBatch(entries, LocalAgentEditStatus.Applied, context);
                    SetChatStatus("현재 문서에 이미 같은 설정이 적용되어 있습니다.");
                    return;
                }
                var affected = prepared.AffectedPages;
                var previous = await CaptureChatLayoutAsync(current, ChatLayoutPages(affected));
                var edit = await worker.CommitDocumentSnapshotAsync(current.Target, prepared.Snapshot,
                    prepared.SourceSelection, CancellationToken.None);
                committed = true;
                directEditing = true;
                preferredX = null;
                await RefreshEditedPageAsync(current, edit);
                await UpdateDirectGeometryAsync(followCaret: false);
                var next = page is { } updated && updated.Target == edit.Target
                    ? await CaptureLocalAgentContextAsync(updated, null, CancellationToken.None) : LocalAgentContext.NoDocument;
                chatSelection = null;
                review.FinishBatch(entries, LocalAgentEditStatus.Applied, next);
                SetChatStatus($"수정안 {entries.Length}개를 적용했습니다. 한 번에 실행 취소할 수 있습니다.");
                if (page is { } after)
                    await CheckChatLayoutAsync(review, current, after, affected, previous);
            }
            catch (Exception error)
            {
                foreach (var entry in entries) entry.Failure = committed ? error.Message : "작업 전체를 적용하지 않았습니다. " + error.Message;
                review.FinishBatch(entries, committed ? LocalAgentEditStatus.Applied : LocalAgentEditStatus.Pending);
                if (committed) review.Invalidate();
                if (!closing) { ChatAutoApprove.IsChecked = false; SetChatStatus(error.Message); }
            }
            finally
            {
                if (prepared is not null) await prepared.DisposeAsync();
                await PersistAgentConversationAsync(suspend: false);
            }
        }
    }

    private void RefreshChatBatchActions()
    {
        if (ChatApproveBatch is null) return;
        var pending = chatReview?.Edits.Where(e => e.Status == LocalAgentEditStatus.Pending && LocalAgentBatchPlan.CanCombine(e)).ToArray() ?? [];
        ChatApproveBatch.Visibility = pending.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        ChatApproveBatch.IsEnabled = !chatBatchQueued && CanQueueDirectEdit;
        ChatApproveBatch.Content = $"{pending.Length}개 함께 승인 · 실행 취소 1회";
        ChatPreviewBatch.Visibility = ChatApproveBatch.Visibility;
        ChatPreviewBatch.IsEnabled = ChatApproveBatch.IsEnabled;
    }
}
