using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class MainWindow
{
    private LocalAgentProvider preferredLocalAgent = LocalAgentProvider.Codex;

    private async void OnLocalAgentChatClicked(object sender, RoutedEventArgs args) => await ShowLocalAgentChatAsync();

    private async Task ShowLocalAgentChatAsync()
    {
        if (!DocumentActionsAvailable || Root.XamlRoot is not { } root)
            return;

        PageInfo? current = page;
        LocalAgentSelection? selected = null;
        if (current is not null && directEditing && dragPointer is null &&
            editorInfo?.Selection is { } range && !SamePosition(range.Anchor, range.Focus))
        {
            var candidate = new LocalAgentSelection(current.Target, range);
            if (candidate.Matches(editorInfo))
                selected = candidate;
        }

        var provider = new ComboBox
        {
            Header = "에이전트", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = Enum.GetValues<LocalAgentProvider>().Select(LocalAgentCli.DisplayName).ToArray(),
            SelectedIndex = (int)preferredLocalAgent,
        };
        AutomationProperties.SetAutomationId(provider, "LocalAgentChatProvider");
        var scope = new ComboBox { Header = "공유할 문서 내용", HorizontalAlignment = HorizontalAlignment.Stretch };
        scope.Items.Add("공유 안 함");
        if (current is not null)
            scope.Items.Add($"{current.Page + 1}쪽의 텍스트");
        if (selected is not null)
            scope.Items.Add("선택한 텍스트");
        scope.SelectedIndex = 0;
        AutomationProperties.SetAutomationId(scope, "LocalAgentChatScope");
        var settings = new Grid { ColumnSpacing = 8 };
        settings.ColumnDefinitions.Add(new ColumnDefinition());
        settings.ColumnDefinitions.Add(new ColumnDefinition());
        settings.Children.Add(provider);
        Grid.SetColumn(scope, 1);
        settings.Children.Add(scope);

        var transcript = LocalAgentTextBox("대화", "", "LocalAgentChatTranscript", 252);
        transcript.MinHeight = 148;
        var instruction = new TextBox
        {
            Header = "메시지", MaxLength = LocalAgentCli.MaxInstructionLength, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, MinHeight = 56, MaxHeight = 112,
        };
        AutomationProperties.SetAutomationId(instruction, "LocalAgentChatInstruction");
        var send = new Button { Content = "보내기", IsEnabled = false };
        AutomationProperties.SetAutomationId(send, "LocalAgentChatSend");
        var stop = new Button { Content = "중지", Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(stop, "LocalAgentChatStop");
        var reset = new Button { Content = "새 대화", IsEnabled = false };
        AutomationProperties.SetAutomationId(reset, "LocalAgentChatReset");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(send);
        actions.Children.Add(stop);
        actions.Children.Add(reset);

        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(status, "LocalAgentChatStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var proposalView = LocalAgentTextBox("대체 제안", "", "LocalAgentChatProposal", 116);
        proposalView.Visibility = Visibility.Collapsed;

        var content = new StackPanel { Spacing = 10, MinWidth = 300 };
        content.Children.Add(settings);
        content.Children.Add(new TextBlock
        {
            Text = "보낸 메시지, 대화 이력과 공유 범위는 설치된 CLI를 통해 선택한 서비스로 전달됩니다.",
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(transcript);
        content.Children.Add(instruction);
        content.Children.Add(actions);
        content.Children.Add(status);
        content.Children.Add(proposalView);
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = "AI 채팅", Content = new ScrollViewer
            {
                Content = content, MaxHeight = 540, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            },
            CloseButtonText = "닫기",
        };
        AutomationProperties.SetAutomationId(dialog, "LocalAgentChat");

        LocalAgentChatSession? session = null;
        LocalAgentContext? context = null;
        CancellationTokenSource? activeRequest = null;
        Task? sending = null;
        string? replacement = null;
        bool dismissed = false;

        void RefreshChatActions()
        {
            bool idle = activeRequest is null;
            bool canConfigure = idle && session?.History.Count is not > 0;
            provider.IsEnabled = scope.IsEnabled = canConfigure;
            send.IsEnabled = idle && !string.IsNullOrWhiteSpace(instruction.Text);
            stop.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
            reset.IsEnabled = idle && session?.History.Count is > 0;
            dialog.IsPrimaryButtonEnabled = idle && replacement is not null;
        }

        void SetProposal(string? text)
        {
            replacement = text;
            proposalView.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
            proposalView.Text = text ?? "";
            dialog.PrimaryButtonText = text is null ? "" : "선택한 텍스트 바꾸기";
        }

        async Task SendAsync(string message)
        {
            using var request = new CancellationTokenSource();
            activeRequest = request;
            SetProposal(null);
            status.Text = "응답을 기다리는 중…";
            RefreshChatActions();
            try
            {
                if (session is null)
                {
                    context = await CaptureLocalAgentContextAsync(scope.SelectedIndex, current, selected, request.Token);
                    session = new LocalAgentChatSession((LocalAgentProvider)provider.SelectedIndex);
                }

                LocalAgentReply reply = await session.SendAsync(message, context, LocalAgentCli.RunChatAsync, request.Token);
                if (dismissed)
                    return;

                transcript.Text = string.Join("\n\n", session.History.Select(turn =>
                    $"나\n{turn.Instruction}\n\n{LocalAgentCli.DisplayName(session.Provider)}\n{turn.Reply}"));
                instruction.Text = "";
                status.Text = "";

                if (selected is not null && reply.Proposal is { } proposal && context is { } snapshot &&
                    selected.Matches(editorInfo) && snapshot.Text != proposal.Replacement)
                {
                    string? restriction = ReplacementRestriction(selected.Range, proposal.Replacement);
                    if (restriction is null)
                        SetProposal(proposal.Replacement);
                    else
                        status.Text = restriction;
                }
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested)
            {
                if (!dismissed)
                    status.Text = "요청을 중지했습니다.";
            }
            catch (Exception error)
            {
                if (!dismissed)
                    status.Text = error.Message;
            }
            finally
            {
                activeRequest = null;
                if (session?.History.Count == 0)
                {
                    session = null;
                    context = null;
                }
                if (!dismissed)
                    RefreshChatActions();
            }
        }

        instruction.TextChanged += (_, _) => RefreshChatActions();
        send.Click += async (_, _) =>
        {
            if (activeRequest is not null || string.IsNullOrWhiteSpace(instruction.Text))
                return;
            sending = SendAsync(instruction.Text.Trim());
            await sending;
        };
        stop.Click += (_, _) => activeRequest?.Cancel();
        reset.Click += (_, _) =>
        {
            session = null;
            context = null;
            transcript.Text = "";
            status.Text = "";
            SetProposal(null);
            RefreshChatActions();
        };
        dialog.Opened += (_, _) => instruction.Focus(FocusState.Programmatic);
        dialog.Closing += (_, _) =>
        {
            dismissed = true;
            activeRequest?.Cancel();
        };

        ContentDialogResult result = ContentDialogResult.None;
        editorBusy = true;
        localAgentDialog = dialog;
        RefreshButtons();
        try
        {
            result = await dialog.ShowAsync();
        }
        catch (Exception error)
        {
            StatusText.Text = error.Message;
        }
        finally
        {
            dismissed = true;
            activeRequest?.Cancel();
            if (sending is not null)
                await sending;

            localAgentDialog = null;
            editorBusy = false;
            if (!closing)
            {
                RefreshButtons();
                RestorePageEditFocus();
            }
        }

        if (result == ContentDialogResult.Primary && selected is not null && replacement is not null)
            await EnqueueDirectEdit(() => ApplyLocalAgentTextAsync(selected, replacement));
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
