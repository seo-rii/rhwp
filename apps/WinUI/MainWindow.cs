using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Rhwp.WinUI;

public sealed partial class MainWindow : Window
{
    // The C# compiler emits ApplicationIcon as this Win32 icon group.
    private const int ApplicationIconResourceId = 32512;
    private readonly WindowsFileDrop? shellFileDrop;
    private readonly App app;
    private readonly InputNonClientPointerSource windowInput;
    private readonly Grid editorHost = new();
    private readonly TabView tabs = new()
    {
        CanReorderTabs = true,
        TabWidthMode = TabViewWidthMode.SizeToContent,
    };
    private readonly bool extendsTitleBar;
    private readonly bool hasBackdrop;
    private readonly bool createdForTabTearOut;
    private bool showingTearOutStrip;
    private bool reservedWindowCloaked;
    private TabViewItem? activeTab;
    private DocumentEditor? ActiveEditor => activeTab?.Tag as DocumentEditor;
    private bool windowActive;
    private bool changingSelection;
    private bool managingDocuments;
    private bool closingWindow;
    internal bool IsClosingWindow => closingWindow;
    private bool windowClosed;

    internal bool IsEmptyTearOutWindow => createdForTabTearOut && tabs.TabItems.Count == 0;

    internal MainWindow(App app, bool tearOut)
    {
        this.app = app;
        createdForTabTearOut = tearOut;
        if (tearOut)
        {
            // WinUI can request and briefly show this HWND even for a plain tab click.
            // Keep its native move-size identity while it has no document to display.
            AppWindow.IsShownInSwitchers = false;
            reservedWindowCloaked = NativeTabDrop.TrySetCloak(TabWindowHandle, true);
        }
        showingTearOutStrip = tearOut;
        Title = "RHWP";
        extendsTitleBar = AppWindowTitleBar.IsCustomizationSupported();
        Content = CreateWindowContent();
        InitializeAppIcon();
        windowInput = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        windowInput.EnteringMoveSize += OnEnteringMoveSize;
        windowInput.ExitedMoveSize += OnExitedMoveSize;

        hasBackdrop = HeaderAcrylicBackdrop.TryApplyTo(this);
        if (extendsTitleBar)
        {
            ExtendsContentIntoTitleBar = true;
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
            AppWindow.Changed += OnAppWindowChanged;
            header.ActualThemeChanged += OnHeaderThemeChanged;
            RefreshCaptionTheme();
        }

        try
        {
            shellFileDrop = new WindowsFileDrop(Win32Interop.GetWindowFromWindowId(AppWindow.Id), OnShellFileDrop);
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
        }

        ApplyPreferences(app.Preferences);
        Activated += OnActivated;
        AppWindow.Closing += OnClosing;
        tabs.SelectionChanged += OnTabSelectionChanged;
        tabs.AddTabButtonClick += async (_, _) => await OpenDocumentAsync(path: null);
        tabs.TabCloseRequested += async (_, args) => await CloseTabAsync(args.Tab);
        tabs.TabTearOutWindowRequested += OnTabTearOutWindowRequested;
        tabs.TabTearOutRequested += OnTabTearOutRequested;
        tabs.ExternalTornOutTabsDropping += OnExternalTornOutTabsDropping;
        tabs.ExternalTornOutTabsDropped += OnExternalTornOutTabsDropped;
    }

    internal Task SavePreferencesAsync(Func<EditorPreferences, EditorPreferences> change) =>
        app.SavePreferencesAsync(change);

    private Grid CreateWindowContent()
    {
        var root = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = new GridLength(1, GridUnitType.Star) },
            },
        };
        root.Children.Add(CreateHeader());
        editorHost.Style = (Style)Application.Current.Resources["EditorHostSurface"];
        Grid.SetRow(editorHost, 1);
        root.Children.Add(editorHost);
        return root;
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
        ActiveEditor?.SetWindowActivation(windowActive);
    }

    private void OnShellFileDrop(IReadOnlyList<string> paths, Point? clientPoint) =>
        ActiveEditor?.OnShellFileDrop(paths, clientPoint);

    internal void ApplyMemoryPressure(bool constrained)
    {
        foreach (TabViewItem tab in tabs.TabItems)
            ((DocumentEditor)tab.Tag).ApplyMemoryPressure(constrained);
    }

    internal void ApplyPreferences(EditorPreferences preferences)
    {
        tabs.IsAddTabButtonVisible = preferences.OpenDocumentsInTabs;
        UpdateTabStrip();
        if (Content is FrameworkElement root)
            root.RequestedTheme = preferences.Theme switch
            {
                EditorTheme.Light => ElementTheme.Light,
                EditorTheme.Dark => ElementTheme.Dark,
                _ => ElementTheme.Default,
            };
        foreach (TabViewItem tab in tabs.TabItems)
            ((DocumentEditor)tab.Tag).ApplyPreferences(preferences);
    }

    internal void UpdateTitle(DocumentEditor editor)
    {
        TabViewItem? tab = FindTab(editor);
        if (tab is not null && !Equals(tab.Header, editor.DocumentTitle))
        {
            tab.Header = editor.DocumentTitle;
            AutomationProperties.SetName(tab, editor.DocumentTitle);
        }
        if (ReferenceEquals(ActiveEditor, editor))
            Title = editor.HasDocument ? editor.DocumentTitle + " — RHWP" : "RHWP";
    }

    private void CloseWindow()
    {
        if (windowClosed)
            return;

        windowClosed = true;
        windowInput.EnteringMoveSize -= OnEnteringMoveSize;
        windowInput.ExitedMoveSize -= OnExitedMoveSize;
        if (extendsTitleBar)
        {
            AppWindow.Changed -= OnAppWindowChanged;
            header.ActualThemeChanged -= OnHeaderThemeChanged;
            if (header.XamlRoot is { } root)
                root.Changed -= OnHeaderRootChanged;
        }
        AppWindow.Closing -= OnClosing;
        shellFileDrop?.Dispose();
        SystemBackdrop = null;
        Close();
    }

    private void OnEnteringMoveSize(InputNonClientPointerSource sender, EnteringMoveSizeEventArgs args)
    {
        if (args.MoveSizeOperation == MoveSizeOperation.Move)
            app.StartWindowMove(this);
    }

    private void OnExitedMoveSize(InputNonClientPointerSource sender, ExitedMoveSizeEventArgs args) =>
        app.ScheduleFinishWindowMove(this);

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
