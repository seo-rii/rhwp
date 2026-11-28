using Microsoft.UI.Xaml;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    internal UIElement? ConfigureWindowChrome(bool extendsTitleBar, bool hasBackdrop)
    {
        HeaderFallback.Visibility = hasBackdrop ? Visibility.Collapsed : Visibility.Visible;

        if (!extendsTitleBar)
        {
            EditorTitleBar.Content = null;
            EditorTitleBar.Visibility = Visibility.Collapsed;
            MenuBarFallback.Child = TitleBarLeadingContent;
            MenuBarFallback.Visibility = Visibility.Visible;
            return null;
        }

        MenuBarFallback.Child = null;
        MenuBarFallback.Visibility = Visibility.Collapsed;
        EditorTitleBar.Content = TitleBarLeadingContent;
        EditorTitleBar.Visibility = Visibility.Visible;

        return EditorTitleBar;
    }
}
