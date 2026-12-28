using System.ComponentModel;
using System.Text.Json;
using Microsoft.UI.Xaml;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private CancellationTokenSource? chatImageReview;
    private Task chatImageReviewRun = Task.CompletedTask;

    private void CancelChatImageReview()
    {
        var request = chatImageReview;
        chatImageReview = null;
        request?.Cancel();
    }

    private void OnChatReviewImagesUnchecked(object sender, RoutedEventArgs args) => CancelChatImageReview();

    private static uint[] ChatLayoutPages(uint[] affected) =>
        affected.SelectMany(index => new[] { index, index + 1 }).Distinct().ToArray();

    private async Task<Dictionary<uint, LocalAgentLayoutSignals>?> CaptureChatLayoutAsync(
        PageInfo document, uint[] pages)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { return await LocalAgentLayoutReview.InspectAsync(worker, document, pages, timeout.Token); }
        catch (Exception error) when (LayoutReviewFailure(error)) { return null; }
    }

    private async Task<uint[]> FindChatLayoutPagesAsync(PageInfo document, LocalAgentContext context,
        LocalAgentProposal change)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { return await LocalAgentLayoutReview.FindPagesAsync(worker, document, context, change, timeout.Token); }
        catch (Exception error) when (LayoutReviewFailure(error)) { return [change.Remote?.Page.Page ?? document.Page]; }
    }

    private async Task CheckChatLayoutAsync(LocalAgentReview review, PageInfo before, PageInfo after,
        uint[] affected, Dictionary<uint, LocalAgentLayoutSignals>? previous)
    {
        if (closing || !IsCurrentChatLayout(after) || before.Target == after.Target)
            return;
        var turn = chatTurn;
        var current = await CaptureChatLayoutAsync(after, ChatLayoutPages(affected));
        if (closing || !ReferenceEquals(chatReview, review) || !IsCurrentChatLayout(after))
            return;
        if (previous is null || current is null || before.FontGeneration != after.FontGeneration)
        {
            turn?.AddLayoutReview("수정은 적용됐습니다. 레이아웃을 자동으로 확인할 수 없었습니다.");
        }
        else
        {
            foreach (var (index, signals) in current)
            {
                if (!previous.TryGetValue(index, out var baseline))
                {
                    if (index < before.PageCount) continue;
                    baseline = LocalAgentLayoutSignals.Clear;
                }
                var increased = signals.IncreasesFrom(baseline);
                if (increased.Length > 0)
                    turn?.AddLayoutReview($"{index + 1}쪽 레이아웃 확인 · {string.Join(", ", increased)}");
            }
        }

        if (turn is null) return;
        turn.ReviewedLayoutPages.UnionWith(affected);
        if (after.PageCount > before.PageCount)
            foreach (uint index in new[] { before.PageCount, after.PageCount - 1 })
                turn.ReviewedLayoutPages.Add(index);
        if (ChatReviewImages.IsChecked != true || review.Initial.Scope != "page" ||
            chatSession is not { } session)
            return;
        var edits = review.Edits.Where(e => e.Status == LocalAgentEditStatus.Applied).ToArray();
        if (!LocalAgentLayoutReview.IsLarge(edits, turn.ReviewedLayoutPages.Count))
            return;
        QueueChatImageReview(review, turn, after, turn.ReviewedLayoutPages.ToArray(), session.Provider, CurrentAgentModelOptions(session.Provider));
    }

    private void QueueChatImageReview(LocalAgentReview review, ChatTurn turn, PageInfo document,
        uint[] affected, LocalAgentProvider provider, LocalAgentModelOptions options)
    {
        var pages = LocalAgentLayoutReview.SamplePages(affected.Where(p => p < document.PageCount),
            LocalAgentLayoutReview.MaxImagePages);
        if (pages.Length == 0) return;
        CancelChatImageReview();
        chatImageReview = new CancellationTokenSource();
        chatImageReviewRun = RunChatImageReviewAsync(chatImageReviewRun, chatImageReview, review, turn,
            document, pages, provider, options);
    }

    private async Task RunChatImageReviewAsync(Task previous, CancellationTokenSource request,
        LocalAgentReview review, ChatTurn turn, PageInfo document, uint[] pages,
        LocalAgentProvider provider, LocalAgentModelOptions options)
    {
        using var lifetime = request;
        try
        {
            await previous;
            request.Token.ThrowIfCancellationRequested();
            // Approvals can arrive while the provider is still processing its editing turn.
            // The separate read-only review should see the final accepted revision.
            if (chatAgentRun is { } pending)
            {
                try { await pending.WaitAsync(request.Token); }
                catch (Exception error) when (LayoutReviewFailure(error)) { }
            }
            request.Token.ThrowIfCancellationRequested();
            if (closing || chatReview != review || !IsCurrentChatLayout(document) ||
                ChatReviewImages.IsChecked != true)
                return;
            await review.DecisionsAsync(wait: true, request.Token);
            if (closing || chatReview != review || !IsCurrentChatLayout(document))
                return;
            request.CancelAfter(TimeSpan.FromSeconds(45));
            string result = await LocalAgentLayoutReview.ReviewImagesAsync(worker, document, pages, provider, options, request.Token);
            if (!closing && chatReview == review && IsCurrentChatLayout(document) && !request.IsCancellationRequested)
                turn.AddLayoutReview("AI 쪽 이미지 검토 · " + result);
        }
        catch (Exception error) when (LayoutReviewFailure(error))
        {
            if (!closing && chatReview == review && IsCurrentChatLayout(document) && chatImageReview == request &&
                ChatReviewImages.IsChecked == true)
                turn.AddLayoutReview("수정은 적용됐습니다. AI 쪽 이미지 검토를 완료하지 못했습니다.");
        }
        finally { if (chatImageReview == request) chatImageReview = null; }
    }

    private bool IsCurrentChatLayout(PageInfo document) =>
        page is { } current && current.Target == document.Target && current.FontGeneration == document.FontGeneration;

    private static bool LayoutReviewFailure(Exception error) => error is
        IOException or InvalidOperationException or ArgumentException or JsonException or
        TimeoutException or OperationCanceledException or NotSupportedException or
        Win32Exception or UnauthorizedAccessException or KeyNotFoundException;
}
