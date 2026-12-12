using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private sealed class ChromeSlide(bool open)
    {
        internal bool Open = open;
        internal readonly TranslateTransform Surface = new();
        internal readonly TranslateTransform Document = new();
        internal Storyboard? Animation;
    }

    private readonly ChromeSlide panelSlide = new(false);
    private readonly ChromeSlide toolbarSlide = new(true);

    private void InitializeChromeMotion()
    {
        SidePanelDock.RenderTransform = panelSlide.Surface;
        PageScroll.RenderTransform = panelSlide.Document;
        ToolbarRows.RenderTransform = toolbarSlide.Surface;
        EditorWorkspace.RenderTransform = toolbarSlide.Document;
        var clip = new RectangleGeometry();
        Root.Clip = clip;
        Root.SizeChanged += (_, args) => clip.Rect = new Rect(new Point(), args.NewSize);
    }

    private void SetChromeVisible(ChromeSlide slide, bool open)
    {
        if (slide.Open == open) return;
        bool horizontal = slide == panelSlide;
        FrameworkElement surface = horizontal ? SidePanelDock : ToolbarRows;
        FrameworkElement anchor = horizontal ? PageCanvas : EditorWorkspace;
        bool animate = !closing && Root.IsLoaded && Visibility == Visibility.Visible &&
            Root.ActualWidth > 0 && motionSettings.AnimationsEnabled;
        bool reversing = slide.Animation is not null;
        double position = horizontal ? slide.Surface.X : slide.Surface.Y;
        Point before = animate ? anchor.TransformToVisual(Root).TransformPoint(new Point()) : default;
        slide.Animation?.Stop();
        slide.Animation = null;
        slide.Open = open;
        surface.IsHitTestVisible = open;

        // Keep the outgoing surface drawn over the editor, independently of the space it occupied.
        // The ScrollViewer receives the final viewport once, including in fit-width mode.
        surface.Visibility = open || animate ? Visibility.Visible : Visibility.Collapsed;
        if (horizontal)
            LayoutSidePanel(sidePanelResizing ? SidePanelDock.Width : preferences.SidePanelWidth);
        else
            Grid.SetRow(ToolbarRows, open ? 1 : 2);
        if (!animate)
        {
            FinishChromeSlide(slide);
            return;
        }

        Root.UpdateLayout();
        Point after = anchor.TransformToVisual(Root).TransformPoint(new Point());
        double hidden = horizontal ? surface.ActualWidth : -surface.ActualHeight;
        if (Math.Abs(hidden) < 1)
        {
            FinishChromeSlide(slide);
            return;
        }
        var storyboard = new Storyboard();
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        string axis = horizontal ? nameof(TranslateTransform.X) : nameof(TranslateTransform.Y);
        void Move(TranslateTransform target, double from, double to)
        {
            var move = new DoubleAnimation
            {
                From = from, To = to, Duration = TimeSpan.FromMilliseconds(180), EasingFunction = easing,
            };
            Storyboard.SetTarget(move, target);
            Storyboard.SetTargetProperty(move, axis);
            storyboard.Children.Add(move);
        }
        Move(slide.Surface, reversing ? position : open ? hidden : 0, open ? 0 : hidden);
        double distance = horizontal ? before.X - after.X : before.Y - after.Y;
        if (Math.Abs(distance) >= .25) Move(slide.Document, distance, 0);
        slide.Animation = storyboard;
        storyboard.Completed += (_, _) =>
        {
            if (slide.Animation == storyboard) FinishChromeSlide(slide);
        };
        storyboard.Begin();
    }

    private void FinishChromeSlide(ChromeSlide slide)
    {
        bool horizontal = slide == panelSlide;
        FrameworkElement surface = horizontal ? SidePanelDock : ToolbarRows;
        surface.Visibility = slide.Open ? Visibility.Visible : Visibility.Collapsed;
        var animation = slide.Animation;
        slide.Animation = null;
        animation?.Stop();
        if (horizontal && !slide.Open)
        {
            LocalAgentChatPane.Visibility = ObjectPropertiesPane.Visibility = Visibility.Collapsed;
            if (objectPropertiesPane is null) ObjectPropertiesFields.Content = null;
        }
    }
}
