using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private static FrameworkElement CreateExplorerPreviewSettings()
    {
        const string title = "파일 탐색기에서 한글 문서 미리 보기";
        const string help = "HWP 또는 HWPX의 첫 쪽을 세부 정보 창과 파일 축소판에 표시합니다. 미리 보기 창(Alt+P)에서는 첫 쪽을 크게 볼 수 있습니다.";
        var toggle = new ToggleSwitch { Header = title, OffContent = "끔", OnContent = "켬", IsEnabled = false };
        AutomationProperties.SetName(toggle, title);
        AutomationProperties.SetAutomationId(toggle, "ExplorerPreviewEnabled");
        AutomationProperties.SetHelpText(toggle, help);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(status, "ExplorerPreviewStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var repair = new Button { Content = "현재 버전으로 미리 보기 복구", Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(repair, "ExplorerPreviewRepair");
        var panel = new StackPanel
        {
            Spacing = 6,
            Children = { toggle, new TextBlock { Text = help, TextWrapping = TextWrapping.Wrap }, status, repair },
        };

        bool busy = false;
        async Task RefreshAsync(bool? enabled = null)
        {
            if (busy) return;
            busy = true;
            toggle.IsEnabled = repair.IsEnabled = false;
            string? error = null;
            if (enabled.HasValue)
            {
                status.Text = enabled.Value ? "현재 사용자의 미리 보기를 등록하는 중…" : "현재 사용자의 미리 보기 등록을 해제하는 중…";
                try { await Task.Run(() => ExplorerPreviewWindows.SetEnabled(enabled.Value)); }
                catch (Exception ex) { error = "설정을 변경할 수 없습니다. " + ex.Message; }
            }
            try
            {
                ExplorerPreviewState current = await Task.Run(ExplorerPreviewWindows.Read);
                toggle.IsOn = current.Registered;
                status.Text = error is null ? current.Description : error + " " + current.Description;
                repair.Content = "현재 버전으로 미리 보기 복구";
                repair.Visibility = current.NeedsRepair ? Visibility.Visible : Visibility.Collapsed;
                toggle.IsEnabled = true;
            }
            catch (Exception ex)
            {
                status.Text = error ?? "등록 상태를 확인할 수 없습니다. " + ex.Message;
                repair.Content = "등록 상태 다시 확인";
                repair.Visibility = Visibility.Visible;
            }
            finally { repair.IsEnabled = true; busy = false; }
        }
        panel.Loaded += async (_, _) => await RefreshAsync();
        toggle.Toggled += async (_, _) => await RefreshAsync(toggle.IsOn);
        repair.Click += async (_, _) => await RefreshAsync(toggle.IsEnabled ? true : null);
        return panel;
    }
}
