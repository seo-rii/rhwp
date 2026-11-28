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

public sealed partial class MainWindow
{
    private const double PictureResizeGripSize = 12;
    private sealed record PictureResizeDrag(PictureContext Picture, Rectangle Outline, Rectangle Grip,
        uint PointerId, Point Start, double Zoom, uint Limit);
    private PictureResizeDrag? pictureResizeDrag;

    private void AddPictureResizeGrip(PictureContext picture, Rectangle outline)
    {
        var grip = new Rectangle
        {
            Width = PictureResizeGripSize,
            Height = PictureResizeGripSize,
            Fill = new SolidColorBrush(Colors.White),
            Stroke = outline.Stroke,
            StrokeThickness = 2,
        };
        AutomationProperties.SetAutomationId(grip, "PictureResizeGrip");
        AutomationProperties.SetName(grip, "그림 크기 조절");
        ToolTipService.SetToolTip(grip, "그림 크기 조절");
        grip.PointerPressed += (_, args) => BeginPictureResize(picture, outline, grip, args);
        grip.PointerMoved += OnPictureResizeMoved;
        grip.PointerReleased += OnPictureResizeReleased;
        grip.PointerCaptureLost += OnPictureResizeCaptureLost;
        grip.PointerCanceled += OnPictureResizeCaptureLost;
        PlacePictureGrip(outline, grip);
        PictureObjectOverlay.Children.Add(grip);
        PictureObjectOverlay.IsHitTestVisible = true;
    }

    private void BeginPictureResize(PictureContext picture, Rectangle outline, Rectangle grip,
        PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse ||
            !args.GetCurrentPoint(PageCanvas).Properties.IsLeftButtonPressed)
            return;
        args.Handled = true;
        if (pictureResizeDrag is not null || HasActiveComposition || !DocumentActionsAvailable ||
            !ReferenceEquals(selectedPicture, picture) || !IsCurrentPicture(picture) ||
            pictureLimits is not { MaxDimension: > 0 } limits || !grip.CapturePointer(args.Pointer))
            return;

        pictureResizeDrag = new PictureResizeDrag(picture, outline, grip, args.Pointer.PointerId,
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
        drag.Grip.ReleasePointerCapture(args.Pointer);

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
            await ApplyPictureSizeAsync(picture, current, size);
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
        drag.Grip.ReleasePointerCaptures();
        RestorePictureResizeOutline(drag);
    }

    private (uint Width, uint Height) PreviewPictureResize(PictureResizeDrag drag, Point location)
    {
        CaretBounds bounds = drag.Picture.Picture.Bounds;
        NativePictureProperties original = drag.Picture.Picture.Properties;
        double width = bounds.Width * drag.Zoom;
        double height = bounds.Height * drag.Zoom;
        var size = PictureResizeGeometry.Resize(original.Width, original.Height, drag.Limit, width, height,
            location.X - drag.Start.X, location.Y - drag.Start.Y, keepAspect: !KeyDown(VirtualKey.Shift));
        drag.Outline.Width = width * size.Width / original.Width;
        drag.Outline.Height = height * size.Height / original.Height;
        PlacePictureGrip(drag.Outline, drag.Grip);
        return size;
    }

    private static void RestorePictureResizeOutline(PictureResizeDrag drag)
    {
        CaretBounds bounds = drag.Picture.Picture.Bounds;
        drag.Outline.Width = bounds.Width * drag.Zoom;
        drag.Outline.Height = bounds.Height * drag.Zoom;
        PlacePictureGrip(drag.Outline, drag.Grip);
    }

    private static void PlacePictureGrip(Rectangle outline, Rectangle grip)
    {
        Canvas.SetLeft(grip, Canvas.GetLeft(outline) + outline.Width - PictureResizeGripSize / 2);
        Canvas.SetTop(grip, Canvas.GetTop(outline) + outline.Height - PictureResizeGripSize / 2);
    }
}
