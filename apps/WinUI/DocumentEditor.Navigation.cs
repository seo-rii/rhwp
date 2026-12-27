using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI.ViewManagement;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private readonly UISettings motionSettings = new();
    private ViewportOffset? pendingKeyboardOffset;
    private bool directViewportManipulation;
    private readonly Canvas selectionMarks = new();
    private Rectangle? navigationCaret;
    private uint? navigationCaretPage;
    private Storyboard? caretMotion;
    private ViewportOffset CurrentViewportOffset => new(PageScroll.HorizontalOffset, PageScroll.VerticalOffset);
    private bool CanAnimateNavigation => preferences.SmoothKeyboardNavigation && motionSettings.AnimationsEnabled &&
        editorWindowActive && !HasActiveComposition && !directViewportManipulation && !PinchOwnsViewport;

    private void InitializeViewportNavigation()
    {
        PageScroll.DirectManipulationStarted += (_, _) =>
        {
            directViewportManipulation = true;
            InvalidateKeyboardViewport();
        };
        PageScroll.DirectManipulationCompleted += (_, _) => directViewportManipulation = false;
        PageScroll.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((_, _) => InvalidateKeyboardViewport()), handledEventsToo: true);
        PageScroll.AddHandler(UIElement.PointerWheelChangedEvent,
            new PointerEventHandler((_, _) => InvalidateKeyboardViewport()), handledEventsToo: true);
    }

    private void InvalidateKeyboardViewport()
    {
        pendingKeyboardOffset = null;
        StopCaretMotion();
        viewportCaretVersion++;
    }

    private void CancelKeyboardNavigation()
    {
        bool wasAnimating = pendingKeyboardOffset is not null;
        InvalidateKeyboardViewport();
        if (wasAnimating && !directViewportManipulation && !PinchOwnsViewport)
        {
            ViewportOffset current = CurrentViewportOffset;
            PageScroll.ChangeView(current.Left, current.Top, null, disableAnimation: true);
        }
    }

    private void StopCaretMotion()
    {
        caretMotion?.Stop();
        caretMotion = null;
    }

    private void HideNavigationCaret()
    {
        StopCaretMotion();
        if (navigationCaret is not null)
            navigationCaret.Visibility = Visibility.Collapsed;
        navigationCaretPage = null;
    }

    private void PositionNavigationCaret(uint pageIndex, double left, double top, double height, bool keyboard)
    {
        if (navigationCaret is null)
        {
            navigationCaret = new Rectangle { Fill = (Brush)DirectEditOverlay.Resources["DirectCaretBrush"],
                RenderTransform = new TranslateTransform(), IsHitTestVisible = false };
            DirectEditOverlay.Children.Add(navigationCaret);
        }

        double oldLeft = Canvas.GetLeft(navigationCaret);
        double oldTop = Canvas.GetTop(navigationCaret);
        var transform = (TranslateTransform)navigationCaret.RenderTransform;
        bool samePage = navigationCaretPage == pageIndex;
        navigationCaretPage = pageIndex;
        navigationCaret.Visibility = Visibility.Visible;
        bool contrast = accessibilitySettings.HighContrast;
        navigationCaret.Width = (contrast ? 4 : 1.5) / pinchZoom.Scale;
        navigationCaret.Fill = contrast ? new SolidColorBrush(Microsoft.UI.Colors.Black)
            : (Brush)DirectEditOverlay.Resources["DirectCaretBrush"];
        navigationCaret.Stroke = contrast ? new SolidColorBrush(Microsoft.UI.Colors.White) : null;
        navigationCaret.StrokeThickness = contrast ? 1 / pinchZoom.Scale : 0;
        navigationCaret.Height = height;
        if (samePage && oldLeft == left && oldTop == top)
            return;

        double dx = oldLeft - left + transform.X;
        double dy = oldTop - top + transform.Y;
        StopCaretMotion();
        Canvas.SetLeft(navigationCaret, left);
        Canvas.SetTop(navigationCaret, top);
        if (!samePage || !keyboard || !CanAnimateNavigation ||
            Math.Abs(dx) * pinchZoom.Scale > PageScroll.ViewportWidth ||
            Math.Abs(dy) * pinchZoom.Scale > PageScroll.ViewportHeight)
            return;

        caretMotion = new Storyboard();
        AddMotion(nameof(TranslateTransform.X), dx);
        AddMotion(nameof(TranslateTransform.Y), dy);
        caretMotion.Begin();

        void AddMotion(string axis, double from)
        {
            var motion = new DoubleAnimation { From = from, To = 0, Duration = TimeSpan.FromMilliseconds(90),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            Storyboard.SetTarget(motion, transform);
            Storyboard.SetTargetProperty(motion, axis);
            caretMotion!.Children.Add(motion);
        }
    }

    private void NavigateViewport(ViewportOffset target, bool keyboard, bool fromOwnedWindow = false)
    {
        if ((!editorWindowActive && !fromOwnedWindow) || directViewportManipulation || PinchOwnsViewport || suspendedView is not null)
            return;

        target = target.Clamp(PageScroll.ScrollableWidth, PageScroll.ScrollableHeight);
        if (pendingKeyboardOffset is { } pending && pending.IsNear(target))
            return;
        if (pendingKeyboardOffset is null && CurrentViewportOffset.IsNear(target))
            return;

        bool animate = keyboard && CanAnimateNavigation;
        pendingKeyboardOffset = animate ? target : null;
        if (!PageScroll.ChangeView(target.Left, target.Top, null, disableAnimation: !animate))
            pendingKeyboardOffset = null;
    }

    private bool TryScrollDocumentKey(VirtualKey key, bool editingText)
    {
        if (page is null || !editorWindowActive || HasActiveComposition || directViewportManipulation ||
            PinchOwnsViewport || IsKeyPressed(VirtualKey.Menu) || IsKeyPressed(VirtualKey.Control) ||
            IsKeyPressed(VirtualKey.Shift))
            return false;

        ViewportOffset origin = pendingKeyboardOffset ?? CurrentViewportOffset;
        double step = Math.Max(1, PageScroll.ViewportHeight - Math.Min(48, PageScroll.ViewportHeight * 0.1));
        ViewportOffset? target = key switch
        {
            VirtualKey.PageUp => origin with { Top = origin.Top - step },
            VirtualKey.PageDown => origin with { Top = origin.Top + step },
            VirtualKey.Up when !editingText => origin with { Top = origin.Top - 48 },
            VirtualKey.Down when !editingText => origin with { Top = origin.Top + 48 },
            VirtualKey.Left when !editingText => origin with { Left = origin.Left - 48 },
            VirtualKey.Right when !editingText => origin with { Left = origin.Left + 48 },
            VirtualKey.Home when !editingText => origin with { Top = 0 },
            VirtualKey.End when !editingText => origin with { Top = PageScroll.ScrollableHeight },
            _ => null,
        };
        if (target is not { } next)
            return false;
        // A queued caret lookup from before Page Down must not pull the view back.
        viewportCaretVersion++;
        NavigateViewport(next, keyboard: true);
        return true;
    }
}
