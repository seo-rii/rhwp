using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class MainWindow
{
    private LocalAgentChatSession? chatSession;
    private LocalAgentContext? chatContext;
    private ulong? chatDocumentId;
    private LocalAgentSelection? chatSelection;
    private CancellationTokenSource? chatRequest;
    private Task<LocalAgentReply>? chatAgentRun;
    private (LocalAgentSelection Selection, string Text)? chatProposal;
    private (uint? Page, bool HasSelection)? chatScopes;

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
        bool canConfigure = idle && !hasHistory;
        if (canConfigure)
        {
            var options = (Page: page?.Page, HasSelection: CurrentLocalAgentSelection() is not null);
            if (chatScopes != options)
            {
                int previous = ChatScope.SelectedIndex;
                chatScopes = options;
                ChatScope.Items.Clear();
                ChatScope.Items.Add("공유 안 함");
                if (options.Page is uint pageNumber)
                    ChatScope.Items.Add($"{pageNumber + 1}쪽의 텍스트");
                if (options.HasSelection)
                    ChatScope.Items.Add("선택한 텍스트");
                ChatScope.SelectedIndex = Math.Clamp(previous, 0, ChatScope.Items.Count - 1);
                if (previous >= ChatScope.Items.Count)
                    ChatScope.SelectedIndex = 0;
            }
        }

        bool sameDocument = !hasHistory || chatDocumentId == page?.Target.DocumentId;
        if (!sameDocument && idle)
            SetChatStatus("다른 문서에서 이어가려면 새 대화를 시작하세요.");

        ChatProvider.IsEnabled = ChatScope.IsEnabled = canConfigure;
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
        chatContext = null;
        chatSelection = null;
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
            if (chatSession is null)
            {
                PageInfo? current = page;
                chatSelection = ChatScope.SelectedIndex == 2 ? CurrentLocalAgentSelection() : null;
                chatContext = await CaptureLocalAgentContextAsync(ChatScope.SelectedIndex, current, chatSelection, request.Token);
                chatDocumentId = current?.Target.DocumentId;
                chatSession = new LocalAgentChatSession((LocalAgentProvider)ChatProvider.SelectedIndex);
            }

            chatAgentRun = chatSession.SendAsync(message, chatContext, LocalAgentCli.RunChatAsync, request.Token);
            LocalAgentReply reply = await chatAgentRun;
            if (closing)
                return;

            ChatTranscript.Text = string.Join("\n\n", chatSession.History.Select(turn =>
                $"나\n{turn.Instruction}\n\n{LocalAgentCli.DisplayName(chatSession.Provider)}\n{turn.Reply}"));
            ChatInstruction.Text = "";
            SetChatStatus("");

            if (chatSelection is { } selection && reply.Proposal is { } proposal &&
                chatContext is { } snapshot && snapshot.Text != proposal.Replacement && selection.Matches(editorInfo))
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
                chatContext = null;
                chatSelection = null;
            }
            if (!closing)
                RefreshLocalAgentChat();
        }
    }

    private async Task<LocalAgentContext?> CaptureLocalAgentContextAsync(int scope, PageInfo? current,
        LocalAgentSelection? selected, CancellationToken cancellation)
    {
        if (scope == 0)
            return null;

        if (scope == 2 && selected is not null && selected.Matches(editorInfo))
        {
            ClipboardSelection captured = await worker.CopySelectionAsync(selected.Target, cancellation);
            if (captured.PlainText is { Length: > 0 and <= LocalAgentCli.MaxSelectionLength } text)
                return new LocalAgentContext("selection", text, Truncated: false, CanPropose: true);
            throw new InvalidOperationException("더 짧은 텍스트를 선택해서 공유하세요.");
        }

        if (scope != 1 || current is null || page?.Target != current.Target)
            throw new InvalidOperationException("공유할 문서 범위가 바뀌었습니다.");

        DocumentAutomationSnapshot? snapshot = await worker.GetAutomationPageAsync(current, cancellation);
        if (snapshot is null)
            throw new InvalidOperationException("이 Native 라이브러리에서 현재 쪽의 텍스트를 읽을 수 없습니다.");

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

        if (content.Length == 0)
            throw new InvalidOperationException("현재 쪽에 공유할 텍스트가 없습니다.");
        return new LocalAgentContext("page", content.ToString(), truncated, CanPropose: false);
    }
}
