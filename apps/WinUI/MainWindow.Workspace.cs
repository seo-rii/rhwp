using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace Rhwp.WinUI;

public sealed partial class MainWindow
{
    internal Guid WorkspaceId { get; private set; } = Guid.NewGuid();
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
            var area = DisplayArea.GetFromPoint(new(state.X, state.Y), DisplayAreaFallback.Nearest).WorkArea;
            int width = Math.Clamp(state.Width, Math.Min(480, area.Width), area.Width);
            int height = Math.Clamp(state.Height, Math.Min(320, area.Height), area.Height);
            int x = Math.Clamp(state.X, area.X, area.X + area.Width - width);
            int y = Math.Clamp(state.Y, area.Y, area.Y + area.Height - height);
            AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
            if (state.Presentation == "fullscreen") AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            else if (state.Presentation == "maximized" && AppWindow.Presenter is OverlappedPresenter presenter) presenter.Maximize();
            Activate();
            if (ActiveEditor is { } editor) await editor.RestorePendingWorkspaceAsync();
        }
        finally { restoringWorkspaceWindow = false; }
    }
}
