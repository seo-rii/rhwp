using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private const int VisibleRecentDocuments = 8;
    private string[] recentDocumentPaths = [];
    private int recentDocumentsRead;

    private async Task RecordRecentDocumentAsync(string path)
    {
        try
        {
            await RecentDocumentStore.Current.RecordAsync(path);
            await RefreshRecentDocumentsAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Opening and saving succeeded even if the user's history folder is unavailable.
            Debug.WriteLine("Could not update recent documents: " + error.GetType().Name);
        }
    }

    private async void OnRecentDocumentsMenuLoaded(object sender, RoutedEventArgs args) =>
        await RefreshRecentDocumentsAsync();

    private async Task RefreshRecentDocumentsAsync()
    {
        int read = ++recentDocumentsRead;
        try
        {
            string[] paths = await RecentDocumentStore.Current.ListAsync();
            if (!closing && read == recentDocumentsRead && !recentDocumentPaths.SequenceEqual(paths, StringComparer.Ordinal))
                PopulateRecentDocuments(paths);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine("Could not read recent documents: " + error.GetType().Name);
        }
    }

    private void PopulateRecentDocuments(string[] paths)
    {
        recentDocumentPaths = paths;
        RecentDocumentsMenu.IsEnabled = paths.Length > 0 && DocumentActionsAvailable;
        RecentDocumentsMenu.Items.Clear();
        if (paths.Length == 0)
        {
            var empty = new MenuFlyoutItem { Text = "최근 문서 없음", IsEnabled = false };
            AutomationProperties.SetAutomationId(empty, "RecentDocumentsEmpty");
            RecentDocumentsMenu.Items.Add(empty);
            return;
        }

        MenuFlyoutSubItem? more = null;
        for (int index = 0; index < paths.Length; index++)
        {
            if (index == VisibleRecentDocuments)
            {
                more = new MenuFlyoutSubItem { Text = $"최근 문서 더 보기 ({paths.Length - index}개)" };
                AutomationProperties.SetAutomationId(more, "RecentDocumentsMore");
                RecentDocumentsMenu.Items.Add(more);
            }

            string path = paths[index];
            string name = Path.GetFileName(path);
            var item = new MenuFlyoutItem { Text = name, Tag = path };
            AutomationProperties.SetAutomationId(item, $"RecentDocument{index + 1}");
            // Equal filenames can belong to different folders. Reveal the location on demand.
            if (paths.Count(entry => string.Equals(Path.GetFileName(entry), name, StringComparison.OrdinalIgnoreCase)) > 1)
            {
                ToolTipService.SetToolTip(item, path);
                AutomationProperties.SetHelpText(item, path);
            }
            item.Click += OnOpenRecentDocumentClicked;
            (more ?? RecentDocumentsMenu).Items.Add(item);
        }

        RecentDocumentsMenu.Items.Add(new MenuFlyoutSeparator());
        var clear = new MenuFlyoutItem { Text = "최근 문서 목록 지우기" };
        AutomationProperties.SetAutomationId(clear, "ClearRecentDocuments");
        clear.Click += OnClearRecentDocumentsClicked;
        RecentDocumentsMenu.Items.Add(clear);
    }

    private async void OnOpenRecentDocumentClicked(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuFlyoutItem { Tag: string path })
            return;
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || owner is not { } window)
            return;

        // Check the live file before opening a tab or prompting to replace an unsaved document.
        picking = true;
        RefreshButtons();
        try
        {
            FileAttributes attributes = await Task.Run(() => File.GetAttributes(path));
            if ((attributes & FileAttributes.Directory) != 0)
                throw new FileNotFoundException();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            try
            {
                await RecentDocumentStore.Current.RemoveAsync(path);
                await RefreshRecentDocumentsAsync();
                StatusText.Text = $"‘{Path.GetFileName(path)}’ 파일을 찾을 수 없어 최근 문서에서 제거했습니다.";
            }
            catch (Exception storeError) when (storeError is IOException or UnauthorizedAccessException)
            {
                StatusText.Text = "파일을 찾을 수 없으며 최근 문서 목록을 갱신할 수 없습니다.";
            }
            return;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = $"‘{Path.GetFileName(path)}’ 파일에 접근할 수 없습니다. 위치와 권한을 확인하세요.";
            return;
        }
        finally
        {
            picking = false;
            if (!closing)
                RefreshButtons();
        }
        if (!closing && owner == window)
            await window.OpenDocumentAsync(path);
    }

    private async void OnClearRecentDocumentsClicked(object sender, RoutedEventArgs args)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || Root.XamlRoot is null)
            return;

        picking = true;
        RefreshButtons();
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                RequestedTheme = Root.ActualTheme,
                Title = "최근 문서 목록을 지울까요?",
                PrimaryButtonText = "지우기",
                CloseButtonText = "취소",
                DefaultButton = ContentDialogButton.Close,
            };
            AutomationProperties.SetAutomationId(dialog, "ConfirmClearRecentDocuments");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;
            await RecentDocumentStore.Current.ClearAsync();
            await RefreshRecentDocumentsAsync();
            StatusText.Text = "최근 문서 목록을 지웠습니다.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = "최근 문서 목록을 지울 수 없습니다.";
        }
        finally
        {
            picking = false;
            if (!closing)
                RefreshButtons();
        }
    }
}
