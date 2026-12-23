using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Rhwp.WinUI;

public sealed partial class DocumentCanvas : Canvas
{
    internal IReadOnlyList<DocumentAutomationPage> AutomationPages { get; private set; } = [];
    private ScrollViewer? automationViewport;
    private double zoom = 1;

    internal void UpdateAutomationViewport(ScrollViewer viewport, double pageZoom)
    {
        automationViewport = viewport;
        zoom = pageZoom;
    }

    private DocumentAutomationPage? AutomationPage(DocumentAutomationSnapshot snapshot) =>
        AutomationPages.FirstOrDefault(page => ReferenceEquals(page.Snapshot, snapshot));

    internal Rect AutomationClientBounds(DocumentAutomationSnapshot snapshot, DocumentAutomationNode node)
    {
        if (AutomationPage(snapshot) is not { } page ||
            automationViewport is not { ViewportWidth: > 0, ViewportHeight: > 0 } scroll ||
            XamlRoot is not { IsHostVisible: true } root)
            return default;

        double pageLeft = page.Left * zoom;
        double pageTop = page.Top * zoom;
        var viewport = new CaretBounds((scroll.HorizontalOffset - pageLeft) / zoom, (scroll.VerticalOffset - pageTop) / zoom,
            scroll.ViewportWidth / zoom, scroll.ViewportHeight / zoom);
        if (node.VisibleBounds(viewport) is not { } bounds)
            return default;

        var local = new Rect(pageLeft + bounds.X * zoom, pageTop + bounds.Y * zoom, bounds.Width * zoom, bounds.Height * zoom);
        Rect inRoot = TransformToVisual(root.Content).TransformBounds(local);
        // WinUI translates the peer's physical client bounds into UI Automation screen bounds.
        double scale = root.RasterizationScale;
        return new Rect(inRoot.X * scale, inRoot.Y * scale, inRoot.Width * scale, inRoot.Height * scale);
    }

    /// Reading past the visible area brings the paragraph, and then its page, into view.
    internal void ScrollAutomationIntoView(DocumentAutomationSnapshot snapshot, DocumentAutomationNode node)
    {
        if (AutomationPage(snapshot) is not { } page || node.Bounds is not { } bounds ||
            automationViewport is not { ViewportHeight: > 0 } scroll)
            return;

        double top = (page.Top + bounds.Y) * zoom;
        double bottom = top + bounds.Height * zoom;
        if (top >= scroll.VerticalOffset && bottom <= scroll.VerticalOffset + scroll.ViewportHeight)
            return;
        scroll.ChangeView(null, Math.Max(0, top - scroll.ViewportHeight / 4), null, true);
    }

    internal void SetAutomationPages(IReadOnlyList<DocumentAutomationPage> pages)
    {
        bool same = AutomationPages.Select(page => page.Snapshot).SequenceEqual(pages.Select(page => page.Snapshot),
            ReferenceEqualityComparer.Instance);
        // Placement also changes when an earlier page is measured.
        AutomationPages = pages;
        if (same)
            return;

        if (AutomationPeer.ListenerExists(AutomationEvents.StructureChanged)
            && FrameworkElementAutomationPeer.FromElement(this) is DocumentCanvasAutomationPeer peer)
        {
            peer.InvalidatePeer();
            peer.RaiseStructureChangedEvent(AutomationStructureChangeType.ChildrenInvalidated, null);
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new DocumentCanvasAutomationPeer(this);
}

internal sealed class DocumentCanvasAutomationPeer : FrameworkElementAutomationPeer
{
    private readonly DocumentCanvas canvas;
    // Keep the peers of pages that stay in the tree, so that the reading
    // position survives when a neighbouring page is added or removed.
    private Dictionary<DocumentAutomationSnapshot, AutomationPeer> pagePeers = new(ReferenceEqualityComparer.Instance);

    internal DocumentCanvasAutomationPeer(DocumentCanvas owner) : base(owner) => canvas = owner;

    protected override string GetClassNameCore() => nameof(DocumentCanvas);
    protected override string GetNameCore() => "문서 내용";
    protected override string GetHelpTextCore() => canvas.AutomationPages.Any(page => page.Snapshot.Truncated)
        ? "문서 내용의 일부만 제공됩니다."
        : "";
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
    protected override bool IsControlElementCore() => true;
    protected override bool IsContentElementCore() => true;

    protected override IList<AutomationPeer> GetChildrenCore()
    {
        var current = new Dictionary<DocumentAutomationSnapshot, AutomationPeer>(ReferenceEqualityComparer.Instance);
        var documentChildren = new List<AutomationPeer>();
        foreach (DocumentAutomationPage page in canvas.AutomationPages)
        {
            if (!pagePeers.TryGetValue(page.Snapshot, out AutomationPeer? peer))
                peer = new DocumentContentAutomationPeer(canvas, page.Snapshot, DocumentAutomationNode.Build(page.Snapshot));
            current[page.Snapshot] = peer;
            documentChildren.Add(peer);
        }
        pagePeers = current;

        // The bitmap is only a visual surface. Keep real controls such as the
        // inline TextBox in the tree so WinUI provides their automation patterns.
        var children = new List<AutomationPeer>();
        if (base.GetChildrenCore() is { } visualPeers)
        {
            foreach (AutomationPeer peer in visualPeers)
            {
                if (peer.GetAutomationControlType() != AutomationControlType.Image)
                    children.Add(peer);
            }
        }
        children.AddRange(documentChildren);
        return children;
    }
}

internal sealed class DocumentContentAutomationPeer(DocumentCanvas canvas,
    DocumentAutomationSnapshot snapshot, DocumentAutomationNode node) : AutomationPeer, IScrollItemProvider
{
    private IList<AutomationPeer>? children;

    protected override string GetClassNameCore() => node.Role switch
    {
        DocumentAutomationRole.Page => "DocumentPage",
        DocumentAutomationRole.Table => "DocumentTable",
        DocumentAutomationRole.Cell => "DocumentCell",
        DocumentAutomationRole.Region => "DocumentRegion",
        DocumentAutomationRole.Image => "DocumentImage",
        _ => "DocumentParagraph",
    };

    protected override string GetNameCore() => node.Name;
    protected override string GetAutomationIdCore() => node.Key;
    protected override string GetHelpTextCore() => node.HelpText;
    protected override AutomationControlType GetAutomationControlTypeCore() =>
        node.Role switch
        {
            DocumentAutomationRole.Paragraph => AutomationControlType.Text,
            DocumentAutomationRole.Image => AutomationControlType.Image,
            _ => AutomationControlType.Group,
        };
    protected override AutomationHeadingLevel GetHeadingLevelCore() => node.HeadingLevel is { } level
        ? AutomationHeadingLevel.None + Math.Clamp(level, 1, 9)
        : AutomationHeadingLevel.None;
    protected override bool IsControlElementCore() => true;
    protected override bool IsContentElementCore() => true;
    protected override bool IsKeyboardFocusableCore() => false;
    protected override bool HasKeyboardFocusCore() => false;
    protected override bool IsEnabledCore() => true;

    protected override object? GetPatternCore(PatternInterface patternInterface) =>
        patternInterface == PatternInterface.ScrollItem ? this : base.GetPatternCore(patternInterface);
    public void ScrollIntoView() => canvas.ScrollAutomationIntoView(snapshot, node);

    protected override bool IsOffscreenCore() => GetBoundingRectangleCore() is not { Width: > 0, Height: > 0 };
    protected override Rect GetBoundingRectangleCore() => canvas.AutomationClientBounds(snapshot, node);

    protected override IList<AutomationPeer> GetChildrenCore() => children ??= node.Children
        .Select(child => (AutomationPeer)new DocumentContentAutomationPeer(canvas, snapshot, child)).ToList();
}
