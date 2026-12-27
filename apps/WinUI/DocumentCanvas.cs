using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Rhwp.WinUI;

public sealed partial class DocumentCanvas : Canvas
{
    private readonly Dictionary<InputSystemCursorShape, InputSystemCursor> pageCursors = new();
    private InputSystemCursorShape? currentCursor;
    private InputCursor? normalPageCursor;

    internal static InputSystemCursorShape TableCursorShape(string axis) => axis == "column"
        ? InputSystemCursorShape.SizeWestEast : InputSystemCursorShape.SizeNorthSouth;

    internal void SetPageCursor(InputSystemCursorShape? shape)
    {
        if (shape == currentCursor) return;
        normalPageCursor ??= ProtectedCursor ?? InputSystemCursor.Create(InputSystemCursorShape.Arrow);
        if (shape is { } system)
        {
            if (!pageCursors.TryGetValue(system, out var cursor))
                pageCursors[system] = cursor = InputSystemCursor.Create(system);
            ProtectedCursor = cursor;
        }
        else ProtectedCursor = normalPageCursor;
        currentCursor = shape;
    }

    internal bool AutomationActive { get; private set; }
    internal event Action? AutomationStarted;
    internal IReadOnlyList<DocumentAutomationPage> AutomationPages { get; private set; } = [];
    /// Applies a change that assistive technology made to a form control.
    internal Action<DocumentFormAddress, object>? FormChangeRequested { get; set; }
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
        double native = scroll.ZoomFactor;
        var viewport = new CaretBounds((scroll.HorizontalOffset / native - pageLeft) / zoom,
            (scroll.VerticalOffset / native - pageTop) / zoom,
            scroll.ViewportWidth / (native * zoom), scroll.ViewportHeight / (native * zoom));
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

        double scale = zoom * scroll.ZoomFactor;
        double top = (page.Top + bounds.Y) * scale;
        double bottom = top + bounds.Height * scale;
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

    protected override AutomationPeer OnCreateAutomationPeer()
    {
        if (!AutomationActive)
        {
            AutomationActive = true;
            DispatcherQueue.TryEnqueue(() => AutomationStarted?.Invoke());
        }
        return new DocumentCanvasAutomationPeer(this);
    }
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
    DocumentAutomationSnapshot snapshot, DocumentAutomationNode node) : AutomationPeer, IScrollItemProvider,
    IToggleProvider, IValueProvider, ISelectionItemProvider
{
    private IList<AutomationPeer>? children;

    protected override string GetClassNameCore() => node.Role switch
    {
        DocumentAutomationRole.Page => "DocumentPage",
        DocumentAutomationRole.Table => "DocumentTable",
        DocumentAutomationRole.Cell => "DocumentCell",
        DocumentAutomationRole.Region => "DocumentRegion",
        DocumentAutomationRole.Image => "DocumentImage",
        DocumentAutomationRole.Form => "DocumentForm",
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
            DocumentAutomationRole.Form => node.Form!.Type switch
            {
                DocumentFormType.PushButton => AutomationControlType.Button,
                DocumentFormType.CheckBox => AutomationControlType.CheckBox,
                DocumentFormType.RadioButton => AutomationControlType.RadioButton,
                DocumentFormType.ComboBox => AutomationControlType.ComboBox,
                _ => AutomationControlType.Edit,
            },
            _ => AutomationControlType.Group,
        };
    protected override AutomationHeadingLevel GetHeadingLevelCore() => node.HeadingLevel is { } level
        ? AutomationHeadingLevel.None + Math.Clamp(level, 1, 9)
        : AutomationHeadingLevel.None;
    protected override bool IsControlElementCore() => true;
    protected override bool IsContentElementCore() => true;
    protected override bool IsKeyboardFocusableCore() => false;
    protected override bool HasKeyboardFocusCore() => false;
    protected override bool IsEnabledCore() => node.Form?.Enabled ?? true;
    protected override bool IsPasswordCore() => node.Form?.Password ?? false;

    protected override object? GetPatternCore(PatternInterface patternInterface) =>
        (patternInterface, node.Form?.Type) switch
        {
            (PatternInterface.ScrollItem, _) => this,
            (PatternInterface.Toggle, DocumentFormType.CheckBox) => this,
            (PatternInterface.SelectionItem, DocumentFormType.RadioButton) => this,
            (PatternInterface.Value, DocumentFormType.ComboBox or DocumentFormType.Edit) => this,
            _ => base.GetPatternCore(patternInterface),
        };

    public ToggleState ToggleState => node.Form?.Value switch
    {
        1 => ToggleState.On,
        2 => ToggleState.Indeterminate,
        _ => ToggleState.Off,
    };
    public void Toggle() => Change(new { value = ToggleState == ToggleState.On ? 0 : 1 });

    public bool IsSelected => node.Form?.Value == 1;
    public IRawElementProviderSimple? SelectionContainer => null;
    public void Select() => Change(new { value = 1 });
    public void AddToSelection() => Select();
    public void RemoveFromSelection() =>
        throw new InvalidOperationException("라디오 단추는 다른 단추를 골라 해제합니다.");

    public string Value => node.Form?.Text ?? "";
    public bool IsReadOnly => node.Form is not { Editable: true };
    public void SetValue(string value) => Change(new { text = value });

    private void Change(object change)
    {
        if (node.Form is not { Editable: true, Address: { } address } ||
            !canvas.AutomationPages.Any(page => ReferenceEquals(page.Snapshot, snapshot)))
            throw new ElementNotEnabledException();
        canvas.FormChangeRequested?.Invoke(address, change);
    }
    public void ScrollIntoView() => canvas.ScrollAutomationIntoView(snapshot, node);

    protected override bool IsOffscreenCore() => GetBoundingRectangleCore() is not { Width: > 0, Height: > 0 };
    protected override Rect GetBoundingRectangleCore() => canvas.AutomationClientBounds(snapshot, node);

    protected override IList<AutomationPeer> GetChildrenCore() => children ??= node.Children
        .Select(child => (AutomationPeer)new DocumentContentAutomationPeer(canvas, snapshot, child)).ToList();
}
