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
    private const double PictureResizeGripSize = 10;
    private sealed record PictureGrip(Rectangle Element, int X, int Y);
    private sealed record PictureResizeDrag(PictureContext Picture, Rectangle Outline, PictureGrip Grip,
        List<PictureGrip> Grips, uint PointerId, Point Start, Point Origin, double Zoom, uint Limit, PageClick? Click)
    {
        public bool Moving => Grip.X == 0 && Grip.Y == 0;
        public bool Started { get; set; }
    }
    private PictureResizeDrag? pictureResizeDrag;

    private void AddPictureResizeGrips(PictureContext picture, Rectangle outline)
    {
        var grips = new List<PictureGrip>(8);
        if (pictureLimits is { SupportsMove: true })
        {
            outline.IsHitTestVisible = true;
            outline.Fill = new SolidColorBrush(Colors.Transparent);
            AutomationProperties.SetAutomationId(outline, "PictureMoveSurface");
            AutomationProperties.SetName(outline, "그림 이동");
            Listen(new PictureGrip(outline, 0, 0));
        }
        if (picture.Picture.CanResize)
        {
            AddGrip(-1, -1, "PictureResizeTopLeftGrip", "왼쪽 위");
            AddGrip(0, -1, "PictureResizeTopGrip", "위");
            AddGrip(1, -1, "PictureResizeTopRightGrip", "오른쪽 위");
            AddGrip(-1, 0, "PictureResizeLeftGrip", "왼쪽");
            AddGrip(1, 0, "PictureResizeWidthGrip", "오른쪽");
            AddGrip(-1, 1, "PictureResizeBottomLeftGrip", "왼쪽 아래");
            AddGrip(0, 1, "PictureResizeHeightGrip", "아래");
            AddGrip(1, 1, "PictureResizeGrip", "오른쪽 아래");
        }
        PlacePictureGrips(outline, grips);
        PictureObjectOverlay.IsHitTestVisible = outline.IsHitTestVisible || grips.Count > 0;

        void Listen(PictureGrip grip)
        {
            Rectangle element = grip.Element;
            element.Tag = grip;
            element.PointerPressed += (_, args) => BeginPictureResize(picture, outline, grip, grips, args);
            element.PointerMoved += OnPictureResizeMoved;
            element.PointerReleased += OnPictureResizeReleased;
            element.PointerCaptureLost += OnPictureResizeCaptureLost;
            element.PointerCanceled += OnPictureResizeCaptureLost;
        }

        void AddGrip(int x, int y, string id, string direction)
        {
            var element = new Rectangle {
                Width = PictureResizeGripSize, Height = PictureResizeGripSize,
                Fill = new SolidColorBrush(Colors.White), Stroke = outline.Stroke, StrokeThickness = 1.5,
            };
            string name = "그림 크기 조절, " + direction;
            AutomationProperties.SetAutomationId(element, id);
            AutomationProperties.SetName(element, name);
            ToolTipService.SetToolTip(element, name);
            var grip = new PictureGrip(element, x, y);
            grips.Add(grip);
            Listen(grip);
            PictureObjectOverlay.Children.Add(element);
        }
    }

    private void BeginPictureResize(PictureContext picture, Rectangle outline, PictureGrip grip,
        List<PictureGrip> grips, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(PageCanvas);
        if (args.Pointer.PointerDeviceType == PointerDeviceType.Touch || !point.Properties.IsLeftButtonPressed)
            return;
        args.Handled = true;
        if (pictureResizeDrag is not null || HasActiveComposition || PinchOwnsViewport || !DocumentActionsAvailable ||
            !ReferenceEquals(selectedPicture, picture) || !IsCurrentPicture(picture) ||
            pictureLimits is not { MaxDimension: > 0 } limits || !grip.Element.CapturePointer(args.Pointer))
            return;

        SetPictureGripCursor(grip);
        PageClick? click = BeginPageClick(picture.Page, args.GetCurrentPoint(Root).Position, point.Timestamp);
        if (click is not null)
            click.Picture = picture;
        pictureResizeDrag = new PictureResizeDrag(picture, outline, grip, grips, args.Pointer.PointerId, point.Position,
            new(Canvas.GetLeft(outline), Canvas.GetTop(outline)), zoom, (uint)limits.MaxDimension, click);
    }

    private bool PictureDragIsCurrent(PictureResizeDrag drag) =>
        DocumentActionsAvailable && !HasActiveComposition && !PinchOwnsViewport && editorWindowActive &&
        ReferenceEquals(selectedPicture, drag.Picture) && IsCurrentPicture(drag.Picture) && drag.Zoom == zoom;

    private void OnPictureResizeMoved(object sender, PointerRoutedEventArgs args)
    {
        if (pictureResizeDrag is not { } drag || drag.PointerId != args.Pointer.PointerId)
            return;
        args.Handled = true;
        var point = args.GetCurrentPoint(PageCanvas);
        if (!PictureDragIsCurrent(drag) || !point.Properties.IsLeftButtonPressed)
        {
            CancelPictureResize();
            return;
        }
        if (!ContinueTextDrag(args.GetCurrentPoint(Root).Position))
            return;
        PreviewPictureDrag(drag, point.Position);
    }

    private async void OnPictureResizeReleased(object sender, PointerRoutedEventArgs args)
    {
        if (pictureResizeDrag is not { } drag || drag.PointerId != args.Pointer.PointerId)
            return;
        args.Handled = true;
        pictureResizeDrag = null;
        drag.Grip.Element.ReleasePointerCapture(args.Pointer);
        if (!PictureDragIsCurrent(drag) || page is not { } current)
        {
            RestorePictureResizeOutline(drag);
            return;
        }
        if (!drag.Started && !ContinueTextDrag(args.GetCurrentPoint(Root).Position))
        {
            if (drag.Moving && drag.Click?.Previous?.Picture is not null)
                await ShowDoubleClickedObjectPropertiesAsync(drag.Click);
            return;
        }
        Point location = args.GetCurrentPoint(PageCanvas).Position;
        var size = PreviewPictureDrag(drag, location);
        var original = drag.Picture.Picture.Properties;
        PageInfo destination = drag.Picture.Page;
        Point drop = default;
        if ((drag.Moving && !AcceptPageInput(location, out destination, out drop, allowUnmeasured: true)) ||
            (!drag.Moving && size == (original.Width, original.Height)))
        {
            RestorePictureResizeOutline(drag);
            return;
        }

        editorBusy = true;
        RefreshButtons();
        try
        {
            if (drag.Moving)
            {
                double left = drop.X - (drag.Start.X - drag.Origin.X) / drag.Zoom;
                double top = drop.Y - (drag.Start.Y - drag.Origin.Y) / drag.Zoom;
                await MoveSelectedPictureAsync(drag.Picture, current, destination, drop, left, top);
            }
            else
            {
                var placement = original.Placement;
                if (placement is { TreatAsChar: false })
                {
                    int limit = checked((int)drag.Limit);
                    placement = placement with {
                        HorzOffset = PictureResizeGeometry.ResizeOffset(placement.HorzOffset, placement.HorzAlign,
                            drag.Grip.X, (long)size.Width - original.Width, limit),
                        VertOffset = PictureResizeGeometry.ResizeOffset(placement.VertOffset, placement.VertAlign,
                            drag.Grip.Y, (long)size.Height - original.Height, limit),
                    };
                }
                await ApplyPictureSizeAsync(drag.Picture, current, new PictureChange(size.Width, size.Height,
                    placement == original.Placement ? null : placement, null));
            }
        }
        catch (Exception error)
        {
            StatusText.Text = (drag.Moving ? "그림을 옮길 수 없습니다. " : "그림 크기를 변경할 수 없습니다. ") + error.Message;
        }
        finally
        {
            if (ReferenceEquals(selectedPicture, drag.Picture))
                RestorePictureResizeOutline(drag);
            editorBusy = false;
            RefreshButtons();
            RestorePageEditFocus();
        }
    }

    private async Task MoveSelectedPictureAsync(PictureContext picture, PageInfo current,
        PageInfo destination, Point drop, double left, double top)
    {
        var token = CancellationToken.None;
        if (!await EnsurePictureEditSessionAsync(picture, current, token))
            return;
        var (edit, address) = await worker.MovePictureAsync(current.Target, picture.Picture.Address,
            picture.Page.Page, destination.Page, drop.X, drop.Y, left, top, token);
        if (!edit.Outcome.DocumentChanged)
            return;
        await RefreshEditedPageAsync(current, edit);
        if (page is not { PageCount: > 0 } updated || updated.Target != edit.Target)
            return;
        // An inline picture near the end of a page can reflow onto the neighboring page.
        uint dropped = Math.Min(destination.Page, updated.PageCount - 1);
        foreach (uint index in new[] { dropped, Math.Min(dropped + 1, updated.PageCount - 1),
            dropped > 0 ? dropped - 1 : 0 }.Distinct())
        {
            var sheet = updated with { Page = index };
            if (await worker.GetPictureObjectAsync(sheet, address, token) is { } moved)
            {
                SelectPictureObject(new PictureContext(sheet, moved));
                break;
            }
        }
        StatusText.Text = "그림을 옮겼습니다.";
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
        lastPageClick = null;
        drag.Grip.Element.ReleasePointerCaptures();
        RestorePictureResizeOutline(drag);
    }

    private (uint Width, uint Height) PreviewPictureDrag(PictureResizeDrag drag, Point location)
    {
        var original = drag.Picture.Picture.Properties;
        CaretBounds bounds = drag.Picture.Picture.Bounds;
        double width = bounds.Width * drag.Zoom, height = bounds.Height * drag.Zoom;
        double dx = location.X - drag.Start.X, dy = location.Y - drag.Start.Y;
        var size = PictureResizeGeometry.ResizeGrip(original.Width, original.Height, drag.Limit, width, height,
            dx, dy, drag.Grip.X, drag.Grip.Y, independent: IsKeyPressed(VirtualKey.Shift));
        drag.Outline.Width = width * size.Width / original.Width;
        drag.Outline.Height = height * size.Height / original.Height;
        Canvas.SetLeft(drag.Outline, drag.Origin.X + (drag.Moving ? dx : drag.Grip.X < 0 ? width - drag.Outline.Width : 0));
        Canvas.SetTop(drag.Outline, drag.Origin.Y + (drag.Moving ? dy : drag.Grip.Y < 0 ? height - drag.Outline.Height : 0));
        if (!drag.Started)
        {
            drag.Started = true;
            drag.Outline.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 70, 140, 220));
        }
        PlacePictureGrips(drag.Outline, drag.Grips);
        return size;
    }

    private static void RestorePictureResizeOutline(PictureResizeDrag drag)
    {
        CaretBounds bounds = drag.Picture.Picture.Bounds;
        Canvas.SetLeft(drag.Outline, drag.Origin.X);
        Canvas.SetTop(drag.Outline, drag.Origin.Y);
        drag.Outline.Width = bounds.Width * drag.Zoom;
        drag.Outline.Height = bounds.Height * drag.Zoom;
        drag.Outline.Fill = new SolidColorBrush(Colors.Transparent);
        PlacePictureGrips(drag.Outline, drag.Grips);
    }

    private static void PlacePictureGrips(Rectangle outline, List<PictureGrip> grips)
    {
        // Leave the center of small images available for body drags.
        static double Axis(int direction, double size) => direction switch {
            -1 => -PictureResizeGripSize + Math.Min(2, size / 5),
             1 => size - Math.Min(2, size / 5),
             _ => (size - PictureResizeGripSize) / 2,
        };
        foreach (PictureGrip grip in grips)
        {
            Canvas.SetLeft(grip.Element, Canvas.GetLeft(outline) + Axis(grip.X, outline.Width));
            Canvas.SetTop(grip.Element, Canvas.GetTop(outline) + Axis(grip.Y, outline.Height));
        }
    }
}
