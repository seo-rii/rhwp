using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace Rhwp.WinUI;

public sealed partial class MainWindow
{
    private void InitializeWindowChrome()
    {
        // The opaque editor background covers the window backdrop below the header.
        if (HeaderAcrylicBackdrop.TryApplyTo(this))
            HeaderFallback.Visibility = Visibility.Collapsed;

        if (!AppWindowTitleBar.IsCustomizationSupported())
            return;

        MenuBarFallback.Child = null;
        MenuBarFallback.Visibility = Visibility.Collapsed;
        EditorTitleBar.Content = TitleBarLeadingContent;
        EditorTitleBar.Visibility = Visibility.Visible;

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(EditorTitleBar);
        AppWindowTitleBar caption = AppWindow.TitleBar;
        caption.ButtonBackgroundColor = Colors.Transparent;
        caption.ButtonInactiveBackgroundColor = Colors.Transparent;
    }
}
