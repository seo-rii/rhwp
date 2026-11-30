using System.Diagnostics;
using Microsoft.UI.Dispatching;

namespace Rhwp.WinUI;

public partial class App
{
    private WorkspaceStore? workspaceStore;
    private DispatcherQueueTimer? workspaceTimer;
    private readonly SemaphoreSlim workspaceWrite = new(1);
    private bool restoringWorkspace;

    private void EnsureWorkspaceStore()
    {
        workspaceStore ??= WorkspaceStore.TryOpen(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rhwp", "WinUI", "workspace"));
    }

    private async Task<bool> RestoreWorkspaceAsync(string? activationPath)
    {
        if (!Preferences.RestoreWorkspaceOnStartup) return false;
        try
        {
            EnsureWorkspaceStore();
            WorkspaceState? saved = workspaceStore is null ? null : await workspaceStore.ReadAsync();
            if (saved is null || saved.Windows.All(window => window.Tabs.Length == 0)) return false;
            restoringWorkspace = true;
            var restored = new List<MainWindow>();
            foreach (WorkspaceWindow state in saved.Windows.Where(window => window.Tabs.Length != 0))
            {
                MainWindow window = CreateWindow();
                restored.Add(window);
                await window.RestoreWorkspaceAsync(state);
            }
            MainWindow active = restored.FirstOrDefault(window => window.WorkspaceId == saved.ActiveWindow) ?? restored[^1];
            active.Activate();
            recentWindow = active;
            if (activationPath is not null) await active.OpenDocumentAsync(activationPath);
            return true;
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            return windows.Count != 0;
        }
        finally { restoringWorkspace = false; }
    }

    private void StartWorkspaceJournal()
    {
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
        await SaveWorkspaceAsync();
    }

    internal bool KeepsClosingWorkspace(MainWindow closing) => Preferences.RestoreWorkspaceOnStartup &&
        windows.All(window => window == closing || window.IsEmptyTearOutWindow || !window.HasWorkspaceTabs);

    internal Task<DocumentSnapshot> LoadWorkspaceSnapshotAsync(WorkspaceSnapshot snapshot) =>
        workspaceStore?.LoadSnapshotAsync(snapshot) ?? throw new IOException("작업공간 저장소를 사용할 수 없습니다.");

    internal async Task<bool> SaveWorkspaceAsync(MainWindow? closing = null, bool forShutdown = false)
    {
        if (restoringWorkspace || exiting) return false;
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
                return true;
            }
            // Closing one of several windows removes it. Closing the final window
            // records its surviving documents after all save/discard decisions.
            MainWindow[] keep = closing is null || live.Length == 1 ? live : live.Where(window => window != closing).ToArray();
            if (closing is not null && !keep.Contains(closing) && closing.HasUnopenedSnapshotToKeep) return false;
            var states = new List<WorkspaceWindow>();
            foreach (MainWindow window in keep)
                states.Add(await window.CaptureWorkspaceAsync(workspaceStore, forShutdown || window == closing));
            Guid? active = states.Any(window => window.Id == recentWindow?.WorkspaceId)
                ? recentWindow!.WorkspaceId : states.LastOrDefault()?.Id;
            await workspaceStore.SaveAsync(new(1, active, states.ToArray()));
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
