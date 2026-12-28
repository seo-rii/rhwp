using System.Diagnostics;
using Microsoft.UI.Dispatching;

namespace Rhwp.WinUI;

public partial class App
{
    private WorkspaceStore? workspaceStore;
    private DispatcherQueueTimer? workspaceTimer;
    private readonly SemaphoreSlim workspaceWrite = new(1);
    private readonly List<WorkspaceWindow> unopenedWorkspaceWindows = [];
    private (Guid Window, Guid? Tab, Guid? OriginalActiveWindow)? workspaceFallback;
    private bool restoringWorkspace;

    private void EnsureWorkspaceStore()
    {
        workspaceStore ??= WorkspaceStore.TryOpen(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rhwp", "WinUI", "workspace"));
    }

    private async Task<bool> RestoreWorkspaceAsync(string? activationPath)
    {
        if (launchRouter is null || !Preferences.RestoreWorkspaceOnStartup) return false;
        WorkspaceState? saved;
        try
        {
            EnsureWorkspaceStore();
            saved = workspaceStore is null ? null : await workspaceStore.ReadAsync();
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            return false;
        }
        if (saved is null || saved.Windows.All(window => window.Tabs.Length == 0)) return false;
        restoringWorkspace = true;
        try
        {
            var restored = new List<MainWindow>();
            var incomplete = new List<MainWindow>();
            foreach (WorkspaceWindow state in saved.Windows.Where(window => window.Tabs.Length != 0))
            {
                MainWindow? window = null;
                try
                {
                    window = CreateWindow();
                    await window.RestoreWorkspaceAsync(state);
                    restored.Add(window);
                }
                catch (Exception error)
                {
                    Debug.WriteLine(error);
                    unopenedWorkspaceWindows.Add(state);
                    if (window is not null) incomplete.Add(window);
                }
            }
            if (restored.Count == 0)
            {
                var fallback = await OpenStartupWindowAsync(activationPath, recover: launchRouter is not null);
                workspaceFallback = (fallback.WorkspaceId, fallback.ActiveWorkspaceTabId, saved.ActiveWindow);
            }
            else
            {
                MainWindow active = restored.FirstOrDefault(window => window.WorkspaceId == saved.ActiveWindow) ?? restored[^1];
                if (active != restored[^1]) active.Activate();
                recentWindow = active;
                if (activationPath is not null) await active.OpenDocumentAsync(activationPath);
            }
            // Keep an activated document window alive while releasing partially constructed HWNDs and workers.
            foreach (MainWindow window in incomplete) await window.FinishCloseAsync();
            return true;
        }
        finally { restoringWorkspace = false; }
    }

    private void StartWorkspaceJournal()
    {
        if (launchRouter is null) return;
        workspaceTimer ??= DispatcherQueue.GetForCurrentThread().CreateTimer();
        workspaceTimer.Stop();
        workspaceTimer.Interval = TimeSpan.FromSeconds(5);
        workspaceTimer.IsRepeating = true;
        workspaceTimer.Tick -= OnWorkspaceTick;
        workspaceTimer.Tick += OnWorkspaceTick;
        if (Preferences.RestoreWorkspaceOnStartup) workspaceTimer.Start();
    }

    private async void OnWorkspaceTick(DispatcherQueueTimer sender, object args)
    {
        // The UI and each worker must be idle before capturing. Never queue timers
        // behind typing, a picker, or another workspace write.
        if (restoringWorkspace || exiting || workspaceWrite.CurrentCount == 0 ||
            windows.Any(window => !window.CanCheckpointWorkspace)) return;
        await SaveWorkspaceAsync(skipUnchangedManifest: true);
    }

    internal bool KeepsClosingWorkspace(MainWindow closing) => launchRouter is not null && Preferences.RestoreWorkspaceOnStartup &&
        windows.All(window => window == closing || window.IsEmptyTearOutWindow || !window.HasWorkspaceTabs);

    internal Task<DocumentSnapshot> LoadWorkspaceSnapshotAsync(WorkspaceSnapshot snapshot) =>
        workspaceStore?.LoadSnapshotAsync(snapshot) ?? throw new IOException("작업공간 저장소를 사용할 수 없습니다.");

    internal async Task<bool> SaveWorkspaceAsync(MainWindow? closing = null, bool forShutdown = false,
        bool skipUnchangedManifest = false)
    {
        // An independent fallback window owns its document recovery lease, while
        // the elected editor keeps sole ownership of the shared workspace manifest.
        if (launchRouter is null || restoringWorkspace || exiting) return false;
        await workspaceWrite.WaitAsync();
        try
        {
            EnsureWorkspaceStore();
            if (workspaceStore is null)
            {
                if (forShutdown && Preferences.RestoreWorkspaceOnStartup)
                    throw new IOException("다른 프로세스에서 작업공간을 사용하고 있습니다.");
                return false;
            }
            var live = windows.Where(window => !window.IsEmptyTearOutWindow && window.HasWorkspaceTabs).ToArray();
            if (!Preferences.RestoreWorkspaceOnStartup)
            {
                await workspaceStore.SaveAsync(WorkspaceState.Empty);
                unopenedWorkspaceWindows.Clear();
                workspaceFallback = null;
                return true;
            }
            // Closing one of several windows removes it. Closing the final window
            // records its surviving documents after all save/discard decisions.
            MainWindow[] keep = closing is null || live.Length == 1 ? live : live.Where(window => window != closing).ToArray();
            if (closing is not null && !keep.Contains(closing) && closing.HasUnopenedSnapshotToKeep) return false;
            // The store removes snapshot payloads absent from the replacement manifest.
            // Preserve the original tabs of any window that Windows could not create on this launch.
            var states = new List<WorkspaceWindow>(unopenedWorkspaceWindows);
            foreach (MainWindow window in keep)
            {
                var captured = await window.CaptureWorkspaceAsync(workspaceStore, forShutdown || window == closing);
                // A temporary blank window must not consume a 17th window or 65th tab in a full journal.
                if (workspaceFallback is { } fallback && window.WorkspaceId == fallback.Window &&
                    (captured.Tabs.Length == 0 || captured.Tabs is [{ Dirty: false, Location: null, Snapshot: null } blank] &&
                        blank.Id == fallback.Tab))
                    continue;
                states.Add(captured);
            }
            Guid? active = states.FirstOrDefault(window => window.Id == recentWindow?.WorkspaceId)?.Id
                ?? states.FirstOrDefault(window => window.Id == workspaceFallback?.OriginalActiveWindow)?.Id
                ?? states.LastOrDefault()?.Id;
            await workspaceStore.SaveAsync(new(1, active, states.ToArray()), skipUnchangedManifest);
            return true;
        }
        catch (Exception error) when (!forShutdown)
        {
            // A workspace journal is supplementary to explicit file saves and the
            // independently owned recovery checkpoints; failure must not close data.
            Debug.WriteLine(error);
            return false;
        }
        finally { workspaceWrite.Release(); }
    }
}
