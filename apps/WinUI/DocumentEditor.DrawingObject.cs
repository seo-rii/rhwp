using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private const string ShapeSelectedStatus = "도형 선택됨";
    private sealed record ShapeContext(PageInfo Page, NativeDrawingShapeObject Shape, bool BoundsKnown = true);
    private ShapeContext? selectedShape;
    private NativeDrawingShapeAddress? shapeTextOwner;
    private bool InShapeParagraph(TextPosition? position) =>
        position is not null && shapeTextOwner?.IsTextBoxParagraph(position) == true;

    private bool IsCurrentShape(ShapeContext context) => !closing && page is { } active &&
        context.Page.Target == active.Target && context.Page.FontGeneration == active.FontGeneration;

    private void SelectShapeObject(ShapeContext context, bool preservePointer)
    {
        if (!IsCurrentShape(context) || HasActiveComposition)
            return;

        if (!ReferenceEquals(context, selectedShape))
            CancelObjectPropertiesOnSelectionChange();
        ClearPictureObjectSelection();
        DismissDirectEditor(preservePointer);
        selectedShape = context;
        DrawShapeObjectSelection();
        StatusText.Text = ShapeSelectedStatus;
        RefreshDocumentStatusBar(page);
        RestorePageEditFocus();
    }

    private bool IsShapeInterior(NativeDrawingShapeObject shape, Point point) =>
        shape.IsInsideTextArea(point.X, point.Y, 4 / (zoom * PageScroll.ZoomFactor));

    private async Task<bool> EnterShapeTextAsync(ShapeContext context, bool preservePointer = false)
    {
        if (!worker.ShapeTextAvailable || !IsCurrentShape(context) || HasActiveComposition)
            return false;
        var token = CancellationToken.None;
        var address = context.Shape.Address;
        NativeShapeDetails? details = await worker.GetShapeDetailsAsync(context.Page.Target, address, token);
        if (details is not { Editable: true, CanEditText: true } || !IsCurrentShape(context))
            return false;

        await EnsureShapeEditSessionAsync(context, details, token);
        EditResult edit = await worker.EditShapeTextAsync(context.Page.Target, address, token);
        await RefreshEditedPageAsync(context.Page, edit);
        TextPosition focus = edit.Outcome.Selection.Focus;
        if (!address.OwnsText(focus) || page?.Target != edit.Target)
            return false;

        ClearPictureObjectSelection();
        ClearShapeObjectSelection();
        ClearTableObjectSelection();
        ClearTableCellBlock();
        directEditing = true;
        shapeTextOwner = address;
        preferredX = null;
        dragAnchor = preservePointer ? focus : null;
        dragTextUnit = null;
        EmptyInputControl();
        await UpdateDirectGeometryAsync(followCaret: !preservePointer, focus: true);
        return true;
    }

    private async Task EnsureShapeEditSessionAsync(ShapeContext context, NativeShapeDetails details, CancellationToken token)
    {
        if (editorInfo is { Editing: true } active && active.Target == context.Page.Target)
            return;
        // An inline shape's host paragraph need not contain any scalar caret.
        // The subsequent object command uses the exact shape address.
        var start = details.TextStart ?? (await worker.GetPageSetupAsync(context.Page, token)).StartPosition
            ?? throw new InvalidOperationException("도형 편집을 시작할 수 있는 문서 위치가 없습니다.");
        editorInfo = await worker.BeginEditAsync(context.Page.Target, new TextSelection(start, start), token);
    }

    private void DrawShapeObjectSelection()
    {
        if (groupedObjects.Count > 0)
        {
            DrawGroupedObjects();
            return;
        }
        PageInfo? selectedPage = selectedShape?.Page ?? selectedEquation?.Page;
        if (selectedPage is null)
            return;
        if (closing || page is not { } active || selectedPage.Target != active.Target ||
            selectedPage.FontGeneration != active.FontGeneration || continuousPages is not { } layout ||
            !layout.TryGet(selectedPage.Page, out PagePlacement sheet))
        {
            ClearShapeObjectSelection();
            return;
        }

        if (selectedShape is { BoundsKnown: false })
        {
            ShapeObjectOverlay.Children.Clear();
            return;
        }
        CaretBounds bounds = selectedShape?.Shape.Bounds ?? selectedEquation!.Equation.Bounds;
        double width = bounds.Width * zoom;
        double height = bounds.Height * zoom;
        var outline = new Rectangle
        {
            Stroke = (Brush)DirectEditOverlay.Resources["DirectSelectionBrush"], StrokeThickness = 2,
            Width = Math.Max(4, width), Height = Math.Max(4, height),
        };
        Canvas.SetLeft(outline, (sheet.Left + bounds.X) * zoom + (width - outline.Width) / 2);
        Canvas.SetTop(outline, (sheet.Top + bounds.Y) * zoom + (height - outline.Height) / 2);
        ShapeObjectOverlay.Children.Clear();
        ShapeObjectOverlay.Children.Add(outline);
    }

    private void ClearShapeObjectSelection()
    {
        ClearGroupedObjects();
        if (selectedShape is null && selectedEquation is null)
            return;
        selectedShape = null;
        selectedEquation = null;
        CancelObjectPropertiesOnSelectionChange();
        ShapeObjectOverlay.Children.Clear();
        if (StatusText.Text is ShapeSelectedStatus or "수식 선택됨")
            StatusText.Text = "";
        RefreshDocumentStatusBar(page);
    }
}
