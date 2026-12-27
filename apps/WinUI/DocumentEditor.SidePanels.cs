using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private enum EditorSidePanel { Properties, Chat }

    private readonly HashSet<EditorSidePanel> openSidePanels = [];
    private EditorSidePanel? activeSidePanel;
    private bool selectingSidePanel;
    private bool sidePanelResizing;

    partial void ActivateDockedPropertiesPanel() => ShowEditorSidePanel(EditorSidePanel.Properties);

    private void ShowEditorSidePanel(EditorSidePanel panel)
    {
        openSidePanels.Add(panel);
        if (panel == EditorSidePanel.Properties && activeSidePanel == EditorSidePanel.Chat &&
            workspaceBackgroundProperty is { } background && propertyPresentation?.Title == background)
        {
            workspaceBackgroundProperty = null;
            SelectEditorSidePanel(EditorSidePanel.Chat);
        }
        else SelectEditorSidePanel(panel);
    }

    private void CloseEditorSidePanel(EditorSidePanel panel)
    {
        if (!openSidePanels.Remove(panel)) return;
        if (activeSidePanel != panel)
        {
            SelectEditorSidePanel(activeSidePanel);
            return;
        }

        SelectEditorSidePanel(openSidePanels.Count == 0 ? null : openSidePanels.First());
        if (activeSidePanel is null && !closing && IsLoaded && Visibility == Visibility.Visible)
            RestorePageEditFocus();
    }

    private void SelectEditorSidePanel(EditorSidePanel? panel)
    {
        activeSidePanel = panel;
        selectingSidePanel = true;
        try
        {
            if (panel is not null)
            {
                ObjectPropertiesPane.Visibility = panel == EditorSidePanel.Properties ? Visibility.Visible : Visibility.Collapsed;
                LocalAgentChatPane.Visibility = panel == EditorSidePanel.Chat ? Visibility.Visible : Visibility.Collapsed;
            }
            SetChromeVisible(panelSlide, panel is not null);
            SidePanelTabs.Visibility = openSidePanels.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            SidePanelTabs.SelectedItem = panel switch
            {
                EditorSidePanel.Properties => PropertiesPanelTab,
                EditorSidePanel.Chat => ChatPanelTab,
                _ => null,
            };
            UpdateChatPanelVisibility();
            if (panel != EditorSidePanel.Chat) ClearChatPreview();
            if (panel == EditorSidePanel.Chat)
                RefreshLocalAgentChat();
        }
        finally
        {
            selectingSidePanel = false;
        }
    }

    private void OnSidePanelTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (selectingSidePanel || sender.SelectedItem is null) return;
        EditorSidePanel panel = sender.SelectedItem == ChatPanelTab ? EditorSidePanel.Chat : EditorSidePanel.Properties;
        if (openSidePanels.Contains(panel))
            SelectEditorSidePanel(panel);
    }

    private void OnEditorWorkspaceSizeChanged(object sender, SizeChangedEventArgs args) =>
        LayoutSidePanel(sidePanelResizing ? SidePanelDock.Width : preferences.SidePanelWidth);

    private void LayoutSidePanel(double width)
    {
        if (SidePanelDock is null || EditorWorkspace.ActualWidth <= 0) return;
        double available = EditorWorkspace.ActualWidth;
        const double minimumDocumentWidth = 300;
        bool overlay = available < EditorPreferences.MinSidePanelWidth + minimumDocumentWidth;
        double maximum = Math.Min(EditorPreferences.MaxSidePanelWidth, overlay ? available : available - minimumDocumentWidth);
        SidePanelDock.Width = Math.Clamp(width, Math.Min(EditorPreferences.MinSidePanelWidth, maximum), maximum);
        SidePanelSpace.Width = panelSlide.Open && !overlay ? SidePanelDock.Width : 0;
    }

    private void OnSidePanelResizeStarted(object sender, DragStartedEventArgs args) => sidePanelResizing = true;

    private void OnSidePanelResized(object sender, DragDeltaEventArgs args) =>
        LayoutSidePanel(SidePanelDock.Width - args.HorizontalChange);

    private async void OnSidePanelResizeCompleted(object sender, DragCompletedEventArgs args)
    {
        sidePanelResizing = false;
        if (args.Canceled)
            LayoutSidePanel(preferences.SidePanelWidth);
        else
            await SaveSidePanelWidthAsync();
    }

    private async void OnSidePanelResizeKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.Home or VirtualKey.End))
            return;
        args.Handled = true;
        LayoutSidePanel(args.Key switch
        {
            VirtualKey.Home => EditorPreferences.MinSidePanelWidth,
            VirtualKey.End => EditorPreferences.MaxSidePanelWidth,
            VirtualKey.Left => SidePanelDock.Width + 16,
            _ => SidePanelDock.Width - 16,
        });
        await SaveSidePanelWidthAsync();
    }

    private async Task SaveSidePanelWidthAsync()
    {
        double width = Math.Clamp(Math.Round(SidePanelDock.Width), EditorPreferences.MinSidePanelWidth, EditorPreferences.MaxSidePanelWidth);
        if (owner is not null && width != preferences.SidePanelWidth)
            await SaveEditorPreferenceAsync(current => current with { SidePanelWidth = width });
    }

    private async Task SaveEditorPreferenceAsync(Func<EditorPreferences, EditorPreferences> change)
    {
        try
        {
            if (owner is not null) await owner.SavePreferencesAsync(change);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!closing) StatusText.Text = "설정을 저장할 수 없습니다. " + error.Message;
        }
    }
}
