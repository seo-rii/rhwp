using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace Rhwp.WinUI;

public sealed class MainWindow : Window
{
    // The C# compiler emits ApplicationIcon as this Win32 icon group.
    private const int ApplicationIconResourceId = 32512;
    private readonly WindowsFileDrop? shellFileDrop;

    public MainWindow()
    {
        Editor = new DocumentEditor();
        Editor.AttachToWindow(this);
        Content = Editor;
        InitializeAppIcon();

        bool hasBackdrop = HeaderAcrylicBackdrop.TryApplyTo(this);
        bool extendsTitleBar = AppWindowTitleBar.IsCustomizationSupported();
        if (Editor.ConfigureWindowChrome(extendsTitleBar, hasBackdrop) is { } titleBar)
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(titleBar);
            AppWindowTitleBar caption = AppWindow.TitleBar;
            caption.ButtonBackgroundColor = Colors.Transparent;
            caption.ButtonInactiveBackgroundColor = Colors.Transparent;
        }

        try
        {
            shellFileDrop = new WindowsFileDrop(Win32Interop.GetWindowFromWindowId(AppWindow.Id), Editor.OnShellFileDrop);
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
        }

        Activated += (_, args) => Editor.SetWindowActivation(args.WindowActivationState != WindowActivationState.Deactivated);
        AppWindow.Closing += OnClosing;
    }

    internal DocumentEditor Editor { get; }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        if (!await Editor.TryCloseAsync())
            return;

        sender.Closing -= OnClosing;
        try
        {
            shellFileDrop?.Dispose();
            Editor.DetachFromWindow();
            SystemBackdrop = null;
            Close();
        }
        finally
        {
            Application.Current.Exit();
        }
    }

    private void InitializeAppIcon()
    {
        nint module = GetModuleHandleW(0);
        if (module == 0)
            return;

        // LoadIcon returns a shared handle backed by the running executable.
        nint icon = LoadIconW(module, ApplicationIconResourceId);
        if (icon != 0)
            AppWindow.SetIcon(Win32Interop.GetIconIdFromIcon(icon));
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetModuleHandleW(nint moduleName);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint LoadIconW(nint module, nint resourceId);
}
