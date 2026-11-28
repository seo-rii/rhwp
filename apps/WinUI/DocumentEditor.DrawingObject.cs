using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private const string ShapeSelectedStatus = "도형 선택됨";
    private sealed record ShapeContext(PageInfo Page, NativeDrawingShapeObject Shape);
    private ShapeContext? selectedShape;

    private bool IsCurrentShape(ShapeContext context) => !closing && page is { } active &&
        context.Page.Target == active.Target && context.Page.FontGeneration == active.FontGeneration;

    private void SelectShapeObject(ShapeContext context, bool preservePointer)
    {
        if (!IsCurrentShape(context) || HasActiveComposition)
            return;

        ClearPictureObjectSelection();
        DismissDirectEditor(preservePointer);
        selectedShape = context;
        DrawShapeObjectSelection();
        StatusText.Text = ShapeSelectedStatus;
        RefreshDocumentStatusBar(page);
        RestorePageEditFocus();
    }

    private void DrawShapeObjectSelection()
    {
        if (selectedShape is not { } current)
            return;
        if (!IsCurrentShape(current) || continuousPages is not { } layout ||
            !layout.TryGet(current.Page.Page, out PagePlacement sheet))
        {
            ClearShapeObjectSelection();
            return;
        }

        CaretBounds bounds = current.Shape.Bounds;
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
        if (selectedShape is null)
            return;
        selectedShape = null;
        ShapeObjectOverlay.Children.Clear();
        if (StatusText.Text == ShapeSelectedStatus)
            StatusText.Text = "";
        RefreshDocumentStatusBar(page);
    }
}
