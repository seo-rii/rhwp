using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private LocalAgentChatSession? chatSession;
    private ulong? chatDocumentId;
    private CancellationTokenSource? chatRequest;
    private Task<LocalAgentReply>? chatAgentRun;
    private (LocalAgentSelection Selection, string Text)? chatProposal;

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
        ChatApply.IsEnabled = idle && DocumentActionsAvailable && chatProposal is { } proposal &&
            proposal.Selection.Matches(editorInfo);
    }

    private void SetChatStatus(string message)
    {
        ChatStatus.Text = message;
        ChatStatus.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetChatProposal(LocalAgentSelection? selection, string? text)
    {
        chatProposal = selection is not null && text is not null ? (selection, text) : null;
        ChatProposal.Text = text ?? "";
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
        SetChatProposal(null, null);
        RefreshLocalAgentChat();
    }

    private async void OnApplyChatProposalClicked(object sender, RoutedEventArgs args)
    {
        if (!DocumentActionsAvailable || chatProposal is not { } proposal)
            return;
        SetChatProposal(null, null);
        await EnqueueDirectEdit(() => ApplyLocalAgentTextAsync(proposal.Selection, proposal.Text));
    }

    private async void OnSendChatClicked(object sender, RoutedEventArgs args)
    {
        if (chatRequest is not null || !DocumentActionsAvailable || !ChatSend.IsEnabled ||
            string.IsNullOrWhiteSpace(ChatInstruction.Text))
            return;

        string message = ChatInstruction.Text.Trim();
        using var request = new CancellationTokenSource();
        chatRequest = request;
        SetChatProposal(null, null);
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

            if (selection is not null && reply.Proposal is { } proposal &&
                context.Text != proposal.Replacement && selection.Matches(editorInfo))
            {
                string? restriction = ReplacementRestriction(selection.Range, proposal.Replacement);
                if (restriction is null)
                    SetChatProposal(selection, proposal.Replacement);
                else
                    SetChatStatus(restriction);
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

        DocumentAutomationSnapshot? snapshot = await worker.GetAutomationPageAsync(current, cancellation);
        if (snapshot is null)
            return new LocalAgentContext("page", "", Truncated: true, CanPropose: false, current.Page + 1);

        var content = new StringBuilder();
        bool truncated = snapshot.Truncated;
        foreach (DocumentAutomationParagraph paragraph in snapshot.Paragraphs)
        {
            if (paragraph.Text.Length == 0)
                continue;
            int separator = content.Length > 0 ? 1 : 0;
            int remaining = LocalAgentCli.MaxSelectionLength - content.Length - separator;
            if (remaining <= 0)
            {
                truncated = true;
                break;
            }
            int length = Math.Min(paragraph.Text.Length, remaining);
            if (length < paragraph.Text.Length && char.IsHighSurrogate(paragraph.Text[length - 1]))
                length--;
            if (separator > 0)
                content.Append('\n');
            content.Append(paragraph.Text.AsSpan(0, length));
            truncated |= !paragraph.TextComplete || length != paragraph.Text.Length;
        }

        return new LocalAgentContext("page", content.ToString(), truncated, CanPropose: false, current.Page + 1);
    }
}
