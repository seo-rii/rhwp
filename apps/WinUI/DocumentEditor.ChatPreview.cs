using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI.ViewManagement;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private Canvas? agentPreviewLayer;
    private UISettings? agentPreviewColors;
    private LocalAgentReview? previewReview;
    private LocalAgentContext? previewContext;
    private CancellationTokenSource? previewRequest;
    private readonly Dictionary<LocalAgentEdit, AgentPreviewGeometry> previewGeometry = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LocalAgentEdit, TextBlock> previewHints = new(ReferenceEqualityComparer.Instance);
    private (ulong Placement, double Zoom, uint First, uint Last)? previewLayout;

    private void ClearChatPreview()
    {
        ClearAgentPageComparison();
        previewRequest?.Cancel();
        previewRequest = null;
        previewReview = null;
        previewContext = null;
        previewGeometry.Clear();
        previewLayout = null;
        agentPreviewLayer?.Children.Clear();
        if (agentPreviewColors is not null)
        {
            agentPreviewColors.ColorValuesChanged -= OnChatPreviewColorsChanged;
            agentPreviewColors = null;
        }
    }

    private void OnChatPreviewColorsChanged(UISettings sender, object args) =>
        DispatcherQueue.TryEnqueue(() => { if (!closing && agentPreviewColors == sender) DrawChatPreview(force: true); });

    private void RefreshChatPreview()
    {
        foreach (var entry in previewHints.Keys.Where(e => e.Status != LocalAgentEditStatus.Pending ||
                     !ReferenceEquals(chatReview, previewReview) && chatReview?.Edits.Contains(e) != true).ToArray())
        {
            previewHints[entry].Visibility = Visibility.Collapsed;
            previewHints.Remove(entry);
        }
        if (closing || !chatPanelVisible || chatReview is not { } review || page is not { } sheet ||
            review.Context is not { } context || context.Source != sheet.Target || context.FontGeneration != sheet.FontGeneration ||
            (context.Scope == "page" ? context.PageNumber != sheet.Page + 1 && !review.HasPendingDocumentTarget : chatSelection?.Matches(editorInfo) != true) ||
            !review.Edits.Any(e => e.Status == LocalAgentEditStatus.Pending))
        {
            if (previewReview is not null) ClearChatPreview();
            return;
        }
        if (!ReferenceEquals(previewReview, review) || !ReferenceEquals(previewContext, context))
        {
            ClearChatPreview();
            previewReview = review;
            previewContext = context;
        }
        bool removed = false;
        foreach (var edit in previewGeometry.Keys.Where(e => e.Status != LocalAgentEditStatus.Pending).ToArray())
            removed |= previewGeometry.Remove(edit);
        DrawChatPreview(removed);
        if (previewRequest is null && review.Edits.Any(e => e.Status == LocalAgentEditStatus.Pending && !previewGeometry.ContainsKey(e)))
            _ = LoadChatPreviewAsync(review, context, sheet);
    }

    private async Task LoadChatPreviewAsync(LocalAgentReview review, LocalAgentContext context, PageInfo sheet)
    {
        using var request = new CancellationTokenSource();
        previewRequest = request;
        try
        {
            while (!request.IsCancellationRequested && ReferenceEquals(previewContext, context) &&
                review.Edits.FirstOrDefault(e => e.Status == LocalAgentEditStatus.Pending && !previewGeometry.ContainsKey(e)) is { } entry)
            {
                AgentPreviewGeometry geometry;
                try { geometry = await worker.ReadAgentPreviewAsync(sheet, review, entry, request.Token); }
                catch (Exception error) when (error is InvalidOperationException or InvalidDataException)
                {
                    geometry = AgentPreviewGeometry.Empty;
                }
                if (request.IsCancellationRequested || closing || !chatPanelVisible || !ReferenceEquals(previewReview, review) ||
                    !ReferenceEquals(review.Context, context) || page?.Target != sheet.Target ||
                    page.FontGeneration != sheet.FontGeneration) return;
                if (entry.Status != LocalAgentEditStatus.Pending) continue;
                previewGeometry[entry] = geometry;
                if (previewHints.TryGetValue(entry, out var hint))
                    hint.Text = geometry.Marks.Length == 0 ? entry.Proposal.Operation?.EmptyPreviewHint ?? "이 범위의 화면 위치를 표시할 수 없습니다." : $"문서에 제안 {entry.Id} 표시 중";
                DrawChatPreview(force: true);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested || closing) { }
        finally { if (ReferenceEquals(previewRequest, request)) previewRequest = null; }
    }

    private void DrawChatPreview(bool force = false)
    {
        if (!chatPanelVisible || previewContext is not { } context || page is not { } current ||
            context.Source != current.Target || context.FontGeneration != current.FontGeneration ||
            (context.PageNumber is uint sheet && sheet != current.Page + 1 && previewReview?.HasPendingDocumentTarget != true) ||
            continuousPages is not { } layout || !layout.Matches(current))
        {
            agentPreviewLayer?.Children.Clear();
            previewLayout = null;
            return;
        }
        if (previewGeometry.Count == 0) { agentPreviewLayer?.Children.Clear(); return; }
        var visible = VisiblePages(layout).Select(item => item.Index).ToHashSet();
        if (visible.Count == 0) { agentPreviewLayer?.Children.Clear(); previewLayout = null; return; }
        var view = (layout.PlacementVersion, zoom, visible.Min(), visible.Max());
        if (!force && previewLayout == view) return;
        previewLayout = view;
        agentPreviewLayer?.Children.Clear();
        if (agentPreviewLayer is null)
        {
            agentPreviewLayer = new Canvas { IsHitTestVisible = false };
            AutomationProperties.SetAccessibilityView(agentPreviewLayer, AccessibilityView.Raw);
            AutomationProperties.SetAutomationId(agentPreviewLayer, "AgentDocumentPreview");
            PageCanvas.Children.Insert(PageCanvas.Children.IndexOf(DirectEditOverlay), agentPreviewLayer);
        }
        if (agentPreviewColors is null)
        {
            agentPreviewColors = new UISettings();
            agentPreviewColors.ColorValuesChanged += OnChatPreviewColorsChanged;
        }
        var accent = new SolidColorBrush(agentPreviewColors.UIElementColor(UIElementType.Highlight));
        var onAccent = new SolidColorBrush(agentPreviewColors.UIElementColor(UIElementType.HighlightText));
        foreach (var (entry, geometry) in previewGeometry)
        {
            if (entry.Status != LocalAgentEditStatus.Pending) continue;
            bool labeled = false;
            foreach (var mark in geometry.Marks)
            {
                if (!visible.Contains(mark.Page) || !layout.TryGet(mark.Page, out var placement)) continue;
                var b = mark.Bounds;
                double x = Math.Clamp(b.X, 0, placement.Width), y = Math.Clamp(b.Y, 0, placement.Height);
                double right = Math.Clamp(b.X + b.Width, 0, placement.Width), bottom = Math.Clamp(b.Y + b.Height, 0, placement.Height);
                if (right <= x || bottom <= y) continue;
                double left = (placement.Left + x) * zoom, top = (placement.Top + y) * zoom;
                double width = (right - x) * zoom, height = (bottom - y) * zoom;
                Add(new Rectangle { Width = width, Height = height, Fill = accent, Opacity = 0.16 }, left, top);
                Add(new Rectangle { Width = width, Height = height, Stroke = accent, StrokeThickness = 2,
                    StrokeDashArray = new DoubleCollection { 3, 2 } }, left, top);
                if (labeled) continue;
                labeled = true;
                var cell = geometry.Cell?.Page == mark.Page ? geometry.Cell.Bounds : null;
                double maxRight = Math.Min(placement.Width, cell is null ? placement.Width : cell.X + cell.Width);
                double available = (maxRight - x) * zoom;
                if (available < 24) continue;
                string replacement = entry.After;
                if (replacement.Length > 90)
                {
                    int end = char.IsHighSurrogate(replacement[89]) ? 89 : 90;
                    replacement = replacement[..end] + "…";
                }
                var label = new TextBlock { Text = $"제안 {entry.Id} · " +
                    (replacement.Length == 0 ? "삭제" : replacement.ReplaceLineEndings(" ")),
                    FontSize = 11, Foreground = onAccent, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
                var badge = new Border { Child = label, Background = accent, CornerRadius = new(3),
                    Padding = new(4, 1, 4, 1), MaxWidth = Math.Min(260, available) };
                // Put a cell's replacement inside its border, and a text annotation just above the line.
                double badgeY = cell is null ? Math.Max(0, y * zoom - 18) : Math.Max(0, cell.Y * zoom);
                Add(badge, left, placement.Top * zoom + badgeY);
            }
        }
        void Add(FrameworkElement item, double x, double y)
        {
            Canvas.SetLeft(item, x);
            Canvas.SetTop(item, y);
            agentPreviewLayer.Children.Add(item);
        }
    }
}
