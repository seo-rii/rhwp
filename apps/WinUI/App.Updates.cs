using System.Diagnostics;

namespace Rhwp.WinUI;

public partial class App
{
    private bool installingUpdate;
    private bool updateHandoff;
    private DownloadedAppUpdate? installingPackage;

    internal async Task RestartForUpdateAsync(DownloadedAppUpdate update, InstalledAppIdentity identity)
    {
        if (installingUpdate) throw new InvalidOperationException("다른 창에서 업데이트 설치를 준비하고 있습니다.");
        installingUpdate = true;
        var reserved = new List<MainWindow>();
        MainWindow? originalActive = recentWindow;
        try
        {
            if (AppUpdateWindows.InstalledIdentity() != identity)
                throw new InvalidOperationException("현재 설치 정보가 변경되었습니다. 업데이트를 다시 확인하세요.");
            foreach (var window in windows.Where(window => !window.IsEmptyTearOutWindow))
            {
                if (!window.TrySuspendForUpdate())
                    throw new InvalidOperationException("다른 창에서 문서 작업을 마친 후 다시 시도하세요.");
                reserved.Add(window);
            }
            foreach (MainWindow window in reserved)
                if (!await window.ConfirmUpdateCloseAsync()) return;
            await AppUpdateWindows.VerifyDownloadAsync(update, identity, CancellationToken.None);
            lock (launchGate)
            {
                // Allow an Explorer launch during save prompts; its new document must get its own close decision.
                if (pendingLaunches != 0 || windows.Any(window => !window.IsEmptyTearOutWindow && !reserved.Contains(window)))
                    throw new InvalidOperationException("새 문서 창이 열렸습니다. 문서를 확인한 뒤 업데이트를 다시 시작하세요.");
                updateHandoff = true;
            }
            if (originalActive is not null && windows.Contains(originalActive)) recentWindow = originalActive;
            await SaveWorkspaceAsync(forShutdown: true);
            using Process installer = await AppUpdateWindows.StartInstallerAsync(update, identity, CancellationToken.None);
            installingPackage = update;
            await Task.WhenAll(reserved.Select(window => window.CloseForUpdateAsync()));
        }
        finally
        {
            lock (launchGate) updateHandoff = false;
            installingPackage = null;
            foreach (MainWindow window in reserved) window.EndUpdateSuspension();
            installingUpdate = false;
        }
    }

    internal bool InstallerOwns(DownloadedAppUpdate update) => installingPackage == update;
}
