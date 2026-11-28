using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private const double PictureResizeGripSize = 12;
    private enum PictureResizeAxis { Width, Height, Corner }
    private sealed record PictureResizeGrip(Rectangle Element, PictureResizeAxis Axis);
    private sealed record PictureResizeDrag(PictureContext Picture, Rectangle Outline, PictureResizeGrip Grip,
        PictureResizeGrip[] Grips,
        uint PointerId, Point Start, double Zoom, uint Limit);
    private PictureResizeDrag? pictureResizeDrag;

    private void AddPictureResizeGrips(PictureContext picture, Rectangle outline)
    {
        var grips = new[]
        {
            CreateGrip(PictureResizeAxis.Width, "PictureResizeWidthGrip", "그림 너비 조절"),
            CreateGrip(PictureResizeAxis.Height, "PictureResizeHeightGrip", "그림 높이 조절"),
            CreateGrip(PictureResizeAxis.Corner, "PictureResizeGrip", "그림 크기 조절"),
        };
        PlacePictureGrips(outline, grips);
        foreach (PictureResizeGrip grip in grips)
        {
            Rectangle element = grip.Element;
            element.PointerPressed += (_, args) => BeginPictureResize(picture, outline, grip, grips, args);
            element.PointerMoved += OnPictureResizeMoved;
            element.PointerReleased += OnPictureResizeReleased;
            element.PointerCaptureLost += OnPictureResizeCaptureLost;
            element.PointerCanceled += OnPictureResizeCaptureLost;
            PictureObjectOverlay.Children.Add(element);
        }
        PictureObjectOverlay.IsHitTestVisible = true;

        PictureResizeGrip CreateGrip(PictureResizeAxis axis, string id, string name)
        {
            var element = new Rectangle
            {
                Width = PictureResizeGripSize,
                Height = PictureResizeGripSize,
                Fill = new SolidColorBrush(Colors.White),
                Stroke = outline.Stroke,
                StrokeThickness = 2,
            };
            AutomationProperties.SetAutomationId(element, id);
            AutomationProperties.SetName(element, name);
            ToolTipService.SetToolTip(element, name);
            return new PictureResizeGrip(element, axis);
        }
    }

    private void BeginPictureResize(PictureContext picture, Rectangle outline, PictureResizeGrip grip,
        PictureResizeGrip[] grips, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse ||
            !args.GetCurrentPoint(PageCanvas).Properties.IsLeftButtonPressed)
            return;
        args.Handled = true;
        if (pictureResizeDrag is not null || HasActiveComposition || !DocumentActionsAvailable ||
            !ReferenceEquals(selectedPicture, picture) || !IsCurrentPicture(picture) ||
            pictureLimits is not { MaxDimension: > 0 } limits || !grip.Element.CapturePointer(args.Pointer))
            return;

        pictureResizeDrag = new PictureResizeDrag(picture, outline, grip, grips, args.Pointer.PointerId,
            args.GetCurrentPoint(PageCanvas).Position, zoom, (uint)limits.MaxDimension);
    }

    private void OnPictureResizeMoved(object sender, PointerRoutedEventArgs args)
    {
        if (pictureResizeDrag is not { } drag || drag.PointerId != args.Pointer.PointerId)
            return;
        args.Handled = true;
        if (!ReferenceEquals(selectedPicture, drag.Picture) || !IsCurrentPicture(drag.Picture) || drag.Zoom != zoom ||
            !args.GetCurrentPoint(PageCanvas).Properties.IsLeftButtonPressed)
        {
            CancelPictureResize();
            return;
        }
        PreviewPictureResize(drag, args.GetCurrentPoint(PageCanvas).Position);
    }

    private async void OnPictureResizeReleased(object sender, PointerRoutedEventArgs args)
    {
        if (pictureResizeDrag is not { } drag || drag.PointerId != args.Pointer.PointerId)
            return;
        args.Handled = true;
        pictureResizeDrag = null;
        drag.Grip.Element.ReleasePointerCapture(args.Pointer);

        PictureContext picture = drag.Picture;
        NativePictureProperties original = picture.Picture.Properties;
        if (!ReferenceEquals(selectedPicture, picture) || !IsCurrentPicture(picture) ||
            drag.Zoom != zoom || !DocumentActionsAvailable || page is not { } current)
        {
            RestorePictureResizeOutline(drag);
            return;
        }

        var size = PreviewPictureResize(drag, args.GetCurrentPoint(PageCanvas).Position);
        if (size == (original.Width, original.Height))
        {
            RestorePictureResizeOutline(drag);
            return;
        }

        editorBusy = true;
        RefreshButtons();
        try
        {
            await ApplyPictureSizeAsync(picture, current, new PictureChange(size.Width, size.Height, null, null));
        }
        catch (Exception error)
        {
            StatusText.Text = "그림 크기를 변경할 수 없습니다. " + error.Message;
        }
        finally
        {
            if (ReferenceEquals(selectedPicture, picture))
                RestorePictureResizeOutline(drag);
            editorBusy = false;
            RefreshButtons();
            RestorePageEditFocus();
        }
    }

    private void OnPictureResizeCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (pictureResizeDrag?.PointerId == args.Pointer.PointerId)
            CancelPictureResize();
    }

    private void CancelPictureResize()
    {
        if (pictureResizeDrag is not { } drag)
            return;
        pictureResizeDrag = null;
        drag.Grip.Element.ReleasePointerCaptures();
        RestorePictureResizeOutline(drag);
    }

    private (uint Width, uint Height) PreviewPictureResize(PictureResizeDrag drag, Point location)
    {
        CaretBounds bounds = drag.Picture.Picture.Bounds;
        NativePictureProperties original = drag.Picture.Picture.Properties;
        double width = bounds.Width * drag.Zoom;
        double height = bounds.Height * drag.Zoom;
        bool resizeWidth = drag.Grip.Axis != PictureResizeAxis.Height;
        bool resizeHeight = drag.Grip.Axis != PictureResizeAxis.Width;
        var resized = PictureResizeGeometry.Resize(original.Width, original.Height, drag.Limit, width, height,
            resizeWidth ? location.X - drag.Start.X : 0, resizeHeight ? location.Y - drag.Start.Y : 0,
            keepAspect: drag.Grip.Axis == PictureResizeAxis.Corner && !IsKeyPressed(VirtualKey.Shift));
        var size = (Width: resizeWidth ? resized.Width : original.Width,
            Height: resizeHeight ? resized.Height : original.Height);
        drag.Outline.Width = width * size.Width / original.Width;
        drag.Outline.Height = height * size.Height / original.Height;
        PlacePictureGrips(drag.Outline, drag.Grips);
        return size;
    }

    private static void RestorePictureResizeOutline(PictureResizeDrag drag)
    {
        CaretBounds bounds = drag.Picture.Picture.Bounds;
        drag.Outline.Width = bounds.Width * drag.Zoom;
        drag.Outline.Height = bounds.Height * drag.Zoom;
        PlacePictureGrips(drag.Outline, drag.Grips);
    }

    private static void PlacePictureGrips(Rectangle outline, PictureResizeGrip[] grips)
    {
        double left = Canvas.GetLeft(outline) - PictureResizeGripSize / 2;
        double top = Canvas.GetTop(outline) - PictureResizeGripSize / 2;
        // Keep the edge grips out of the corner grip's hit area for small pictures.
        double edgeX = Math.Min(outline.Width / 2, outline.Width - PictureResizeGripSize);
        double edgeY = Math.Min(outline.Height / 2, outline.Height - PictureResizeGripSize);
        foreach (PictureResizeGrip grip in grips)
        {
            Canvas.SetLeft(grip.Element, left + (grip.Axis == PictureResizeAxis.Height ? edgeX : outline.Width));
            Canvas.SetTop(grip.Element, top + (grip.Axis == PictureResizeAxis.Width ? edgeY : outline.Height));
        }
    }
}
