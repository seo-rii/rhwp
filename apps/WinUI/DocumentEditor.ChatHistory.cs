using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private readonly LocalAgentConversationStore agentConversations = new(Path.Combine(
        LocalAgentMcpServer.WorkspaceRoot(), "Conversations"));
    private readonly List<LocalAgentArchivedTurn> restoredChatTurns = [];
    private readonly List<ChatTurn> archivedChatTurns = [];
    private string chatArchiveSession = Guid.NewGuid().ToString("N");
    private CancellationTokenSource? chatArchiveDelay;
    private bool restoringChatArchive;
    private Task agentArchiveWrite = Task.CompletedTask;
    private string? agentWorkspaceIdentity;

    internal void SetAgentWorkspaceIdentity(string identity) => agentWorkspaceIdentity = identity;

    private void ArchiveHiddenAgentTurn(UIElement removed)
    {
        if (archivedChatTurns.FirstOrDefault(t => t.Owns(removed)) is not { } turn) return;
        restoredChatTurns.Add(turn.Capture());
        archivedChatTurns.Remove(turn);
        long Size(LocalAgentArchivedTurn item) => item.Instruction.Length + item.Reply.Length +
            item.Edits.Sum(e => (long)e.Before.Length + e.After.Length + e.Location.Length);
        long size = restoredChatTurns.Sum(Size);
        while (restoredChatTurns.Count > 1 && (restoredChatTurns.Count > LocalAgentConversationStore.MaxTurns || size > 512 * 1024))
        { size -= Size(restoredChatTurns[0]); restoredChatTurns.RemoveAt(0); }
    }

    private string? AgentConversationKey() => saveLocation is { } location && location.DocumentId == page?.Target.DocumentId
        ? LocalAgentConversationStore.DocumentKey(location.Location.Path)
        : agentWorkspaceIdentity is { Length: > 0 } identity ? LocalAgentConversationStore.RecoveryKey("workspace:" + identity)
        : recoveryLease is { } lease ? LocalAgentConversationStore.RecoveryKey(lease.Id) : null;

    private void ScheduleAgentConversationSave()
    {
        if (restoringChatArchive || closing) return;
        chatArchiveDelay?.Cancel();
        chatArchiveDelay = new();
        _ = SaveAfterPauseAsync(chatArchiveDelay);

        async Task SaveAfterPauseAsync(CancellationTokenSource pause)
        {
            try
            {
                await Task.Delay(750, pause.Token);
                if (ReferenceEquals(chatArchiveDelay, pause) && agentArchiveWrite.IsCompleted)
                    await PersistAgentConversationAsync(suspend: false);
            }
            catch (OperationCanceledException) when (pause.IsCancellationRequested) { }
            finally
            {
                if (ReferenceEquals(chatArchiveDelay, pause)) chatArchiveDelay = null;
                pause.Dispose();
            }
        }
    }

    // Called before replacement/close by the document lifecycle, and without suspension by autosave.
    internal async Task PersistAgentConversationAsync(bool suspend = true)
    {
        if (restoringChatArchive) return;
        if (suspend && chatRequest is { } active)
        {
            active.Cancel();
            chatReview?.Invalidate();
            try { if (chatAgentRun is { } run) await run; }
            catch (Exception error) when (error is OperationCanceledException or InvalidOperationException or IOException)
            { System.Diagnostics.Debug.WriteLine(error); }
            chatTurn?.Finish("이전 문서에서 중단됨 · 이어서 요청하면 현재 문서를 다시 확인합니다.");
        }
        if (chatSession is null || chatDocumentId != page?.Target.DocumentId || AgentConversationKey() is not { } key) return;
        try
        {
            var turns = restoredChatTurns.Concat(archivedChatTurns.Select(t => t.Capture()))
                .TakeLast(LocalAgentConversationStore.MaxTurns).ToArray();
            var value = new LocalAgentConversation(1, key, chatArchiveSession, DateTimeOffset.UtcNow,
                saveLocation?.Location.Fingerprint, chatSession.Provider, chatSession.Snapshot(chatReview), turns);
            agentArchiveWrite = agentConversations.SaveAsync(value);
            await agentArchiveWrite;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine(error);
            if (!closing) SetChatStatus("AI 대화 기록을 저장할 수 없습니다. " + error.Message);
        }
    }

    internal async Task RestoreAgentConversationAsync(LocalAgentConversation? chosen = null)
    {
        chatArchiveDelay?.Cancel();
        if (page is not { } current) return;
        restoringChatArchive = true;
        try
        {
            chatTurn = null;
            chatReview?.Invalidate();
            chatReview = null;
            chatSelection = null;
            chatSession = null;
            chatDocumentId = current.Target.DocumentId;
            chatArchiveSession = Guid.NewGuid().ToString("N");
            archivedChatTurns.Clear();
            restoredChatTurns.Clear();
            ChatAutoApprove.IsChecked = false;
            ChatMessages.Children.Clear();
            chatScroll.Reset();
            if (AgentConversationKey() is not { } key) return;
            var saved = chosen ?? await agentConversations.ReadLatestAsync(key);
            if (saved is not null && saved.DocumentKey != key) return;
            if (saved is null || page?.Target != current.Target || closing) return;
            chatSession = new(saved.Provider);
            chatSession.Restore(saved.Context);
            restoredChatTurns.AddRange(saved.Turns);
            bool changed = saved.Fingerprint != saveLocation?.Location.Fingerprint;
            var hint = ChatText(changed ? "이전 대화 이후 파일이 바뀌었습니다. 작업을 이어갈 때 현재 문서를 다시 확인합니다."
                : "이전 대화입니다. 미완료 작업은 현재 문서를 다시 확인한 뒤 새 수정안으로 제안합니다.", 12);
            AutomationProperties.SetAutomationId(hint, "LocalAgentConversationRestored");
            ChatMessages.Children.Add(hint);
            if (saved.Turns.Length > 12)
            {
                var older = new Expander { Header = $"이전 대화 {saved.Turns.Length - 12}개 보기", HorizontalAlignment = HorizontalAlignment.Stretch };
                older.Expanding += (_, _) =>
                {
                    if (older.Content is not null) return;
                    var items = new StackPanel { Spacing = 12 };
                    foreach (var turn in saved.Turns.SkipLast(12)) AddArchivedAgentTurn(turn, items);
                    older.Content = items;
                };
                older.Collapsed += (_, _) => older.Content = null;
                ChatMessages.Children.Add(older);
            }
            foreach (var turn in saved.Turns.TakeLast(12)) AddArchivedAgentTurn(turn);
            if (ChatProvider.ItemsSource is not null) ChatProvider.SelectedIndex = (int)saved.Provider;
            FollowChatEnd();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine(error);
            SetChatStatus("이전 AI 대화를 읽을 수 없습니다. " + error.Message);
        }
        finally
        {
            restoringChatArchive = false;
            if (!closing) RefreshLocalAgentChat();
        }
    }

    private async void OnAgentConversationHistoryClicked(object sender, RoutedEventArgs args)
    {
        if (chatRequest is not null || AgentConversationKey() is not { } key || page is not { } current) return;
        try
        {
            await PersistAgentConversationAsync(suspend: false);
            var recent = await agentConversations.ReadRecentAsync(key);
            if (closing || page?.Target != current.Target) return;
            var menu = new MenuFlyout();
            foreach (var archived in recent)
            {
                string topic = archived.Turns.FirstOrDefault()?.Instruction.ReplaceLineEndings(" ") ?? "대화";
                if (topic.Length > 34) topic = topic[..(char.IsHighSurrogate(topic[33]) ? 33 : 34)] + "…";
                var item = new MenuFlyoutItem { Text = $"{archived.Updated.ToLocalTime():MM-dd HH:mm} · {topic}" };
                item.Click += async (_, _) =>
                {
                    if (chatRequest is null && page?.Target == current.Target)
                        await RestoreAgentConversationAsync(archived);
                };
                menu.Items.Add(item);
            }
            if (menu.Items.Count == 0) menu.Items.Add(new MenuFlyoutItem { Text = "저장된 대화가 없습니다.", IsEnabled = false });
            menu.ShowAt(ChatHistory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { SetChatStatus("대화 기록을 열 수 없습니다. " + error.Message); }
    }

    private void AddArchivedAgentTurn(LocalAgentArchivedTurn turn, StackPanel? destination = null)
    {
        var body = new StackPanel { Spacing = 7 };
        body.Children.Add(ChatCard(ChatText(turn.Instruction, selectable: true)));
        var reply = ChatText("", selectable: true);
        FormatChatReply(reply, turn.Reply);
        body.Children.Add(reply);
        if (turn.Tools.Length != 0)
            body.Children.Add(new Expander { Header = $"도구 실행 기록 {turn.Tools.Length}개",
                Content = ChatText(string.Join("\n", turn.Tools), 12, selectable: true),
                HorizontalAlignment = HorizontalAlignment.Stretch });
        foreach (var edit in turn.Edits)
        {
            string state = edit.Status switch { "applied" => "적용됨", "rejected" => "거부됨", _ => "재확인 필요" };
            var diff = ChatText($"현재(기록)\n{edit.Before}\n\n제안(기록)\n{edit.After}", 12, selectable: true);
            body.Children.Add(new Expander { Header = $"{edit.Location} · {state}", Content = diff,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        }
        if (!string.IsNullOrWhiteSpace(turn.Notice)) body.Children.Add(ChatText(turn.Notice, 12));
        if (turn.Edits.Any(e => e.Status is not ("applied" or "rejected")) || !string.IsNullOrWhiteSpace(turn.Notice))
        {
            var resume = new Button { Content = "현재 문서에서 작업 이어서 요청" };
            AutomationProperties.SetAutomationId(resume, "LocalAgentConversationResume");
            resume.Click += (_, _) =>
            {
                if (chatRequest is not null || !DocumentActionsAvailable) return;
                // No persisted addresses, approvals, or executable operations enter the new review.
                chatSession?.RememberForResume(turn);
                ChatInstruction.Text = turn.Instruction;
                OnSendChatClicked(resume, new RoutedEventArgs());
            };
            body.Children.Add(resume);
        }
        (destination ?? ChatMessages).Children.Add(body);
    }
}
