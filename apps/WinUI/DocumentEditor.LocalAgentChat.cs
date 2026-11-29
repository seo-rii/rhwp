using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private LocalAgentChatSession? chatSession;
    private ulong? chatDocumentId;
    private CancellationTokenSource? chatRequest;
    private Task<LocalAgentReply>? chatAgentRun;
    private sealed record ReviewedChatProposal(PageInfo Page, LocalAgentSelection? Selection,
        LocalAgentContext Context, LocalAgentProposal Change);
    private const string StaleChatProposal = "제안의 대상이 바뀌었습니다. 현재 문서에서 다시 요청하세요.";
    private ReviewedChatProposal? chatProposal;

    private void OnLocalAgentChatClicked(object sender, RoutedEventArgs args)
    {
        if (LocalAgentChatPane.Visibility == Visibility.Visible)
        {
            HideLocalAgentChat();
            return;
        }
        if (!DocumentActionsAvailable)
            return;

        if (ChatProvider.ItemsSource is null)
        {
            ChatProvider.ItemsSource = Enum.GetValues<LocalAgentProvider>().Select(LocalAgentCli.DisplayName).ToArray();
            ChatProvider.SelectedIndex = (int)PreferredLocalAgent;
            ChatInstruction.MaxLength = LocalAgentCli.MaxInstructionLength;
        }
        LocalAgentChatPane.Visibility = Visibility.Visible;
        RefreshLocalAgentChat();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!closing && LocalAgentChatPane.Visibility == Visibility.Visible)
                ChatInstruction.Focus(FocusState.Programmatic);
        });
    }

    private void OnEditorWorkspaceSizeChanged(object sender, SizeChangedEventArgs args)
    {
        double width = args.NewSize.Width;
        LocalAgentChatPane.Width = Math.Min(Math.Clamp(width * 0.35, 320, 456), width * 0.54);
    }

    private void OnCloseLocalAgentChatClicked(object sender, RoutedEventArgs args) => HideLocalAgentChat();

    private void HideLocalAgentChat()
    {
        LocalAgentChatPane.Visibility = Visibility.Collapsed;
        RestorePageEditFocus();
    }

    private LocalAgentSelection? CurrentLocalAgentSelection()
    {
        if (!directEditing || dragPointer is not null || page is not { } current ||
            editorInfo?.Selection is not { } range || SamePosition(range.Anchor, range.Focus))
            return null;

        var selection = new LocalAgentSelection(current.Target, range);
        return selection.Matches(editorInfo) ? selection : null;
    }

    private void RefreshLocalAgentChat()
    {
        if (LocalAgentChatPane?.Visibility != Visibility.Visible)
            return;

        bool idle = chatRequest is null;
        bool hasHistory = chatSession?.History.Count is > 0;
        if (idle)
        {
            string summary = CurrentLocalAgentSelection() is not null ? "문서 MCP · 선택한 텍스트"
                : page is { } current ? $"문서 MCP · {current.Page + 1}쪽"
                : "문서 MCP · 열린 문서 없음";
            if (ChatContextSummary.Text != summary)
                ChatContextSummary.Text = summary;
        }

        bool sameDocument = !hasHistory || chatDocumentId == page?.Target.DocumentId;
        if (!sameDocument && idle)
            SetChatStatus("다른 문서에서 이어가려면 새 대화를 시작하세요.");

        ChatProvider.IsEnabled = idle && !hasHistory;
        ChatInstruction.IsReadOnly = !idle;
        ChatSend.IsEnabled = idle && sameDocument && DocumentActionsAvailable &&
            !string.IsNullOrWhiteSpace(ChatInstruction.Text);
        ChatStop.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
        ChatReset.IsEnabled = idle && hasHistory;
        bool currentProposal = chatProposal is { } proposal && CanApplyChatProposal(proposal);
        ChatApply.IsEnabled = idle && DocumentActionsAvailable && currentProposal;
        if (idle && chatProposal is not null && !currentProposal)
            SetChatStatus(StaleChatProposal);
        else if (idle && currentProposal && ChatStatus.Text == StaleChatProposal)
            SetChatStatus("");
    }

    private void SetChatStatus(string message)
    {
        ChatStatus.Text = message;
        ChatStatus.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private bool CanApplyChatProposal(ReviewedChatProposal proposal) =>
        !HasActiveComposition && page is { } current && current.Target == proposal.Page.Target &&
        (proposal.Selection is { } selected ? selected.Matches(editorInfo) :
            current.Page == proposal.Page.Page && current.FontGeneration == proposal.Page.FontGeneration);

    private void SetChatProposal(ReviewedChatProposal? proposal)
    {
        chatProposal = proposal;
        ChatProposal.Header = "대체 제안";
        ChatProposal.Text = proposal?.Change.Replacement ?? "";
        ChatApply.Content = "선택한 텍스트 바꾸기";
        if (proposal?.Change.TargetId is { } id && proposal.Context.Targets?.SingleOrDefault(t => t.Id == id) is { } item)
        {
            string original = proposal.Context.TextAt(item);
            string replacement = proposal.Change.Replacement;
            ChatProposal.Header = $"{proposal.Page.Page + 1}쪽 · {item.Location}";
            ChatProposal.Text = $"현재\n{(original.Length == 0 ? "(비어 있음)" : original)}\n\n" +
                $"변경 후\n{(replacement.Length == 0 ? "(비어 있음)" : replacement)}";
            ChatApply.Content = "이 위치에 적용";
        }
        ChatApply.Visibility = ChatProposal.Visibility = chatProposal is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnChatInstructionChanged(object sender, TextChangedEventArgs args) => RefreshLocalAgentChat();
    private void OnStopChatClicked(object sender, RoutedEventArgs args) => chatRequest?.Cancel();

    private void OnResetChatClicked(object sender, RoutedEventArgs args)
    {
        if (chatRequest is not null)
            return;
        chatSession = null;
        chatDocumentId = null;
        ChatTranscript.Text = "";
        SetChatStatus("");
        SetChatProposal(null);
        RefreshLocalAgentChat();
    }

    private async void OnApplyChatProposalClicked(object sender, RoutedEventArgs args)
    {
        if (!DocumentActionsAvailable || chatProposal is not { } proposal || !CanApplyChatProposal(proposal))
            return;
        await EnqueueDirectEdit(async () =>
        {
            if (!CanApplyChatProposal(proposal) || page is not { } current)
            {
                SetChatStatus(StaleChatProposal);
                return;
            }
            if (proposal.Selection is { } selection)
            {
                if (!await ApplyLocalAgentTextAsync(selection, proposal.Change.Replacement))
                {
                    SetChatStatus("선택이 바뀌었습니다. 현재 선택에서 다시 요청하세요.");
                    return;
                }
            }
            else
            {
                EditResult edit;
                try
                {
                    edit = await worker.ApplyAgentPageEditAsync(current, proposal.Context, proposal.Change, CancellationToken.None);
                }
                catch (Exception error) when (error is InvalidOperationException or InvalidDataException)
                {
                    SetChatStatus("제안을 적용할 수 없습니다. " + error.Message);
                    return;
                }
                directEditing = true;
                preferredX = null;
                await RefreshEditedPageAsync(current, edit);
                await UpdateDirectGeometryAsync(followCaret: true);
                RestorePageEditFocus();
            }
            SetChatProposal(null);
            SetChatStatus("변경을 적용했습니다.");
        });
    }

    private async void OnSendChatClicked(object sender, RoutedEventArgs args)
    {
        if (chatRequest is not null || !DocumentActionsAvailable || !ChatSend.IsEnabled ||
            string.IsNullOrWhiteSpace(ChatInstruction.Text))
            return;

        string message = ChatInstruction.Text.Trim();
        using var request = new CancellationTokenSource();
        chatRequest = request;
        SetChatProposal(null);
        SetChatStatus("응답을 기다리는 중…");
        RefreshLocalAgentChat();
        try
        {
            PageInfo? current = page;
            LocalAgentSelection? selection = CurrentLocalAgentSelection();
            LocalAgentContext context = await CaptureLocalAgentContextAsync(current, selection, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (current?.Target != page?.Target || current?.Page != page?.Page ||
                (selection is not null && !selection.Matches(editorInfo)))
                throw new InvalidOperationException("문서가 바뀌었습니다. 메시지를 다시 보내세요.");

            if (chatSession is null)
            {
                chatDocumentId = current?.Target.DocumentId;
                chatSession = new LocalAgentChatSession((LocalAgentProvider)ChatProvider.SelectedIndex);
            }
            chatAgentRun = chatSession.SendAsync(message, context, LocalAgentCli.RunChatAsync, request.Token);
            LocalAgentReply reply = await chatAgentRun;
            if (closing)
                return;

            ChatTranscript.Text = string.Join("\n\n", chatSession.History.Select(turn =>
                $"나\n{turn.Instruction}\n\n{LocalAgentCli.DisplayName(chatSession.Provider)}\n{turn.Reply}"));
            ChatInstruction.Text = "";
            SetChatStatus("");

            if (current is not null && reply.Proposal is { } proposal && context.Accepts(proposal))
            {
                var review = new ReviewedChatProposal(current, selection, context, proposal);
                if (!CanApplyChatProposal(review))
                    SetChatStatus(StaleChatProposal);
                else if (selection is not null && ReplacementRestriction(selection.Range, proposal.Replacement) is { } restriction)
                    SetChatStatus(restriction);
                else if (selection is null || context.Text != proposal.Replacement)
                    SetChatProposal(review);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (!closing)
                SetChatStatus("요청을 중지했습니다.");
        }
        catch (Exception error)
        {
            if (!closing)
                SetChatStatus(error.Message);
        }
        finally
        {
            chatRequest = null;
            chatAgentRun = null;
            if (chatSession?.History.Count == 0)
            {
                chatSession = null;
                chatDocumentId = null;
            }
            if (!closing)
                RefreshLocalAgentChat();
        }
    }

    private async Task<LocalAgentContext> CaptureLocalAgentContextAsync(PageInfo? current,
        LocalAgentSelection? selected, CancellationToken cancellation)
    {
        if (selected is not null)
        {
            ClipboardSelection captured = await worker.CopySelectionAsync(selected.Target, cancellation);
            return LocalAgentContext.FromSelection(captured.PlainText);
        }

        if (current is null)
            return LocalAgentContext.NoDocument;

        return LocalAgentContext.FromPage(current, await worker.GetAgentPageAsync(current, cancellation));
    }
}
