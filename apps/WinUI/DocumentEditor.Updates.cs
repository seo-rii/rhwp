using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private bool updateSuspended;
    internal void SuspendForUpdate(bool value)
    {
        updateSuspended = value;
        IsEnabled = !value;
        DocumentMenuBar.IsEnabled = !value;
        foreach (var accelerator in Root.KeyboardAccelerators) accelerator.IsEnabled = !value && suspendedView is null;
    }

    private static readonly HttpClient UpdateHttp = AppUpdateService.CreateClient();
    private AppUpdateRelease? offeredUpdate;
    private DownloadedAppUpdate? downloadedUpdate;
    private InstalledAppIdentity? requestedUpdateIdentity;
    private CancellationTokenSource? updateRequest;

    private FrameworkElement CreateUpdateSettings(CancellationToken lifetime, Action requestClose)
    {
        var identity = AppUpdateWindows.InstalledIdentity();
        var check = new Button { Content = "업데이트 확인" };
        var download = new Button { Content = "다운로드", IsEnabled = identity is not null && offeredUpdate is not null && downloadedUpdate is null };
        var install = new Button { Content = "다시 시작하여 설치", IsEnabled = identity is not null && downloadedUpdate is not null };
        var cancel = new Button { Content = "취소", IsEnabled = false };
        var status = new TextBlock { Text = AppUpdateWindows.LastResult() ?? "업데이트를 확인할 수 있습니다.", TextWrapping = TextWrapping.Wrap };
        var progress = new ProgressBar { Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(check, "CheckForUpdates");
        AutomationProperties.SetAutomationId(download, "DownloadUpdate");
        AutomationProperties.SetAutomationId(install, "RestartForUpdate");
        AutomationProperties.SetAutomationId(cancel, "CancelUpdate");
        AutomationProperties.SetAutomationId(status, "AppUpdateStatus");
        AutomationProperties.SetAutomationId(progress, "AppUpdateProgress");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { check, download, cancel } };
        var panel = new StackPanel { Spacing = 12, Children =
        {
            SettingsHeading("앱 업데이트"),
            new TextBlock { Text = identity is null ? "포터블 또는 스토어 관리 설치입니다. 자동 설치는 신뢰할 수 있는 MSIX 설치판에서 사용할 수 있습니다."
                : $"현재 버전 {identity.Version}\n게시자: {identity.Publisher}", TextWrapping = TextWrapping.Wrap },
            actions, progress, status, install,
            new HyperlinkButton { Content = "공식 배포 페이지", NavigateUri = new Uri("https://github.com/edwardkim/rhwp/releases") },
        } };
        async Task RunAsync(Func<AppUpdateService, CancellationToken, Task> action)
        {
            if (updateRequest is not null) return;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            updateRequest = request;
            check.IsEnabled = download.IsEnabled = install.IsEnabled = false;
            cancel.IsEnabled = true;
            progress.Visibility = Visibility.Visible;
            progress.IsIndeterminate = true;
            try { await action(new AppUpdateService(UpdateHttp), request.Token); }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { status.Text = "업데이트 작업을 취소했습니다."; }
            catch (OperationCanceledException) { status.Text = "업데이트 서버 응답 시간이 초과되었습니다. 다시 시도하세요."; }
            catch (Exception error) { status.Text = "업데이트를 진행할 수 없습니다. " + error.Message; }
            finally
            {
                updateRequest = null;
                progress.Visibility = Visibility.Collapsed;
                cancel.IsEnabled = false;
                check.IsEnabled = true;
                download.IsEnabled = identity is not null && offeredUpdate is not null && downloadedUpdate is null;
                install.IsEnabled = identity is not null && downloadedUpdate is not null;
            }
        }
        check.Click += async (_, _) => await RunAsync(async (service, token) =>
        {
            status.Text = "배포 정보를 확인하는 중…";
            offeredUpdate = await service.FindLatestAsync(identity?.Version ?? new Version(0, 0, 0, 0), token);
            if (downloadedUpdate is { } old && old.Release != offeredUpdate) ForgetDownloadedUpdate();
            status.Text = offeredUpdate is { } latest ? $"새 버전 {latest.Version} · {latest.Bytes / 1048576.0:F1} MB"
                : "배포된 새 WinUI 설치 패키지가 없습니다.";
        });
        download.Click += async (_, _) => await RunAsync(async (service, token) =>
        {
            if (offeredUpdate is not { } release || identity is null) return;
            status.Text = "업데이트 다운로드 중…";
            var report = new Progress<AppUpdateProgress>(value =>
            {
                progress.IsIndeterminate = false;
                progress.Value = 100.0 * value.Bytes / value.Total;
                status.Text = $"다운로드 중 {value.Bytes / 1048576.0:F1} / {value.Total / 1048576.0:F1} MB";
            });
            string directory = Path.Combine(AppUpdateWindows.DirectoryPath, Guid.NewGuid().ToString("N"));
            DownloadedAppUpdate prepared = await service.DownloadAsync(release, identity, directory, report, token);
            status.Text = "서명과 게시자를 확인하는 중…";
            progress.IsIndeterminate = true;
            try { await AppUpdateWindows.VerifyDownloadAsync(prepared, identity, token); }
            catch
            {
                try { File.Delete(prepared.Path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
            downloadedUpdate = prepared;
            status.Text = "다운로드와 서명 확인을 마쳤습니다. 다시 시작하면 문서 저장 여부를 확인한 뒤 설치합니다.";
        });
        cancel.Click += (_, _) => updateRequest?.Cancel();
        install.Click += (_, _) =>
        {
            if (downloadedUpdate is null || identity is null) return;
            requestedUpdateIdentity = identity;
            requestClose();
        };
        return ScrollSettings(panel);
    }

    private void ForgetDownloadedUpdate()
    {
        if (downloadedUpdate is not { } update) return;
        downloadedUpdate = null;
        if (owner?.InstallerOwns(update) == true) return;
        try
        {
            File.Delete(update.Path);
            Directory.Delete(Path.GetDirectoryName(update.Path)!, recursive: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Debug.WriteLine(error); }
    }

    private async Task CompleteRequestedUpdateAsync()
    {
        if (requestedUpdateIdentity is not { } identity || downloadedUpdate is not { } update) return;
        requestedUpdateIdentity = null;
        try { await OwnerWindow.RestartForUpdateAsync(update, identity); }
        catch (Exception error)
        {
            if (error is InvalidDataException) ForgetDownloadedUpdate();
            StatusText.Text = "업데이트를 설치할 수 없습니다. " + error.Message;
        }
    }
}
