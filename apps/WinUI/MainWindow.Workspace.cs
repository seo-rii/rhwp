using System.Diagnostics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace Rhwp.WinUI;

public sealed partial class MainWindow
{
    internal Guid WorkspaceId { get; private set; } = Guid.NewGuid();
    internal Guid? ActiveWorkspaceTabId => ActiveEditor?.WorkspaceId;
    private bool restoringWorkspaceWindow;
    internal bool HasWorkspaceTabs => tabs.TabItems.Count != 0;
    internal bool CanCheckpointWorkspace => !closingWindow && !managingDocuments &&
        tabs.TabItems.Cast<TabViewItem>().All(tab => ((DocumentEditor)tab.Tag).CanCheckpointWorkspace);

    internal Task<DocumentSnapshot> LoadWorkspaceSnapshotAsync(WorkspaceSnapshot snapshot) =>
        app.LoadWorkspaceSnapshotAsync(snapshot);

    internal async Task<WorkspaceWindow> CaptureWorkspaceAsync(WorkspaceStore store, bool forClose)
    {
        var saved = new List<WorkspaceTab>();
        foreach (TabViewItem tab in tabs.TabItems.Cast<TabViewItem>().ToArray())
            if (await ((DocumentEditor)tab.Tag).CaptureWorkspaceAsync(store, forClose) is { } captured)
                saved.Add(captured);
        PointInt32 point = AppWindow.Position;
        SizeInt32 size = AppWindow.Size;
        string presentation = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen ? "fullscreen" :
            AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized } ? "maximized" : "normal";
        Guid? active = saved.Any(tab => tab.Id == ActiveEditor?.WorkspaceId)
            ? ActiveEditor!.WorkspaceId : saved.LastOrDefault()?.Id;
        return new(WorkspaceId, point.X, point.Y, Math.Max(1, size.Width), Math.Max(1, size.Height), presentation, active, saved.ToArray());
    }

    internal async Task RestoreWorkspaceAsync(WorkspaceWindow state)
    {
        WorkspaceId = state.Id;
        restoringWorkspaceWindow = true;
        try
        {
            foreach (WorkspaceTab tab in state.Tabs) AddEditor(tab);
            ShowTab(tabs.TabItems.Cast<TabViewItem>().FirstOrDefault(tab =>
                ((DocumentEditor)tab.Tag).WorkspaceId == state.ActiveTab) ?? tabs.TabItems.Cast<TabViewItem>().FirstOrDefault());
            RestoreWindowPlacement(state);
            Activate();
            if (ActiveEditor is { } editor) await editor.RestorePendingWorkspaceAsync();
        }
        finally { restoringWorkspaceWindow = false; }
    }

    private void RestoreWindowPlacement(WorkspaceWindow state)
    {
        try
        {
            var saved = new RectInt32(state.X, state.Y, state.Width, state.Height);
            if (DisplayArea.GetFromRect(saved, DisplayAreaFallback.Nearest) is not { } display) return;
            RectInt32 screen = display.OuterBounds, work = display.WorkArea;
            var rect = WorkspaceWindowPlacement.FitToDisplay(new(saved.X, saved.Y, saved.Width, saved.Height),
                new(screen.X, screen.Y, screen.Width, screen.Height), new(work.X, work.Y, work.Width, work.Height));
            if (rect is not { } bounds) return;
            AppWindow.MoveAndResize(new RectInt32(bounds.X, bounds.Y, bounds.Width, bounds.Height));
            if (state.Presentation == "fullscreen") AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            else if (state.Presentation == "maximized" && AppWindow.Presenter is OverlappedPresenter presenter) presenter.Maximize();
        }
        catch (Exception error)
        {
            // A display or presenter can disappear between the query and the move.
            // The document can still open at the position assigned by Windows.
            Debug.WriteLine(error);
        }
    }
}
