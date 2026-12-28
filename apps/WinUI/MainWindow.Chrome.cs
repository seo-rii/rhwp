using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Rhwp.WinUI;

public sealed partial class MainWindow
{
    private readonly Grid header = new();
    private readonly Grid menuRow = new();
    private readonly Border standaloneMenuSlot = new();
    private readonly Border menuHost = new();
    private readonly ScrollViewer menuScroller = new()
    {
        HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalAlignment = VerticalAlignment.Center, IsTabStop = false,
    };
    private readonly Border menuDragRegion = new() { MinWidth = 48 };
    private readonly Border tabDragRegion = new() { MinWidth = 48 };
    private bool? tabsBesideMenu;
    private UIElement? currentDragRegion;
    private OverlappedPresenterState? captionWindowState;

    private UIElement CreateHeader()
    {
        var transparent = new SolidColorBrush(Colors.Transparent);
        header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        menuRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        menuRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        menuRow.MinHeight = 36;
        menuScroller.Content = menuHost;
        menuRow.Children.Add(standaloneMenuSlot);
        menuDragRegion.Background = transparent;
        Grid.SetColumn(menuDragRegion, 1);
        menuRow.Children.Add(menuDragRegion);
        tabDragRegion.Background = transparent;
        AutomationProperties.SetAutomationId(tabDragRegion, "TitleBarTabDragRegion");
        AutomationProperties.SetAutomationId(menuDragRegion, "TitleBarMenuDragRegion");
        tabs.TabStripFooter = tabDragRegion;
        tabs.Background = transparent;
        AutomationProperties.SetName(tabs, "문서 탭");
        AutomationProperties.SetAutomationId(tabs, "DocumentTabs");
        header.Children.Add(menuRow);
        header.Children.Add(tabs);
        header.SizeChanged += (_, _) => UpdateHeaderLayout();
        menuHost.SizeChanged += (_, _) => UpdateHeaderLayout();
        menuDragRegion.Loaded += (_, _) => UpdateDragRegion();
        tabDragRegion.Loaded += (_, _) => UpdateDragRegion();
        header.Loaded += (_, _) =>
        {
            if (extendsTitleBar && header.XamlRoot is { } root)
                root.Changed += OnHeaderRootChanged;
            UpdateHeaderLayout();
        };
        var chrome = new UserControl
        {
            Content = header, IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(chrome, "EditorTitleBar");
        AutomationProperties.SetName(chrome, "제목 표시줄");
        return chrome;
    }

    private void UpdateHeaderLayout()
    {
        double scale = header.XamlRoot?.RasterizationScale ?? 1;
        bool captionVisible = extendsTitleBar && AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen;
        var insets = captionVisible
            ? new Thickness(AppWindow.TitleBar.LeftInset / scale, 0, AppWindow.TitleBar.RightInset / scale, 0)
            : new Thickness(0);
        double usable = Math.Max(0, header.ActualWidth - insets.Left - insets.Right);
        // Let WinUI scroll the tab list. If even one tab, the add button and the window
        // drag surface cannot fit beside the menu, give the tabs their own row.
        const double minimumTabStrip = 200;
        bool inline = app.Preferences.TabPlacement == DocumentTabPlacement.BesideMenu &&
            tabs.Visibility == Visibility.Visible && (header.ActualWidth == 0 ||
            usable >= menuHost.DesiredSize.Width + minimumTabStrip);
        if (header.ActualWidth > 0)
            menuScroller.MaxWidth = Math.Max(0, usable - menuDragRegion.MinWidth);
        menuRow.Margin = insets;
        tabs.Margin = inline ? insets : new Thickness(0);
        if (tabsBesideMenu != inline)
        {
            // The TabView keeps the same parent, selection and native tear-out subscriptions.
            tabsBesideMenu = inline;
            if (inline)
            {
                standaloneMenuSlot.Child = null;
                tabs.TabStripHeader = menuScroller;
            }
            else
            {
                tabs.TabStripHeader = null;
                standaloneMenuSlot.Child = menuScroller;
            }
            menuRow.Visibility = inline ? Visibility.Collapsed : Visibility.Visible;
            tabDragRegion.Visibility = inline ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetRow(tabs, inline ? 0 : 1);
            tabs.MinHeight = inline ? 36 : 32;
        }
        UpdateDragRegion();
    }

    private void UpdateDragRegion()
    {
        Border region = tabsBesideMenu == true ? tabDragRegion : menuDragRegion;
        if (extendsTitleBar && region.IsLoaded && currentDragRegion != region)
        {
            SetTitleBar(region);
            currentDragRegion = region;
        }
    }

    private void OnHeaderRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateHeaderLayout();

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        var windowState = (sender.Presenter as OverlappedPresenter)?.State;
        if (args.DidPresenterChange || (args.DidSizeChange && windowState != captionWindowState))
        {
            captionWindowState = windowState;
            RefreshCaptionTheme();
        }
        if (args.DidPresenterChange)
            currentDragRegion = null;
        if (args.DidPresenterChange || args.DidSizeChange)
            UpdateHeaderLayout();
    }

    private void OnHeaderThemeChanged(FrameworkElement sender, object args) => RefreshCaptionTheme();

    private void RefreshCaptionTheme()
    {
        // Windows draws minimize, maximize/restore, close and their pointer states.
        // Its legacy default follows a different theme from an explicitly themed XAML root.
        AppWindowTitleBar caption = AppWindow.TitleBar;
        bool dark = header.ActualTheme == ElementTheme.Dark;
        caption.PreferredTheme = dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        caption.ButtonBackgroundColor = Colors.Transparent;
        caption.ButtonInactiveBackgroundColor = Colors.Transparent;
        if (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast)
        {
            caption.ButtonHoverBackgroundColor = null;
            caption.ButtonPressedBackgroundColor = null;
        }
        else
        {
            var tint = dark ? Colors.White : Colors.Black;
            tint.A = dark ? (byte)24 : (byte)15;
            caption.ButtonHoverBackgroundColor = tint;
            tint.A = dark ? (byte)15 : (byte)9;
            caption.ButtonPressedBackgroundColor = tint;
        }
    }
}
