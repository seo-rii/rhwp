using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private LocalAgentChatSession? chatSession;
    private ulong? chatDocumentId;
    private CancellationTokenSource? chatRequest;
    private Task<LocalAgentReply>? chatAgentRun;
    private const string StaleChatProposal = "문서나 대상 위치가 바뀌었습니다. 현재 위치에서 다시 요청하세요.";
    private LocalAgentReview? chatReview;
    private LocalAgentSelection? chatSelection;
    private readonly HashSet<LocalAgentEdit> queuedChatApprovals = new(ReferenceEqualityComparer.Instance);

    private void OnLocalAgentChatClicked(object sender, RoutedEventArgs args) => ShowLocalAgentChat(focusInstruction: true);

    private void ShowLocalAgentChat(bool focusInstruction)
    {
        if (!DocumentActionsAvailable)
            return;

        if (ChatProvider.ItemsSource is null)
        {
            ChatProvider.ItemsSource = Enum.GetValues<LocalAgentProvider>().Select(LocalAgentCli.DisplayName).ToArray();
            ChatProvider.SelectedIndex = (int)(chatSession?.Provider ?? PreferredLocalAgent);
            ChatInstruction.MaxLength = LocalAgentCli.MaxInstructionLength;
        }
        ShowEditorSidePanel(EditorSidePanel.Chat);
        RefreshLocalAgentChat();
        if (!focusInstruction) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!closing && activeSidePanel == EditorSidePanel.Chat)
                ChatInstruction.Focus(FocusState.Programmatic);
        });
    }

    private void OnCloseLocalAgentChatClicked(object sender, RoutedEventArgs args) => HideLocalAgentChat();

    private void HideLocalAgentChat()
    {
        CloseEditorSidePanel(EditorSidePanel.Chat);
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
        if (ChatSend is null) return;
        bool idle = chatRequest is null;
        var edits = chatReview?.Edits ?? [];
        if (!edits.Any(e => e.Status == LocalAgentEditStatus.Applying) &&
            chatReview is { } review && review.Context is { Source: { } source } captured &&
            (page?.Target != source || page.FontGeneration != captured.FontGeneration ||
             (captured.Scope == "page" ? page.Page + 1 != captured.PageNumber && !review.HasPendingDocumentTarget : chatSelection?.Matches(editorInfo) != true)))
            review.Invalidate();
        if (CanQueueDirectEdit && ChatAutoApprove?.IsChecked == true && chatReview is { } autoReview)
            QueueAutomaticChatApprovals(autoReview);
        RefreshChatPreview();
        RefreshChatBatchActions();
        if (activeSidePanel != EditorSidePanel.Chat) return;

        bool pending = edits.Any(e => e.Status is LocalAgentEditStatus.Pending or LocalAgentEditStatus.Applying);
        bool hasTurns = ChatMessages.Children.Count > 0;
        bool sameDocument = !hasTurns || chatDocumentId == page?.Target.DocumentId;
        if (!sameDocument && idle) SetChatStatus("다른 문서에서 이어가려면 새 대화를 시작하세요.");
        else chatTurn?.UpdateActivity();
        if (idle)
            ChatContextSummary.Text = CurrentLocalAgentSelection() is not null ? "문서 MCP · 선택한 텍스트"
                : page is { } current ? $"문서 MCP · {current.Page + 1}쪽" : "문서 MCP · 열린 문서 없음";
        ChatProvider.IsEnabled = idle && !hasTurns;
        ChatModel.IsEnabled = idle;
        ChatEffort.IsEnabled = idle;
        ChatInstruction.IsReadOnly = !idle;
        ChatSend.IsEnabled = idle && !pending && sameDocument && DocumentActionsAvailable &&
            !string.IsNullOrWhiteSpace(ChatInstruction.Text);
        ChatStop.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
        ChatReset.IsEnabled = idle && hasTurns;
        ChatHistory.IsEnabled = idle && AgentConversationKey() is not null;
    }

    private void SetChatStatus(string message, bool busy = false)
    {
        if (ChatStatus.Text == message && ChatActivityRing.IsActive == busy) return;
        ChatStatus.Text = message;
        ChatActivityRing.IsActive = busy;
        ChatActivityRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ChatActivityRow.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        FollowChatEnd();
    }

    private void OnChatInstructionChanged(object sender, TextChangedEventArgs args) => RefreshLocalAgentChat();
    private void OnStopChatClicked(object sender, RoutedEventArgs args)
    {
        chatRequest?.Cancel();
        CancelChatImageReview();
        chatReview?.Invalidate();
        chatTurn?.UpdateActivity();
    }

    private async void OnResetChatClicked(object sender, RoutedEventArgs args)
    {
        if (chatRequest is not null) return;
        await PersistAgentConversationAsync(suspend: false);
        chatTurn = null;
        CancelChatImageReview();
        chatReview?.Invalidate();
        chatReview = null;
        chatSession = null;
        chatDocumentId = null;
        chatSelection = null;
        archivedChatTurns.Clear();
        restoredChatTurns.Clear();
        chatArchiveSession = Guid.NewGuid().ToString("N");
        ChatAutoApprove.IsChecked = false;
        chatScroll.Reset();
        restoreChatOffset = null;
        ChatMessages.Children.Clear();
        SetChatStatus("");
        RefreshLocalAgentChat();
    }

    private void OnChatAutoApproveChanged(object sender, RoutedEventArgs args)
    {
        if (ChatAutoApprove.IsChecked == true && chatReview is { } review)
            QueueAutomaticChatApprovals(review);
        chatTurn?.UpdateActivity();
    }

    private async void QueueChatApproval(LocalAgentReview review, LocalAgentEdit entry, bool automatic)
    {
        if (chatBatchQueued) return;
        if (agentComparisonReview == review && agentComparison?.Edits is [var compared] && ReferenceEquals(compared, entry))
        {
            QueueChatBatchApproval(review, [entry]);
            return;
        }
        if (!CanQueueDirectEdit || closing || chatReview != review || !queuedChatApprovals.Add(entry)) return;
        try { await EnqueueDirectEdit(Apply); }
        finally { queuedChatApprovals.Remove(entry); }

        async Task Apply()
        {
            if (closing || review != chatReview || (automatic && ChatAutoApprove.IsChecked != true) ||
                !review.Begin(entry)) return;
            bool written = false;
            try
            {
                var context = review.Context;
                if (HasActiveComposition || page is not { } current || current.Target.DocumentId != chatDocumentId ||
                    !LocalAgentReview.TryResolve(entry, context, out var change))
                    throw new InvalidOperationException(StaleChatProposal);
                uint[] affected = change.Operation is LocalAgentNewTab or LocalAgentSelectEdit ? [] :
                    await FindChatLayoutPagesAsync(current, context, change);
                var previousLayout = affected.Length == 0 ? null :
                    await CaptureChatLayoutAsync(current, ChatLayoutPages(affected));
                LocalAgentContext next;
                if (change.Operation is { } operation)
                {
                    if (context.Source != current.Target || context.FontGeneration != current.FontGeneration ||
                        (context.Scope == "page" ? context.PageNumber != current.Page + 1 && change.Remote is null &&
                            change.TargetId is not (LocalAgentContext.StartTarget or LocalAgentContext.EndTarget) : chatSelection?.Matches(editorInfo) != true) ||
                        context.RangeFor(change) is not { } range)
                        throw new InvalidOperationException(StaleChatProposal);
                    var operationPage = change.Remote?.Page ?? current;
                    var operationContext = change.Remote?.Context ?? context;
                    if (operation is LocalAgentNewTab document)
                    {
                        await OpenAgentDocumentTabAsync(document.Body);
                        review.Finish(entry, LocalAgentEditStatus.Applied, LocalAgentContext.NoDocument);
                        return;
                    }
                    EditResult edit;
                    if (operation is LocalAgentPictureChoice picture)
                    {
                        EditResult? inserted = await ChooseAgentPictureAsync(review, context, operationPage, range, picture);
                        if (inserted is null)
                        {
                            review.Finish(entry, LocalAgentEditStatus.Rejected, context);
                            return;
                        }
                        edit = inserted;
                    }
                    else edit = await operation.ApplyAsync(worker, operationPage, operationContext, range, CancellationToken.None);
                    written = true;
                    directEditing = true;
                    preferredX = null;
                    await RefreshEditedPageAsync(current, edit);
                    await UpdateDirectGeometryAsync(followCaret: false);
                    if (page is not { } updated || updated.Target != edit.Target || updated.FontGeneration != current.FontGeneration)
                        throw new InvalidOperationException(StaleChatProposal);
                    if (context.Scope == "selection")
                    {
                        var retained = CurrentLocalAgentSelection();
                        if (retained is not null && context.SelectedRange is { } previous &&
                            SamePosition(retained.Range.Anchor, previous.Anchor) && SamePosition(retained.Range.Focus, previous.Focus))
                        {
                            chatSelection = retained;
                            next = await CaptureLocalAgentContextAsync(updated, retained, CancellationToken.None);
                        }
                        else next = LocalAgentContext.NoDocument;
                    }
                    else next = await CaptureLocalAgentContextAsync(updated, null, CancellationToken.None);
                }
                else if (chatSelection is { } selected)
                {
                    if (ReplacementRestriction(selected.Range, change.Replacement) is { } error)
                        throw new InvalidOperationException(error);
                    if (!await ApplyLocalAgentTextAsync(selected, change.Replacement))
                        throw new InvalidOperationException(StaleChatProposal);
                    written = true;
                    next = LocalAgentContext.NoDocument;
                }
                else
                {
                    if (current.Target != context.Source || current.FontGeneration != context.FontGeneration ||
                        current.Page + 1 != context.PageNumber) throw new InvalidOperationException(StaleChatProposal);
                    var edit = await worker.ApplyAgentPageEditAsync(current, context, change, CancellationToken.None);
                    written = true;
                    directEditing = true;
                    preferredX = null;
                    await RefreshEditedPageAsync(current, edit);
                    await UpdateDirectGeometryAsync(followCaret: false);
                    if (page is not { } updated || updated.Target != edit.Target || updated.Page != current.Page ||
                        updated.FontGeneration != current.FontGeneration) throw new InvalidOperationException(StaleChatProposal);
                    next = await CaptureLocalAgentContextAsync(updated, null, CancellationToken.None);
                }
                review.Finish(entry, LocalAgentEditStatus.Applied, next);
                if (written && affected.Length > 0 && page is { } after)
                    await CheckChatLayoutAsync(review, current, after, affected, previousLayout);
            }
            catch (Exception error)
            {
                // If the native write succeeded but a subsequent layout read failed, preserve the applied
                // decision and invalidate outstanding addresses before the agent can attempt another edit.
                entry.Failure = error.Message;
                if (written) review.Invalidate();
                review.Finish(entry, written ? LocalAgentEditStatus.Applied : LocalAgentEditStatus.Stale);
                if (!closing) SetChatStatus(error.Message);
            }
        }
    }

    private static TextBlock ChatText(string text, double size = 14, bool selectable = false) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = selectable,
    };

    // Use native selectable runs for agent Markdown; code and emphasis never create active content.
    private static void FormatChatReply(TextBlock answer, string source)
    {
        answer.Text = "";
        answer.Inlines.Clear();
        AutomationProperties.SetName(answer, source);
        if (source.Length > 32768)
        {
            answer.Text = source;
            return;
        }
        var mono = new FontFamily("Consolas");
        bool fenced = false, first = true;
        foreach (string rawLine in source.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (answer.Inlines.Count >= 512) { answer.Inlines.Clear(); answer.Text = source; return; }
            if (rawLine.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                fenced = !fenced;
                continue;
            }
            if (!first) answer.Inlines.Add(new LineBreak());
            first = false;
            string line = rawLine;
            if (fenced) { answer.Inlines.Add(new Run { Text = line, FontFamily = mono }); continue; }
            int heading = 0;
            while (heading < line.Length && heading < 6 && line[heading] == '#') heading++;
            if (heading > 0 && line.Length > heading && line[heading] == ' ')
                line = line[(heading + 1)..];
            else heading = 0;
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
                line = "• " + line[2..];
            void Add(string value, bool strong = false, bool code = false)
            {
                if (value.Length == 0) return;
                var run = new Run { Text = value };
                if (code) run.FontFamily = mono;
                if (strong || heading != 0) run.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                if (heading != 0) run.FontSize = heading < 3 ? 17 : 15;
                answer.Inlines.Add(run);
            }
            for (int offset = 0; offset < line.Length;)
            {
                if (answer.Inlines.Count >= 512) { answer.Inlines.Clear(); answer.Text = source; return; }
                int start = offset;
                while (start < line.Length && line[start] != '`' &&
                    !(line[start] == '*' && start + 1 < line.Length && line[start + 1] == '*')) start++;
                Add(line[offset..start]);
                if (start == line.Length) break;
                bool code = line[start] == '`';
                string marker = code ? "`" : "**";
                int end = line.IndexOf(marker, start + marker.Length, StringComparison.Ordinal);
                if (end < 0) { Add(marker); offset = start + marker.Length; continue; }
                Add(line[(start + marker.Length)..end], strong: !code, code: code);
                offset = end + marker.Length;
            }
        }
    }

    private Border ChatCard(UIElement child) => new() { Style = (Style)ChatMessages.Resources["ChatCardStyle"], Child = child };

    private Action<LocalAgentEdit> AddChatChanges(Func<LocalAgentEdit, StackPanel> location, LocalAgentReview review)
    {
        var cards = new Dictionary<int, Action>();
        return entry =>
        {
            if (!cards.TryGetValue(entry.Id, out var refresh))
            {
                var content = new StackPanel { Spacing = 4 };
                content.Children.Add(ChatText($"제안 {entry.Id} · {entry.Location}", 13));
                var previewHint = ChatText("문서 위치 확인 중…", 12);
                previewHints[entry] = previewHint;
                content.Children.Add(previewHint);
                var diff = new StackPanel { Spacing = 4 };
                diff.Children.Add(ChatText("현재", 12));
                string before = entry.Proposal.Operation?.DisplayBefore(entry.Before) ?? entry.Before;
                diff.Children.Add(ChatText(before.Length == 0 ? "(비어 있음)" : before, selectable: true));
                var proposed = ChatText(entry.Proposal.Operation?.Label ?? "제안 문구", 12);
                proposed.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                diff.Children.Add(new Border { Child = proposed, BorderThickness = new(3, 0, 0, 0),
                    Padding = new(6, 0, 0, 0), BorderBrush = (Brush)DirectEditOverlay.Resources["DirectSelectionBrush"] });
                diff.Children.Add(ChatText(entry.After, selectable: true));
                if (before.Length + entry.Proposal.Replacement.Length > 480)
                    content.Children.Add(new Expander { Header = "변경 내용 보기", Content = diff,
                        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
                else content.Children.Add(diff);
                if (entry.Proposal.Operation is not (LocalAgentNewTab or LocalAgentPictureChoice or LocalAgentSelectEdit))
                    content.Children.Add(AgentPageComparisonControl(review, entry));
                if (entry.Proposal.Remote is { } remote)
                {
                    var show = new HyperlinkButton { Content = $"{remote.Page.Page + 1}쪽에서 보기" };
                    AutomationProperties.SetAutomationId(show, $"LocalAgentChatShowTarget{entry.Id}");
                    show.Click += async (_, _) =>
                    {
                        if (entry.Status != LocalAgentEditStatus.Pending || page is not { } current ||
                            !LocalAgentReview.TryResolve(entry, review.Context, out var change) ||
                            change.Remote?.Page is not { } destination || destination.Target != current.Target) return;
                        try
                        {
                            if (await EnsurePagePlacementAsync(current, destination.Page, CancellationToken.None) is not { } placement ||
                                page?.Target != current.Target || entry.Status != LocalAgentEditStatus.Pending) return;
                            if (previewGeometry.TryGetValue(entry, out var geometry) &&
                                geometry.Marks.FirstOrDefault(m => m.Page == destination.Page) is { } mark)
                            {
                                PreferViewportPage(current, placement);
                                double left = placement.ScrollLeft(PageScroll.HorizontalOffset, PageScroll.ViewportWidth, ViewZoom);
                                double top = (placement.Top + mark.Bounds.Y) * ViewZoom - PageScroll.ViewportHeight / 3;
                                NavigateViewport(new(left, top), keyboard: true);
                            }
                            else await GoToPageAsync(current, destination.Page, preserveSelection: true);
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException) { SetChatStatus(ex.Message); }
                    };
                    content.Children.Add(show);
                }
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var approve = new Button { Content = "승인" };
                var reject = new Button { Content = "거부" };
                AutomationProperties.SetAutomationId(approve, $"LocalAgentChatApprove{entry.Id}");
                AutomationProperties.SetAutomationId(reject, $"LocalAgentChatReject{entry.Id}");
                void Approve(object sender, RoutedEventArgs args) => QueueChatApproval(review, entry, automatic: false);
                void Reject(object sender, RoutedEventArgs args)
                {
                    if (chatReview == review && entry.Status == LocalAgentEditStatus.Pending) review.Finish(entry, LocalAgentEditStatus.Rejected);
                }
                approve.Click += Approve;
                reject.Click += Reject;
                actions.Children.Add(approve);
                actions.Children.Add(reject);
                content.Children.Add(actions);
                var status = ChatText("", 12);
                AutomationProperties.SetAutomationId(status, $"LocalAgentChatDecision{entry.Id}");
                content.Children.Add(status);
                var card = ChatCard(content);
                AutomationProperties.SetAutomationId(card, $"LocalAgentChatProposal{entry.Id}");
                AutomationProperties.SetName(card, $"{entry.Location} 변경 제안");
                location(entry).Children.Add(card);
                refresh = () =>
                {
                    actions.Visibility = entry.Status == LocalAgentEditStatus.Pending ? Visibility.Visible : Visibility.Collapsed;
                    if (entry.Status is LocalAgentEditStatus.Applied or LocalAgentEditStatus.Rejected or LocalAgentEditStatus.Stale)
                    {
                        approve.Click -= Approve;
                        reject.Click -= Reject;
                    }
                    status.Text = entry.Status switch
                    {
                        LocalAgentEditStatus.Applied => "적용됨", LocalAgentEditStatus.Rejected => "거부됨",
                        LocalAgentEditStatus.Applying => "적용 중…", LocalAgentEditStatus.Stale => "대상이 변경됨", _ => "",
                    };
                    if (entry.Failure is { } failure) status.Text += " · " + failure;
                    AutomationProperties.SetName(status, status.Text);
                    status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                };
                cards[entry.Id] = refresh;
                if (ChatAutoApprove.IsChecked == true && entry.Status == LocalAgentEditStatus.Pending)
                    QueueAutomaticChatApprovals(review);
            }
            refresh();
            FollowChatEnd();
            RefreshLocalAgentChat();
        };
    }

    private async void OnSendChatClicked(object sender, RoutedEventArgs args)
    {
        if (chatRequest is not null || !DocumentActionsAvailable || !ChatSend.IsEnabled) return;
        string message = ChatInstruction.Text.Trim();
        CancelChatImageReview();
        using var request = new CancellationTokenSource();
        chatRequest = request;
        chatTurn = null;
        ChatTurn? submitted = null;
        SetChatStatus("문서에 연결하는 중…", true);
        RefreshLocalAgentChat();
        try
        {
            var current = page;
            var selection = CurrentLocalAgentSelection();
            var context = await CaptureLocalAgentContextAsync(current, selection, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (current?.Target != page?.Target || current?.Page != page?.Page ||
                (selection is not null && !selection.Matches(editorInfo)))
                throw new InvalidOperationException("문서가 바뀌었습니다. 메시지를 다시 보내세요.");

            chatSession ??= new LocalAgentChatSession((LocalAgentProvider)ChatProvider.SelectedIndex);
            chatDocumentId = current?.Target.DocumentId;
            chatSelection = selection;
            var review = new LocalAgentReview(context) { ReadDocument = ReadLiveChatToolAsync };
            chatReview = review;
            var turn = new StackPanel { Spacing = 7 };
            var question = ChatCard(ChatText(message, selectable: true));
            question.HorizontalAlignment = HorizontalAlignment.Right;
            AutomationProperties.SetName(question, "내 메시지");
            turn.Children.Add(question);
            var name = ChatText(LocalAgentCli.DisplayName(chatSession.Provider), 12);
            turn.Children.Add(name);
            while (ChatMessages.Children.Count >= 12)
            {
                ArchiveHiddenAgentTurn(ChatMessages.Children[0]);
                if (!chatScroll.FollowsEnd && ChatMessages.Children[0] is FrameworkElement oldest)
                    restoreChatOffset = Math.Max(0, (restoreChatOffset ?? chatScroll.LastOffset) - oldest.ActualHeight - ChatMessages.Spacing);
                ChatMessages.Children.RemoveAt(0);
            }
            ChatMessages.Children.Add(turn);
            FollowChatEnd();
            chatTurn = submitted = new ChatTurn(this, turn, review, message);
            archivedChatTurns.Add(submitted);
            if (archivedChatTurns.Count > LocalAgentConversationStore.MaxTurns) archivedChatTurns.RemoveAt(0);
            ChatInstruction.Text = "";
            submitted.UpdateActivity();
            chatAgentRun = chatSession.SendAsync(message, context, (provider, prompt, _, token) =>
                LocalAgentCli.RunChatAsync(provider, prompt, review, null, token, CurrentAgentModelOptions(provider)), request.Token);
            await chatAgentRun;
            if (!closing) submitted.Finish();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            chatReview?.Invalidate();
            if (!closing)
            {
                if (submitted is not null) submitted.Finish("요청을 중지했습니다.");
                else SetChatStatus("요청을 중지했습니다.");
            }
        }
        catch (Exception error)
        {
            chatReview?.Invalidate();
            if (!closing)
            {
                if (submitted is not null) submitted.Finish(error.Message);
                else SetChatStatus(error.Message);
            }
        }
        finally
        {
            chatRequest = null;
            chatAgentRun = null;
            await PersistAgentConversationAsync(suspend: false);
            if (!closing) RefreshLocalAgentChat();
        }
    }

    private async Task<LocalAgentContext> CaptureLocalAgentContextAsync(PageInfo? current,
        LocalAgentSelection? selected, CancellationToken cancellation)
    {
        if (selected is not null)
        {
            string captured = await worker.ReadAgentSelectionTextAsync(selected.Target, selected.Range, cancellation);
            var context = LocalAgentContext.FromSelection(captured) with
                { Source = selected.Target, FontGeneration = current?.FontGeneration, SelectedRange = selected.Range };
            return await worker.ReadAgentSelectionFeaturesAsync(context, cancellation);
        }

        if (current is null)
            return LocalAgentContext.NoDocument;

        TextPosition? caret = editorInfo is { Editing: true, Selection: { } range } info && info.Target == current.Target &&
            SamePosition(range.Anchor, range.Focus) ? range.Focus : null;
        return await worker.ReadAgentWritingContextAsync(current, caret, cancellation);
    }
}
