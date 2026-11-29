using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class MainWindow
{
    internal bool CanAcceptFileActivation => !managingDocuments && !closingWindow && ActiveEditor is { CanSwitchAway: true };

    internal DocumentEditor AddEditor()
    {
        var editor = new DocumentEditor();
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

    internal async Task OpenDocumentAsync(string? path)
    {
        if (managingDocuments || closingWindow || ActiveEditor is not { CanSwitchAway: true } editor)
            return;

        managingDocuments = true;
        try
        {
            await editor.SettleForTabSwitchAsync();
            if (!editor.CanTransferView)
                return;

            bool inNewTab = app.Preferences.OpenDocumentsInTabs && editor.HasDocument &&
                (path is null || !await editor.IsDisposableBlankAsync());
            DocumentEditor target = inNewTab ? AddEditor() : editor;
            await target.WaitForLoadedAsync();
            if (path is not null)
                await target.OpenFileInEditorAsync(path);
            else if (inNewTab)
                await target.OpenNewDocumentAtStartupAsync();
            else
                await target.ReplaceWithNewDocumentAsync();

            if (inNewTab && !target.HasDocument && FindTab(target) is { } failedTab)
            {
                await target.FinishCloseAsync();
                RemoveTab(failedTab);
                ShowTab(FindTab(editor));
                editor.ShowDocumentOpenError(target);
            }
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
        if (!app.Preferences.OpenDocumentsInTabs && tabs.TabItems.Count == 1)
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

            ShowTab(tab);
            var selected = (DocumentEditor)tab.Tag;
            await selected.WaitForLoadedAsync();
            if (!await selected.CanCloseAsync())
            {
                ShowTab(prior);
                return;
            }

            await selected.FinishCloseAsync();
            RemoveTab(tab);
            if (tabs.TabItems.Count == 0)
                CloseWindow();
            else if (prior != tab)
                ShowTab(prior);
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
                ShowTab(tab);
                var editor = (DocumentEditor)tab.Tag;
                await editor.WaitForLoadedAsync();
                if (!await editor.CanCloseAsync())
                {
                    ShowTab(original);
                    return;
                }
            }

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

        if (ActiveEditor is { } previous)
        {
            previous.SuspendView();
            previous.Visibility = Visibility.Collapsed;
        }
        activeTab = tab;

        if (ActiveEditor is not { } editor)
        {
            menuHost.Child = null;
            Title = "RHWP";
            return;
        }

        menuHost.Child = editor.GetTitleBarContent(hasBackdrop);
        editor.Visibility = Visibility.Visible;
        editor.SetWindowActivation(windowActive);
        editor.ResumeView(restoreFocus: tab!.FocusState != FocusState.Keyboard);
        UpdateTitle(editor);
    }

    private void InsertTab(TabViewItem tab, int index)
    {
        var editor = (DocumentEditor)tab.Tag;
        editor.AttachToWindow(this);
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
        if (activeTab == tab)
            PresentTab(null);

        changingSelection = true;
        try
        {
            tabs.TabItems.RemoveAt(index);
        }
        finally
        {
            changingSelection = false;
        }
        var editor = (DocumentEditor)tab.Tag;
        editorHost.Children.Remove(editor);
        editor.DetachFromWindow();
        UpdateTabStrip();
        if (activeTab is null && tabs.TabItems.Count != 0)
            ShowTab((TabViewItem)tabs.TabItems[Math.Min(index, tabs.TabItems.Count - 1)]);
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
