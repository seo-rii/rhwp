using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Windows.Foundation;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private const int DoubleClickWidthMetric = 36;
    private const int DoubleClickHeightMetric = 37;
    private const int DragWidthMetric = 68;
    private const int DragHeightMetric = 69;

    private sealed record PageClick(DocumentTarget Target, uint Page, PointerDeviceType Device, ulong Timestamp,
        Point Origin, PageClick? Previous, Point? PageLocation)
    {
        public int Count { get; } = (Previous?.Count ?? 0) + 1;
        public TableContext? Table { get; set; }
        public PictureContext? Picture { get; set; }
        public EquationContext? Equation { get; set; }
        public ShapeContext? Shape { get; set; }
        public TextPosition? TextHit { get; set; }

        public NativeTextUnit? TextUnit
        {
            get
            {
                if (TextHit is not { } hit || Previous?.TextHit is not { } previous ||
                    !SharesTextLeaf(hit, previous))
                    return null;

                return Previous.Previous?.TextHit is { } first && SharesTextLeaf(hit, first)
                    ? NativeTextUnit.Sentence : NativeTextUnit.Word;
            }
        }
    }

    private PageClick? lastPageClick;
    private Point mouseDownPosition;
    private Size mouseDragTolerance;
    private bool textDragStarted;

    private PageClick? BeginPageClick(PageInfo page, Point position, ulong timestamp, Point? pageLocation = null)
    {
        double scale = Root.XamlRoot?.RasterizationScale ?? 1;
        uint dpi = (uint)Math.Round(96 * scale);
        mouseDownPosition = position;
        mouseDragTolerance = GetMouseTolerance(DragWidthMetric, DragHeightMetric, dpi, scale);
        textDragStarted = false;
        return RegisterPageClick(page, PointerDeviceType.Mouse, position, timestamp, pageLocation);
    }

    private PageClick? RegisterPageClick(PageInfo page, PointerDeviceType device, Point position, ulong timestamp, Point? pageLocation)
    {

        if (IsKeyPressed(VirtualKey.Control) || IsKeyPressed(VirtualKey.Shift) || IsKeyPressed(VirtualKey.Menu))
        {
            lastPageClick = null;
            return null;
        }

        PageClick? previous = null;
        double scale = Root.XamlRoot?.RasterizationScale ?? 1;
        uint dpi = (uint)Math.Round(96 * scale);
        Size tolerance = GetMouseTolerance(DoubleClickWidthMetric, DoubleClickHeightMetric, dpi, scale);
        if (device == PointerDeviceType.Touch)
            tolerance = new Size(Math.Max(tolerance.Width, 12), Math.Max(tolerance.Height, 12));
        if (lastPageClick is { Count: < 3 } last && last.Device == device &&
            last.Target == page.Target && last.Page == page.Page &&
            timestamp >= last.Timestamp && timestamp - last.Timestamp <= 1000UL * GetDoubleClickTime() &&
            WithinMouseTolerance(last.Origin, position, tolerance))
            previous = last;

        return lastPageClick = new PageClick(page.Target, page.Page, device, timestamp, previous?.Origin ?? position, previous, pageLocation);
    }

    private async Task ShowDoubleClickedObjectPropertiesAsync(PageClick click)
    {
        // Property commands settle the direct-input queue themselves. Wait for the
        // queued hit tests here so a command never waits on its own queue entry.
        await pendingDirectEdits;
        if (!ReferenceEquals(lastPageClick, click) || !DocumentActionsAvailable)
            return;

        if (click is { Device: PointerDeviceType.Mouse, Table: { } table, Previous.Table: { } previousTable } &&
            IsSelectedTable(table) && IsSelectedTable(previousTable))
        {
            lastPageClick = null;
            await ShowTableObjectDialogAsync(table, resize: false);
        }
        else if (click is { Device: PointerDeviceType.Mouse, Shape: { } shape, Previous.Shape: { } previousShape } &&
            worker.ShapePropertiesAvailable && ReferenceEquals(selectedShape, shape) && IsCurrentShape(previousShape) &&
            shape.Shape.Address.Matches(previousShape.Shape.Address))
        {
            lastPageClick = null;
            await ShowShapePropertiesAsync(shape);
        }
        else if (click is { Equation: { } equation, Previous.Equation: { } previousEquation } &&
            equation.Equation.Address == previousEquation.Equation.Address && ReferenceEquals(equation, selectedEquation))
        {
            lastPageClick = null;
            await EditSelectedEquationAsync(equation);
        }
        else if (click is { Device: PointerDeviceType.Mouse, Picture: { } picture, Previous.Picture: { } previousPicture } &&
            ReferenceEquals(selectedPicture, picture) && IsCurrentPicture(previousPicture) &&
            picture.Picture.Address.Matches(previousPicture.Picture.Address))
        {
            lastPageClick = null;
            await ShowPicturePropertiesAsync(picture);
        }
        else if (click is { Count: 2, PageLocation: { } point, Equation: null, Shape: null, Table: null, Picture: null } &&
            shapeTextOwner is null && headerFooterEditAvailable &&
            page is { } current && current.Target == click.Target && current.Page == click.Page)
        {
            if (storyTextAvailable)
                await EnqueueDirectEdit(() => EnterDoubleClickedStoryAsync(current, point, click));
            else
                await BeginPageAreaEditAsync(point.Y < current.Height / 2 ? PageEditArea.Header : PageEditArea.Footer, click);
        }
    }

    private bool ContinueTextDrag(Point position)
    {
        if (!textDragStarted && !WithinMouseTolerance(mouseDownPosition, position, mouseDragTolerance))
        {
            textDragStarted = true;
            lastPageClick = null;
        }
        return textDragStarted;
    }

    private static Size GetMouseTolerance(int width, int height, uint dpi, double scale) =>
        new(Math.Max(1, GetSystemMetricsForDpi(width, dpi)) / (2 * scale),
            Math.Max(1, GetSystemMetricsForDpi(height, dpi)) / (2 * scale));

    private static bool WithinMouseTolerance(Point origin, Point position, Size tolerance) =>
        Math.Abs(position.X - origin.X) <= tolerance.Width && Math.Abs(position.Y - origin.Y) <= tolerance.Height;

    private static int CompareInTextContainer(TextPosition left, TextPosition right)
    {
        uint leftParagraph = left.CellPath.Length > 0 ? left.CellPath[^1].Paragraph : left.Paragraph;
        uint rightParagraph = right.CellPath.Length > 0 ? right.CellPath[^1].Paragraph : right.Paragraph;
        int order = leftParagraph.CompareTo(rightParagraph);
        if (order != 0) return order;
        order = left.ScalarOffset.CompareTo(right.ScalarOffset);
        return order != 0 ? order : left.InlineAffinity.CompareTo(right.InlineAffinity);
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);
}
