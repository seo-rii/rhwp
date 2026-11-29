using System.Text.Json;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private async Task<object> ReadLiveChatToolAsync(LocalAgentReview review, LocalAgentMcpTool tool,
        LocalAgentContext context, JsonElement args, CancellationToken token)
    {
        async Task<PageInfo> Capture()
        {
            var captured = new TaskCompletionSource<PageInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (closing || !ReferenceEquals(chatReview, review) || !review.IsCurrent(context) ||
                    page is not { } active || active.Target != context.Source || active.FontGeneration != context.FontGeneration ||
                    (context.Scope == "page" ? context.PageNumber != active.Page + 1 && !review.HasPendingDocumentTarget : chatSelection?.Matches(editorInfo) != true))
                    captured.TrySetException(new InvalidOperationException(StaleChatProposal));
                else captured.TrySetResult(active);
            })) throw new OperationCanceledException();
            return await captured.Task.WaitAsync(token).ConfigureAwait(false);
        }
        PageInfo active = await Capture().ConfigureAwait(false);
        if (context.PageNumber is uint capturedPage && capturedPage != active.Page + 1)
            active = await worker.GetPageAsync(active, checked(capturedPage - 1), token).ConfigureAwait(false);
        object result = await tool.Read!(worker, active, context, args, token).ConfigureAwait(false);
        await Capture().ConfigureAwait(false);
        return result;
    }
}
