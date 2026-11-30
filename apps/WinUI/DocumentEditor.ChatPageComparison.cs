using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private CancellationTokenSource? agentComparisonRequest;
    private PreparedAgentBatch? agentComparison;
    private LocalAgentReview? agentComparisonReview;
    private Button? comparisonOpener;
    private Task agentComparisonCleanup = Task.CompletedTask;

    private void ClearAgentPageComparison()
    {
        agentComparisonRequest?.Cancel();
        agentComparisonRequest?.Dispose();
        agentComparisonRequest = null;
        agentComparisonReview = null;
        comparisonOpener = null;
        if (ChatComparisonPane?.Visibility == Visibility.Visible)
        {
            ChatComparisonPane.Visibility = Visibility.Collapsed;
            ChatConversationLayout.Visibility = Visibility.Visible;
            ChatComparisonControls.Children.Clear();
            ChatComparisonPages.Child = null;
        }
        if (agentComparison is { } previous)
        {
            agentComparison = null;
            agentComparisonCleanup = Task.WhenAll(agentComparisonCleanup, DisposeAgentComparisonAsync(previous));
        }
    }

    private static async Task DisposeAgentComparisonAsync(PreparedAgentBatch comparison)
    {
        try { await comparison.DisposeAsync(); }
        catch (Exception error) { System.Diagnostics.Debug.WriteLine(error); }
    }

    private PreparedAgentBatch? TakeAgentPageComparison(LocalAgentReview review, LocalAgentEdit[] entries)
    {
        if (agentComparison is not { } prepared || agentComparisonReview != review || prepared.Before.Target != page?.Target ||
            prepared.Before.FontGeneration != page.FontGeneration || prepared.Edits.Length != entries.Length ||
            !prepared.Edits.All(e => entries.Any(item => ReferenceEquals(item, e)))) return null;
        agentComparison = null;
        ClearAgentPageComparison();
        return prepared;
    }

    private UIElement AgentPageComparisonControl(LocalAgentReview review, LocalAgentEdit entry)
    {
        var open = new Button { Content = "실제 쪽 전후 비교", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(open, $"LocalAgentPageComparison{entry.Id}");
        open.Click += async (_, _) =>
        {
            if (entry.Status != LocalAgentEditStatus.Pending || page is not { } current || chatReview != review) return;
            open.IsEnabled = false;
            await ShowAgentPageComparisonAsync(review, [entry], current, open);
            open.IsEnabled = entry.Status == LocalAgentEditStatus.Pending;
        };
        return open;
    }

    private void OnCloseChatComparisonClicked(object sender, RoutedEventArgs args)
    {
        var opener = comparisonOpener;
        ClearAgentPageComparison();
        if (opener is { IsLoaded: true, IsEnabled: true }) opener.Focus(FocusState.Programmatic);
    }

    private void OnApproveChatComparisonClicked(object sender, RoutedEventArgs args)
    {
        if (agentComparisonReview is { } review && agentComparison is { } prepared)
            QueueChatBatchApproval(review, prepared.Edits);
    }

    private async Task ShowAgentPageComparisonAsync(LocalAgentReview review, LocalAgentEdit[] entries,
        PageInfo source, Button opener)
    {
        ClearAgentPageComparison();
        var request = new CancellationTokenSource();
        CancellationToken comparisonToken = request.Token;
        agentComparisonRequest = request;
        agentComparisonReview = review;
        comparisonOpener = opener;
        chatScroll.PauseFollowing();
        ChatConversationLayout.Visibility = Visibility.Collapsed;
        ChatComparisonApprove.Content = entries.Length == 1 ? "승인" : $"{entries.Length}개 함께 승인";
        ChatComparisonApprove.IsEnabled = false;
        ChatComparisonPane.Visibility = Visibility.Visible;
        ChatComparisonBack.Focus(FocusState.Programmatic);
        var status = ChatText("수정안을 쪽에 배치하는 중…", 12);
        AutomationProperties.SetAutomationId(status, "LocalAgentComparisonStatus");
        ChatComparisonControls.Children.Add(status);
        PreparedAgentBatch? prepared = null;
        try
        {
            await agentComparisonCleanup;
            prepared = await worker.PrepareAgentBatchAsync(source, review.Context, entries, comparisonToken);
            if (closing || request.IsCancellationRequested || page?.Target != source.Target || page.FontGeneration != source.FontGeneration ||
                chatReview != review || entries.Any(e => e.Status != LocalAgentEditStatus.Pending))
            {
                if (ReferenceEquals(agentComparisonRequest, request)) ClearAgentPageComparison();
                return;
            }
            agentComparison = prepared;
            prepared = null;
            var ready = agentComparison;
            status.Text = $"원본 {ready.Before.PageCount}쪽 → 수정안 {ready.After.PageCount}쪽 · 승인 전 원본 유지";
            var controls = new Grid { ColumnSpacing = 6 };
            controls.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            controls.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var pages = new NumberBox { Header = "비교할 쪽", Minimum = 1,
                Maximum = Math.Max(ready.Before.PageCount, ready.After.PageCount),
                Value = Math.Min(ready.AffectedPages[0] + 1, Math.Max(ready.Before.PageCount, ready.After.PageCount)),
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
            AutomationProperties.SetAutomationId(pages, "LocalAgentComparePage");
            var render = new Button { Content = "쪽 보기", VerticalAlignment = VerticalAlignment.Bottom };
            Grid.SetColumn(render, 1); controls.Children.Add(pages); controls.Children.Add(render);
            if (pages.Maximum > 1) ChatComparisonControls.Children.Add(controls);
            var imageHost = new Grid { ColumnSpacing = 8 };
            imageHost.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            imageHost.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            ChatComparisonPages.Child = imageHost;
            async Task Render()
            {
                if (!double.IsFinite(pages.Value) || pages.Value < 1 || pages.Value > pages.Maximum ||
                    agentComparison != ready || request.IsCancellationRequested) return;
                render.IsEnabled = false;
                pages.IsEnabled = false;
                ChatComparisonApprove.IsEnabled = false;
                try
                {
                    uint number = checked((uint)pages.Value - 1);
                    imageHost.Children.Clear();
                    await AddSide("원본", worker, ready.Before, 0);
                    await AddSide("수정안", ready.Worker, ready.After, 1);
                    if (agentComparison == ready && !request.IsCancellationRequested)
                        ChatComparisonApprove.IsEnabled = true;

                    async Task AddSide(string label, NativeWorkerDispatcher owner, PageInfo document, int column)
                    {
                        var side = new Grid { RowSpacing = 4 };
                        side.RowDefinitions.Add(new() { Height = GridLength.Auto });
                        side.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
                        side.Children.Add(ChatText(label, 12));
                        FrameworkElement pageContent;
                        if (number >= document.PageCount) pageContent = ChatText(label == "원본" ? "새로 추가되는 쪽" : "삭제되는 쪽", 12);
                        else
                        {
                            var frame = await owner.RenderAgentComparisonPageAsync(document, number, comparisonToken);
                            if (agentComparison != ready || request.IsCancellationRequested) return;
                            var bitmap = new WriteableBitmap(frame.PixelWidth, frame.PixelHeight);
                            using (var pixels = bitmap.PixelBuffer.AsStream()) pixels.Write(frame.Bgra, 0, frame.Bgra.Length);
                            bitmap.Invalidate();
                            var image = new Image { Source = bitmap, Stretch = Stretch.Uniform };
                            AutomationProperties.SetAutomationId(image, column == 0 ? "LocalAgentCompareBefore" : "LocalAgentCompareAfter");
                            AutomationProperties.SetName(image, $"{label} {number + 1}쪽");
                            AutomationProperties.SetAccessibilityView(image, AccessibilityView.Content);
                            pageContent = image;
                        }
                        Grid.SetRow(pageContent, 1);
                        side.Children.Add(pageContent);
                        Grid.SetColumn(side, column); imageHost.Children.Add(side);
                    }
                }
                catch (OperationCanceledException) when (request.IsCancellationRequested) { }
                catch (Exception error) { status.Text = "쪽 비교를 표시할 수 없습니다. " + error.Message; }
                finally { render.IsEnabled = true; pages.IsEnabled = true; }
            }
            render.Click += async (_, _) => await Render();
            var targetPages = ready.AffectedPages.Where(n => n < pages.Maximum).ToArray();
            if (targetPages.Length > 1)
            {
                var jump = new ComboBox { Header = "수정 위치로 이동", HorizontalAlignment = HorizontalAlignment.Stretch,
                    ItemsSource = targetPages.Select(n => $"{n + 1}쪽").ToArray(), SelectedIndex = 0 };
                AutomationProperties.SetAutomationId(jump, "LocalAgentAffectedPages");
                jump.SelectionChanged += async (_, _) =>
                {
                    if (jump.SelectedIndex < 0 || !render.IsEnabled) return;
                    pages.Value = targetPages[jump.SelectedIndex] + 1;
                    jump.IsEnabled = false;
                    try { await Render(); }
                    finally { jump.IsEnabled = true; }
                };
                ChatComparisonControls.Children.Insert(ChatComparisonControls.Children.IndexOf(controls), jump);
            }
            await Render();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested || closing) { }
        catch (Exception error) { status.Text = "쪽 비교를 준비할 수 없습니다. " + error.Message; }
        finally
        {
            // A displayed comparison keeps its cancellation source alive until it
            // is replaced/approved, because page navigation remains asynchronous.
            if (prepared is not null) await DisposeAgentComparisonAsync(prepared);
            if (agentComparison is null && ReferenceEquals(agentComparisonRequest, request))
            { agentComparisonRequest = null; request.Dispose(); }
        }
    }
}
