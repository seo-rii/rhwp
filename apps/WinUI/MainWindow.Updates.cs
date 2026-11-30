using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class MainWindow
{
    internal bool InstallerOwns(DownloadedAppUpdate update) => app.InstallerOwns(update);

    internal Task RestartForUpdateAsync(DownloadedAppUpdate update, InstalledAppIdentity identity) =>
        app.RestartForUpdateAsync(update, identity);

    internal bool TrySuspendForUpdate()
    {
        if (managingDocuments || closingWindow) return false;
        managingDocuments = true;
        tabs.IsEnabled = false;
        UpdateTabDragAvailability();
        foreach (TabViewItem item in tabs.TabItems) ((DocumentEditor)item.Tag).SuspendForUpdate(true);
        return true;
    }

    internal async Task<bool> ConfirmUpdateCloseAsync()
    {
        TabViewItem? original = activeTab;
        try
        {
            foreach (TabViewItem tab in tabs.TabItems.Cast<TabViewItem>().ToArray())
            {
                var editor = (DocumentEditor)tab.Tag;
                await editor.PersistAgentConversationAsync();
                if (editor.NeedsVisibleClosePrompt) { Activate(); ShowTab(tab); }
                if (!await editor.CanCloseAsync(keepUnopenedWorkspace: app.Preferences.RestoreWorkspaceOnStartup)) return false;
            }
        }
        finally { ShowTab(original); }

        return true;
    }

    internal void EndUpdateSuspension()
    {
        if (windowClosed) return;
        managingDocuments = false;
        tabs.IsEnabled = true;
        UpdateTabDragAvailability();
        foreach (TabViewItem item in tabs.TabItems) ((DocumentEditor)item.Tag).SuspendForUpdate(false);
    }

    internal async Task CloseForUpdateAsync()
    {
        closingWindow = true;
        var closing = tabs.TabItems.Cast<TabViewItem>().ToArray();
        await Task.WhenAll(closing.Select(tab => ((DocumentEditor)tab.Tag).FinishCloseAsync()));
        foreach (TabViewItem tab in closing) ((DocumentEditor)tab.Tag).DetachFromWindow();
        CloseWindow();
    }
}
