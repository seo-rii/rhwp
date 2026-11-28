using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class MainWindow
{
    private EditorPreferences preferences = EditorPreferences.Default;
    private LocalAgentProvider PreferredLocalAgent => preferences.DefaultAgent;

    private void ApplyEditorPreferences(EditorPreferences updated)
    {
        preferences = updated;
        ElementTheme theme = updated.Theme switch
        {
            EditorTheme.Light => ElementTheme.Light,
            EditorTheme.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        if (Root.RequestedTheme != theme)
            Root.RequestedTheme = theme;
    }

    private async void OnSettingsClicked(object sender, RoutedEventArgs args)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable)
            return;

        var theme = new ComboBox
        {
            Header = "화면 테마", HorizontalAlignment = HorizontalAlignment.Stretch,
            Items = { "시스템 설정 따름", "밝게", "어둡게" }, SelectedIndex = (int)preferences.Theme,
        };
        var provider = new ComboBox
        {
            Header = "기본 AI 도구", HorizontalAlignment = HorizontalAlignment.Stretch,
            Items = { "Codex CLI", "Claude Code" }, SelectedIndex = (int)preferences.DefaultAgent,
        };
        AutomationProperties.SetAutomationId(theme, "EditorTheme");
        AutomationProperties.SetAutomationId(provider, "DefaultLocalAgent");
        var fields = new StackPanel { Spacing = 16, Children = { theme, provider } };

        editorBusy = true;
        RefreshButtons();
        try
        {
            EditorPreferences? proposed = null;
            bool CaptureSettings()
            {
                if (theme.SelectedIndex < 0 || provider.SelectedIndex < 0)
                    return false;
                proposed = new((EditorTheme)theme.SelectedIndex, (LocalAgentProvider)provider.SelectedIndex);
                return true;
            }

            if (!await PropertyWindow.ShowAsync(this, "설정", fields,
                    CaptureSettings, height: 258) || closing || proposed is null)
                return;

            await proposed.SaveAsync();
            if (!closing)
                ApplyEditorPreferences(proposed);
        }
        catch (Exception error)
        {
            if (!closing)
                StatusText.Text = "설정을 저장할 수 없습니다. " + error.Message;
        }
        finally
        {
            editorBusy = false;
            if (!closing)
            {
                RefreshButtons();
                RestorePageEditFocus();
            }
        }
    }
}
