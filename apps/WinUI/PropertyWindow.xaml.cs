using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;

namespace Rhwp.WinUI;

public sealed partial class PropertyWindow : Window
{
    private const int WindowOwner = -8;
    private readonly Func<bool>? apply;
    private readonly Action? dock;
    private readonly FrameworkElement? ownerRoot;
    private readonly TaskCompletionSource<bool> dismissed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool accepted;

    private PropertyWindow(Window owner, string title, FrameworkElement content, Func<bool>? apply, Action? dock)
    {
        this.apply = apply;
        this.dock = dock;
        InitializeComponent();
        Title = title;
        ownerRoot = owner.Content as FrameworkElement;
        if (ownerRoot is not null)
        {
            ApplyOwnerTheme();
            ownerRoot.ActualThemeChanged += OnOwnerThemeChanged;
        }
        InitializeWindowChrome();
        Fields.Content = dock is null ? content : new ScrollViewer
        {
            Content = content, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        ApplyButton.Visibility = apply is null ? Visibility.Collapsed : Visibility.Visible;
        DockButton.Visibility = dock is null ? Visibility.Collapsed : Visibility.Visible;
        CloseButton.Content = apply is null ? "닫기" : "취소";
        AppWindow.Closing += (_, _) => DetachWindowResources();
        Closed += (_, _) =>
        {
            if (ownerRoot is not null)
                ownerRoot.ActualThemeChanged -= OnOwnerThemeChanged;
            dismissed.TrySetResult(accepted);
        };
    }

    internal static async Task<bool> ShowAsync(Window owner, string title, FrameworkElement content,
        Func<bool>? apply, int height, Action? dock = null, CancellationToken cancellation = default)
    {
        if (cancellation.IsCancellationRequested) return false;
        var window = new PropertyWindow(owner, title, content, apply, dock);
        using var registration = cancellation.Register(() =>
        {
            if (window.DispatcherQueue.HasThreadAccess) window.Dismiss();
            else window.DispatcherQueue.TryEnqueue(window.Dismiss);
        });
        try
        {
            if (cancellation.IsCancellationRequested) return false;
            window.PlaceOver(owner, height);
            window.Activate();
            return await window.dismissed.Task;
        }
        catch
        {
            window.Dismiss();
            throw;
        }
    }

    private void ApplyOwnerTheme() => LayoutRoot.RequestedTheme = ownerRoot!.ActualTheme;

    private void OnOwnerThemeChanged(FrameworkElement sender, object args) => ApplyOwnerTheme();

    private void DetachWindowResources()
    {
        // Disconnect the acrylic controller while the composition target is still valid.
        if (SystemBackdrop is not null)
            SystemBackdrop = null;
    }

    private void Dismiss()
    {
        if (dismissed.Task.IsCompleted) return;
        DetachWindowResources();
        Close();
    }

    private void InitializeWindowChrome()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported())
            return;

        PropertyTitleBar.Title = Title;
        PropertyTitleBar.Visibility = Visibility.Visible;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(PropertyTitleBar);
        if (HeaderAcrylicBackdrop.TryApplyTo(this))
            HeaderFallback.Visibility = Visibility.Collapsed;

        AppWindowTitleBar caption = AppWindow.TitleBar;
        caption.ButtonBackgroundColor = Colors.Transparent;
        caption.ButtonInactiveBackgroundColor = Colors.Transparent;
    }

    private void PlaceOver(Window owner, int height)
    {
        nint hwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        nint parent = Win32Interop.GetWindowFromWindowId(owner.AppWindow.Id);
        if (SetWindowLongPtrW(hwnd, WindowOwner, parent) == 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error != 0)
                throw new Win32Exception(error);
        }

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMinimizable = false;
            presenter.IsMaximizable = false;
        }

        double scale = ownerRoot?.XamlRoot?.RasterizationScale ?? 1;

        double clientHeight = height;
        if (PropertyTitleBar.Visibility == Visibility.Visible)
            clientHeight += PropertyTitleBar.Height;

        RectInt32 work = DisplayArea.GetFromWindowId(owner.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        AppWindow.ResizeClient(new SizeInt32(Math.Min((int)Math.Round(470 * scale), work.Width),
            Math.Min((int)Math.Round(clientHeight * scale), Math.Max(1, work.Height - (int)Math.Round(48 * scale)))));
        SizeInt32 size = AppWindow.Size;
        PointInt32 position = owner.AppWindow.Position;
        SizeInt32 ownerSize = owner.AppWindow.Size;
        AppWindow.Move(new PointInt32(
            Math.Clamp(position.X + (ownerSize.Width - size.Width) / 2, work.X, Math.Max(work.X, work.X + work.Width - size.Width)),
            Math.Clamp(position.Y + (ownerSize.Height - size.Height) / 2, work.Y, Math.Max(work.Y, work.Y + work.Height - size.Height))));
    }

    private void OnApplyClicked(object sender, RoutedEventArgs args)
    {
        if (apply?.Invoke() == true)
        {
            accepted = true;
            Dismiss();
        }
    }

    private void OnCloseClicked(object sender, RoutedEventArgs args) => Dismiss();

    private void OnDockClicked(object sender, RoutedEventArgs args)
    {
        if (Fields.Content is ScrollViewer scroll) scroll.Content = null;
        Fields.Content = null;
        dock?.Invoke();
        Dismiss();
    }

    private void OnEscapeInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Dismiss();
    }

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint SetWindowLongPtrW(nint window, int index, nint value);
}
