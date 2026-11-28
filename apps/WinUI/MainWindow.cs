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
    private readonly TitleBar titleBar = new();
    private readonly ContentControl fallbackMenu = new();
    private readonly ContentControl editorPresenter = new();
    private readonly TabView tabs = new()
    {
        CanReorderTabs = true,
        Height = 44,
        TabWidthMode = TabViewWidthMode.SizeToContent,
    };
    private readonly bool extendsTitleBar;
    private readonly bool hasBackdrop;
    private bool showingTearOutStrip;
    private TabViewItem? activeTab;
    private DocumentEditor? ActiveEditor => activeTab?.Tag as DocumentEditor;
    private bool windowActive;
    private bool changingSelection;
    private bool managingDocuments;
    private bool closingWindow;
    private bool windowClosed;

    internal MainWindow(App app, bool tearOut)
    {
        this.app = app;
        showingTearOutStrip = tearOut;
        Title = "RHWP";
        Content = CreateWindowContent();
        InitializeAppIcon();
        windowInput = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        windowInput.EnteringMoveSize += OnEnteringMoveSize;
        windowInput.ExitedMoveSize += OnExitedMoveSize;

        hasBackdrop = HeaderAcrylicBackdrop.TryApplyTo(this);
        extendsTitleBar = AppWindowTitleBar.IsCustomizationSupported();
        titleBar.Visibility = extendsTitleBar ? Visibility.Visible : Visibility.Collapsed;
        fallbackMenu.Visibility = extendsTitleBar ? Visibility.Collapsed : Visibility.Visible;
        if (extendsTitleBar)
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(titleBar);
            AppWindowTitleBar caption = AppWindow.TitleBar;
            caption.ButtonBackgroundColor = Colors.Transparent;
            caption.ButtonInactiveBackgroundColor = Colors.Transparent;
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
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = new GridLength(1, GridUnitType.Star) },
            },
        };
        titleBar.Resources["TitleBarContentHorizontalAlignment"] = HorizontalAlignment.Left;
        titleBar.Background = new SolidColorBrush(Colors.Transparent);
        AutomationProperties.SetAutomationId(titleBar, "EditorTitleBar");
        AutomationProperties.SetName(tabs, "문서 탭");
        AutomationProperties.SetAutomationId(tabs, "DocumentTabs");
        Grid.SetRow(tabs, 1);
        Grid.SetRow(editorPresenter, 2);
        editorPresenter.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        editorPresenter.VerticalContentAlignment = VerticalAlignment.Stretch;
        root.Children.Add(titleBar);
        root.Children.Add(fallbackMenu);
        root.Children.Add(tabs);
        root.Children.Add(editorPresenter);
        return root;
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
        ActiveEditor?.SetWindowActivation(windowActive);
    }

    private void OnShellFileDrop(IReadOnlyList<string> paths, Point? clientPoint) =>
        ActiveEditor?.OnShellFileDrop(paths, clientPoint);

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
        if (tab is not null)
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
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => app.FinishWindowMove(this));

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
