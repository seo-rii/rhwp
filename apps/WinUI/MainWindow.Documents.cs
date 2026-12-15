using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class MainWindow
{
    internal bool HasUnopenedSnapshotToKeep => tabs.TabItems.Cast<TabViewItem>().Any(tab =>
        ((DocumentEditor)tab.Tag).KeepsUnopenedSnapshotOnClose);

    internal bool CanAcceptFileActivation => !managingDocuments && !closingWindow && ActiveEditor is { CanSwitchAway: true };

    internal DocumentEditor AddEditor(WorkspaceTab? workspace = null)
    {
        var editor = new DocumentEditor();
        if (workspace is not null) editor.SetPendingWorkspace(workspace);
        var tab = new TabViewItem
        {
            Header = editor.DocumentTitle,
            IsClosable = true,
            MaxWidth = 240,
            Tag = editor,
        };
        AutomationProperties.SetAutomationId(tab, "DocumentTab");
        AutomationProperties.SetName(tab, editor.DocumentTitle);
        editor.ApplyPreferences(app.Preferences);
        InsertTab(tab, tabs.TabItems.Count);
        return editor;
    }

    // A busy window can decline before opening. A handled request includes a
    // user cancellation or a file error already shown in this window.
    internal async Task<bool> OpenDocumentAsync(string? path, bool pdfEditable = false)
    {
        if (managingDocuments || closingWindow || ActiveEditor is not { CanSwitchAway: true } editor)
            return false;

        managingDocuments = true;
        try
        {
            await editor.RestorePendingWorkspaceAsync();
            await editor.SettleForTabSwitchAsync();
            if (!editor.CanTransferView)
                return false;

            bool inNewTab = editor.HasPendingWorkspace || (app.Preferences.OpenDocumentsInTabs && editor.HasDocument &&
                (path is null || !await editor.IsDisposableBlankAsync()));
            DocumentEditor target = inNewTab ? AddEditor() : editor;
            await target.WaitForLoadedAsync();
            bool handled = true;
            if (path is not null)
            {
                handled = target.CanTransferView;
                if (handled) await target.OpenFileInEditorAsync(path, pdfEditable);
            }
            else if (inNewTab)
                await target.OpenNewDocumentAtStartupAsync();
            else
                await target.ReplaceWithNewDocumentAsync();

            if (inNewTab && !target.HasDocument && FindTab(target) is { } failedTab)
            {
                await target.FinishCloseAsync();
                RemoveTab(failedTab);
                ShowTab(FindTab(editor));
                if (handled) editor.ShowDocumentOpenError(target);
            }
            return handled;
        }
        finally
        {
            managingDocuments = false;
            UpdateTabDragAvailability();
        }
    }

    internal async Task<bool> OpenSnapshotInNewTabAsync(DocumentSnapshot snapshot, string title)
    {
        if (managingDocuments || closingWindow || ActiveEditor is { CanSwitchAway: false })
            return false;
        managingDocuments = true;
        DocumentEditor? previous = ActiveEditor;
        DocumentEditor? restored = null;
        try
        {
            if (previous is not null) await previous.SettleForTabSwitchAsync();
            if (previous is { CanTransferView: false }) return false;
            restored = AddEditor();
            await restored.WaitForLoadedAsync();
            if (await restored.OpenSnapshotInEditorAsync(snapshot, title)) return true;
            if (FindTab(restored) is { } failed) RemoveTab(failed);
            await restored.FinishCloseAsync();
            ShowTab(previous is null ? null : FindTab(previous));
            return false;
        }
        finally
        {
            managingDocuments = false;
            UpdateTabDragAvailability();
        }
    }

    internal Task CloseDocumentAsync(DocumentEditor editor)
    {
        if (managingDocuments || closingWindow || FindTab(editor) is not { } tab)
            return Task.CompletedTask;
        if (!app.Preferences.OpenDocumentsInTabs && tabs.TabItems.Count == 1 && !editor.HasPendingWorkspace)
            return CloseReplacementDocumentAsync(editor);
        return CloseTabAsync(tab);
    }

    private async Task CloseReplacementDocumentAsync(DocumentEditor editor)
    {
        managingDocuments = true;
        try
        {
            await editor.CloseDocumentInEditorAsync();
        }
        finally
        {
            managingDocuments = false;
            UpdateTabDragAvailability();
        }
    }

    private async Task CloseTabAsync(TabViewItem tab)
    {
        if (managingDocuments || closingWindow || !tabs.TabItems.Contains(tab) ||
            ActiveEditor is { CanSwitchAway: false })
            return;

        managingDocuments = true;
        try
        {
            TabViewItem? prior = activeTab;
            if (ActiveEditor is { } editor)
                await editor.SettleForTabSwitchAsync();
            if (ActiveEditor is { CanTransferView: false })
                return;

            var selected = (DocumentEditor)tab.Tag;
            if (selected.NeedsVisibleClosePrompt)
                ShowTab(tab);
            await selected.WaitForLoadedAsync();
            if (!await selected.CanCloseAsync())
            {
                ShowTab(prior);
                return;
            }

            if (activeTab == tab && tabs.TabItems.Count > 1)
            {
                int index = tabs.TabItems.IndexOf(tab);
                TabViewItem next = prior is not null && prior != tab ? prior :
                    (TabViewItem)tabs.TabItems[index + 1 < tabs.TabItems.Count ? index + 1 : index - 1];
                ShowTab(next);
            }
            await selected.FinishCloseAsync();
            RemoveTab(tab);
            await app.SaveWorkspaceAsync();
            if (tabs.TabItems.Count == 0)
                CloseWindow();
        }
        finally
        {
            managingDocuments = false;
            UpdateTabDragAvailability();
        }
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        if (restoreAfterTransferFailure)
        {
            restoreAfterTransferFailure = false;
            AppWindow.Show();
            return;
        }
        if (managingDocuments || closingWindow)
            return;

        closingWindow = true;
        try
        {
            await Task.Yield();
            var tabsToClose = tabs.TabItems.Cast<TabViewItem>().ToArray();
            TabViewItem? original = activeTab;
            // Confirm every document before disposing any worker. Canceling a
            // later prompt keeps all tabs in the window.
            foreach (TabViewItem tab in tabsToClose.OrderBy(tab => tab != original))
            {
                var editor = (DocumentEditor)tab.Tag;
                if (editor.NeedsVisibleClosePrompt)
                    ShowTab(tab);
                await editor.WaitForLoadedAsync();
                if (!await editor.CanCloseAsync(keepUnopenedWorkspace: app.KeepsClosingWorkspace(this)))
                {
                    ShowTab(original);
                    return;
                }
            }

            ShowTab(original);
            if (!await app.SaveWorkspaceAsync(closing: this) && HasUnopenedSnapshotToKeep) return;
            await Task.WhenAll(tabsToClose.Select(tab => ((DocumentEditor)tab.Tag).FinishCloseAsync()));
            foreach (TabViewItem tab in tabsToClose)
                ((DocumentEditor)tab.Tag).DetachFromWindow();
            CloseWindow();
        }
        finally
        {
            closingWindow = false;
            UpdateTabDragAvailability();
        }
    }

    private TabViewItem? FindTab(DocumentEditor editor) =>
        tabs.TabItems.OfType<TabViewItem>().FirstOrDefault(tab => ReferenceEquals(tab.Tag, editor));

    private async void OnTabSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (changingSelection || tabs.SelectedItem is not TabViewItem selected || selected == activeTab)
            return;

        if (app.TabMoveWindow is not null)
        {
            // A reorder removes and reinserts the selected item inside one move event.
            if (activeTab is null || tabs.TabItems.Contains(activeTab))
                PresentTab(selected);
            return;
        }

        if (managingDocuments || closingWindow || ActiveEditor is { CanSwitchAway: false })
        {
            SetSelectedItem(activeTab);
            return;
        }

        managingDocuments = true;
        try
        {
            if (ActiveEditor is { } editor)
                await editor.SettleForTabSwitchAsync();
            if (ActiveEditor is not { CanTransferView: false })
                ShowTab(selected);
            else
                SetSelectedItem(activeTab);
        }
        finally
        {
            managingDocuments = false;
            UpdateTabDragAvailability();
        }
    }

    private void SetSelectedItem(TabViewItem? tab)
    {
        changingSelection = true;
        try
        {
            tabs.SelectedItem = tab;
        }
        finally
        {
            changingSelection = false;
        }
    }

    private void ShowTab(TabViewItem? tab)
    {
        SetSelectedItem(tab);
        PresentTab(tab);
    }

    private void PresentTab(TabViewItem? tab)
    {
        if (activeTab == tab)
            return;

        DocumentEditor? previous = ActiveEditor;
        previous?.SuspendView();
        activeTab = tab;

        if (ActiveEditor is not { } editor)
        {
            if (previous is not null)
                previous.Visibility = Visibility.Collapsed;
            menuHost.Child = null;
            Title = "RHWP";
            return;
        }

        menuHost.Child = editor.GetTitleBarContent(hasBackdrop);
        editor.Visibility = Visibility.Visible;
        editor.SetWindowActivation(windowActive);
        editor.ResumeView(restoreFocus: tab!.FocusState != FocusState.Keyboard);
        // Keep a painted editor beneath the incoming page during its layout pass.
        if (previous is not null)
            previous.Visibility = Visibility.Collapsed;
        UpdateTitle(editor);
        if (!restoringWorkspaceWindow) _ = editor.RestorePendingWorkspaceAsync();
    }

    private void InsertTab(TabViewItem tab, int index)
    {
        var editor = (DocumentEditor)tab.Tag;
        editor.AttachToWindow(this);
        editor.ApplyMemoryPressure(app.MemoryConstrained);
        changingSelection = true;
        try
        {
            tabs.TabItems.Insert(index, tab);
            editorHost.Children.Add(editor);
        }
        finally
        {
            changingSelection = false;
        }
        UpdateTabStrip();
        ShowTab(tab);
    }

    private void RemoveTab(TabViewItem tab)
    {
        int index = tabs.TabItems.IndexOf(tab);
        changingSelection = true;
        try
        {
            tabs.TabItems.RemoveAt(index);
        }
        finally
        {
            changingSelection = false;
        }
        if (activeTab == tab)
            ShowTab(tabs.TabItems.Count > 0 ? (TabViewItem)tabs.TabItems[Math.Min(index, tabs.TabItems.Count - 1)] : null);
        var editor = (DocumentEditor)tab.Tag;
        editorHost.Children.Remove(editor);
        editor.DetachFromWindow();
        UpdateTabStrip();
    }

    private void UpdateTabStrip()
    {
        tabs.Visibility = app.Preferences.OpenDocumentsInTabs || tabs.TabItems.Count > 1 || showingTearOutStrip
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateHeaderLayout();
        UpdateTabDragAvailability();
    }

    internal void FinishWindowMove()
    {
        if (tabs.TabItems.Count == 0)
        {
            CloseWindow();
            return;
        }
        if (restoreAfterTransferFailure && !AppWindow.IsVisible)
            AppWindow.Show();
        showingTearOutStrip = false;
        UpdateTabStrip();
    }
}
