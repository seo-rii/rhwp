using Microsoft.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;
using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel.Activation;
using Windows.Graphics;
using Windows.Storage;

namespace Rhwp.WinUI;

public partial class App : Application
{
    private readonly List<MainWindow> windows = [];
    private PhysicalMemoryWatch? memoryWatch;
    internal bool MemoryConstrained { get; private set; }
    private readonly SemaphoreSlim preferencesWrite = new(1);
    private MainWindow? moveSource;
    private sealed record TornOutTab(MainWindow Preview, TabViewItem Item);
    private TornOutTab? requestedTab;
    private TornOutTab? unmergedTab;
    private bool moveStartedWithPrimaryButton;
    private uint moveGeneration;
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
            var routing = await EditorLaunchRouter.StartAsync(path, (request, cancellation) =>
            {
                lock (launchGate)
                {
                    if (exiting || updateHandoff) return Task.FromResult(false);
                    var accepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    pendingLaunches++;
                    if (ui.TryEnqueue(() => OpenRedirectedWindowAsync(request, accepted, cancellation))) return accepted.Task;
                    pendingLaunches--;
                    return Task.FromResult(false);
                }
            });
            if (routing.Redirected)
            {
                Exit();
                return;
            }
            launchRouter = routing.Router;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or System.Runtime.InteropServices.COMException)
        {
            Debug.WriteLine(ex);
        }
        try
        {
            if (!await RestoreWorkspaceAsync(path))
                await OpenStartupWindowAsync(path, recover: launchRouter is not null);
            StartWorkspaceJournal();
        }
        finally { launchOrder.Release(); }
        // A portable upgrade keeps an existing opt-in and installs the Details pane provider.
        // Registry reads and copying the versioned payload must not block the first document.
        try { await Task.Run(ExplorerPreviewWindows.UpgradeIfEnabled); }
        catch (Exception ex) { Debug.WriteLine(ex); }
    }

    private async void OpenRedirectedWindowAsync(EditorLaunchRequest request, TaskCompletionSource<bool> accepted,
        CancellationToken cancellation)
    {
        bool ordered = false;
        try
        {
            await launchOrder.WaitAsync(cancellation);
            ordered = true;
            if (exiting || updateHandoff || cancellation.IsCancellationRequested) return;
            try
            {
                if (!request.TryClaimForWindow()) return;
            }
            catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine(ex);
                return;
            }
            accepted.SetResult(true);
            string? path = request.Document;
            if (path is not null && Preferences.OpenDocumentsInTabs && recentWindow is { CanAcceptFileActivation: true } owner)
            {
                owner.Activate();
                if (await owner.OpenDocumentAsync(path)) return;
            }
            // The first window owns only one checkpoint. The store skips live
            // leases so another launch can recover the next abandoned document.
            await OpenStartupWindowAsync(path, recover: true);
        }
        catch (OperationCanceledException) when (!ordered && cancellation.IsCancellationRequested) { }
        finally
        {
            accepted.TrySetResult(false);
            if (ordered) launchOrder.Release();
            lock (launchGate) pendingLaunches--;
            ExitWhenEmpty();
        }
    }

    private async Task<MainWindow> OpenStartupWindowAsync(string? path, bool recover)
    {
        MainWindow current = CreateWindow();
        DocumentEditor editor = current.AddEditor();
        current.Activate();
        await editor.WaitForLoadedAsync();
        if (recover) await editor.RestoreRecoveryAtStartupAsync();
        if (path is not null) await current.OpenDocumentAsync(path);
        await editor.OpenNewDocumentAtStartupAsync();
        return current;
    }

    private void ExitWhenEmpty()
    {
        lock (launchGate)
        {
            if (exiting || pendingLaunches != 0 || windows.Any(window => !window.IsEmptyTearOutWindow)) return;
            exiting = true;
        }
        launchRouter?.Dispose();
        memoryWatch?.Dispose();
        workspaceTimer?.Stop();
        workspaceStore?.Dispose();
        // WinUI may reserve a hidden tear-out window without moving an editor into it.
        // Once every document window has closed, retire those empty hosts as well.
        moveSource = null;
        TabMoveWindow = null;
        foreach (var preview in windows.ToArray()) preview.FinishWindowMove();
        Exit();
    }

    internal MainWindow CreateWindow(bool tearOut = false)
    {
        if (memoryWatch is null)
        {
            var ui = DispatcherQueue.GetForCurrentThread();
            memoryWatch = PhysicalMemoryWatch.TryCreate(action => ui.TryEnqueue(() => action()), constrained =>
            {
                MemoryConstrained = constrained;
                foreach (var current in windows)
                    current.ApplyMemoryPressure(constrained);
            });
        }
        var window = new MainWindow(this, tearOut);
        windows.Add(window);
        window.Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
                RememberDocumentWindow(window);
        };
        window.Closed += (_, _) =>
        {
            windows.Remove(window);
            if (recentWindow == window)
                recentWindow = windows.LastOrDefault(candidate => !candidate.IsEmptyTearOutWindow);
            ExitWhenEmpty();
        };
        return window;
    }

    internal void RememberDocumentWindow(MainWindow window)
    {
        if (!window.IsEmptyTearOutWindow) recentWindow = window;
    }

    internal void StartWindowMove(MainWindow source)
    {
        moveGeneration++;
        moveStartedWithPrimaryButton = NativeTabDrop.PrimaryButtonDown;
        requestedTab = null;
        unmergedTab = null;
        moveSource = source;
        TabMoveWindow = source;
    }

    internal void TrackTornOutTab(MainWindow preview, TabViewItem item)
    {
        if (requestedTab is { } request && request.Preview == preview && request.Item == item)
            unmergedTab = request;
    }

    internal void NativeTabDropReceived(TabViewItem item)
    {
        if (unmergedTab?.Item == item)
            unmergedTab = null;
    }

    internal MainWindow CreateTabMoveWindow(TabViewItem? item)
    {
        // XAML may finish reparenting the editor after a fast pointer release.
        // Bind the real pointer gesture to the SDK's exact tab and reserved window now.
        bool pointerRequest = moveStartedWithPrimaryButton || NativeTabDrop.PrimaryButtonDown;
        MainWindow preview = CreateWindow(tearOut: true);
        requestedTab = pointerRequest && item is not null ? new(preview, item) : null;
        TabMoveWindow = preview;
        return preview;
    }

    internal void ScheduleFinishWindowMove(MainWindow source)
    {
        uint generation = moveGeneration;
        TornOutTab? candidate = unmergedTab;
        PointInt32? release = candidate is null ? null : NativeTabDrop.ReleasedPointer();
        source.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            FinishWindowMove(source, generation, candidate, release));
    }

    private void FinishWindowMove(MainWindow source, uint generation, TornOutTab? candidate, PointInt32? release)
    {
        if (generation != moveGeneration || (moveSource != source && TabMoveWindow != source))
            return;

        if (candidate is not null && ReferenceEquals(candidate, unmergedTab) && release is { } point &&
            candidate.Preview.OwnsSoleTornOutTab(candidate.Item))
        {
            try
            {
                nint receiver = NativeTabDrop.WindowBehindPreview(point, candidate.Preview.TabWindowHandle);
                if (receiver != 0)
                    windows.FirstOrDefault(w => w != candidate.Preview && w.TabWindowHandle == receiver)?
                        .AcceptReleasedTab(candidate.Preview, candidate.Item, point);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
            {
                // An island can disappear while a native move-size loop is ending.
                Debug.WriteLine(ex);
            }
        }
        requestedTab = null;
        unmergedTab = null;
        moveStartedWithPrimaryButton = false;
        moveSource = null;
        TabMoveWindow = null;
        // A click with no transfer may have momentarily activated the reserved HWND.
        if (windows.Contains(source) && !source.IsEmptyTearOutWindow && windows.Any(w =>
            w.IsEmptyTearOutWindow && NativeTabDrop.IsForeground(w.TabWindowHandle)))
            source.Activate();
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
            bool workspaceChanged = updated.RestoreWorkspaceOnStartup != Preferences.RestoreWorkspaceOnStartup;
            Preferences = updated;
            foreach (MainWindow window in windows)
                window.ApplyPreferences(updated);
            if (workspaceChanged)
            {
                StartWorkspaceJournal();
                await SaveWorkspaceAsync();
            }
        }
        finally
        {
            preferencesWrite.Release();
        }
    }
}
