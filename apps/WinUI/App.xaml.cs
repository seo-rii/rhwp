using Microsoft.UI.Xaml;
using Microsoft.UI.Dispatching;
using System.Diagnostics;
using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel.Activation;
using Windows.Storage;

namespace Rhwp.WinUI;

public partial class App : Application
{
    private readonly List<MainWindow> windows = [];
    private readonly SemaphoreSlim preferencesWrite = new(1);
    private MainWindow? moveSource;
    private MainWindow? recentWindow;
    private EditorLaunchRouter? launchRouter;
    private readonly SemaphoreSlim launchOrder = new(0, 1);
    private readonly object launchGate = new();
    private int pendingLaunches;
    private bool exiting;
    internal MainWindow? TabMoveWindow { get; private set; }
    internal EditorPreferences Preferences { get; private set; } = EditorPreferences.Load();

    public App()
    {
        InitializeComponent();
    }

    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        string[] commandLine = Environment.GetCommandLineArgs();
        if (commandLine.Length > 1 && commandLine[1] == LocalAgentMcpServer.Command)
        {
            Environment.Exit(await Task.Run(() => LocalAgentMcpServer.RunChild(commandLine)));
            return;
        }

        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        string? path = activation?.Data is IFileActivatedEventArgs files
            ? FileActivation.FirstDocumentPath(files.Files.OfType<StorageFile>().Select(file => file.Path))
            : FileActivation.FirstDocumentPath(commandLine.Skip(1));
        if (path is not null)
        {
            try { path = Path.GetFullPath(path); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Let the normal file-open UI report this path to the caller.
                await OpenStartupWindowAsync(path, recover: false);
                launchOrder.Release();
                return;
            }
        }
        DispatcherQueue ui = DispatcherQueue.GetForCurrentThread();
        try
        {
            launchRouter = await EditorLaunchRouter.StartAsync(path, (document, permit) =>
            {
                lock (launchGate)
                {
                    if (exiting) return false;
                    pendingLaunches++;
                    if (ui.TryEnqueue(() => OpenRedirectedWindowAsync(document, permit))) return true;
                    pendingLaunches--;
                    return false;
                }
            });
            if (launchRouter is null)
            {
                Exit();
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or System.Runtime.InteropServices.COMException)
        {
            Debug.WriteLine(ex);
        }
        try { await OpenStartupWindowAsync(path, recover: launchRouter is not null); }
        finally { launchOrder.Release(); }
    }

    private async void OpenRedirectedWindowAsync(string? path, Semaphore permit)
    {
        await launchOrder.WaitAsync();
        try
        {
            if (exiting || !EditorLaunchRequest.Claim(permit)) return;
            if (path is not null && Preferences.OpenDocumentsInTabs && recentWindow is { CanAcceptFileActivation: true } owner)
            {
                owner.Activate();
                await owner.OpenDocumentAsync(path);
            }
            else
                await OpenStartupWindowAsync(path, recover: false);
        }
        finally
        {
            permit.Dispose();
            launchOrder.Release();
            lock (launchGate) pendingLaunches--;
            ExitWhenEmpty();
        }
    }

    private async Task OpenStartupWindowAsync(string? path, bool recover)
    {
        MainWindow current = CreateWindow();
        DocumentEditor editor = current.AddEditor();
        current.Activate();
        await editor.WaitForLoadedAsync();
        if (recover) await editor.RestoreRecoveryAtStartupAsync();
        if (path is not null) await current.OpenDocumentAsync(path);
        await editor.OpenNewDocumentAtStartupAsync();
    }

    private void ExitWhenEmpty()
    {
        lock (launchGate)
        {
            if (exiting || pendingLaunches != 0 || windows.Any(window => !window.IsEmptyTearOutWindow)) return;
            exiting = true;
        }
        launchRouter?.Dispose();
        // WinUI may reserve a hidden tear-out window without moving an editor into it.
        // Once every document window has closed, retire those empty hosts as well.
        moveSource = null;
        TabMoveWindow = null;
        foreach (var preview in windows.ToArray()) preview.FinishWindowMove();
        Exit();
    }

    internal MainWindow CreateWindow(bool tearOut = false)
    {
        var window = new MainWindow(this, tearOut);
        windows.Add(window);
        window.Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated) recentWindow = window;
        };
        window.Closed += (_, _) =>
        {
            windows.Remove(window);
            if (recentWindow == window) recentWindow = windows.LastOrDefault();
            ExitWhenEmpty();
        };
        return window;
    }

    internal void StartWindowMove(MainWindow source)
    {
        moveSource = source;
        TabMoveWindow = source;
    }

    internal MainWindow CreateTabMoveWindow()
    {
        MainWindow preview = CreateWindow(tearOut: true);
        TabMoveWindow = preview;
        return preview;
    }

    internal void FinishWindowMove(MainWindow source)
    {
        if (moveSource != source && TabMoveWindow != source)
            return;

        moveSource = null;
        TabMoveWindow = null;
        foreach (MainWindow window in windows.ToArray())
            window.FinishWindowMove();
    }

    internal async Task SavePreferencesAsync(Func<EditorPreferences, EditorPreferences> change)
    {
        await preferencesWrite.WaitAsync();
        try
        {
            EditorPreferences updated = change(Preferences);
            await updated.SaveAsync();
            Preferences = updated;
            foreach (MainWindow window in windows)
                window.ApplyPreferences(updated);
        }
        finally
        {
            preferencesWrite.Release();
        }
    }
}
