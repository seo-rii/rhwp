using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private EditorPreferences preferences = EditorPreferences.Default;
    private LocalAgentProvider PreferredLocalAgent => preferences.DefaultAgent;

    private void ApplyEditorPreferences(EditorPreferences updated)
    {
        preferences = updated;
        InitializeStudioShortcuts();
        UpdateEditorToolbar(updated);
        if (!sidePanelResizing)
            LayoutSidePanel(updated.SidePanelWidth);
        ElementTheme theme = updated.Theme switch
        {
            EditorTheme.Light => ElementTheme.Light,
            EditorTheme.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        if (RequestedTheme != theme)
            RequestedTheme = theme;
    }

    internal void ApplyPreferences(EditorPreferences updated)
    {
        bool autoSaveChanged = updated.AutoSaveOriginal != preferences.AutoSaveOriginal ||
            updated.AutoSaveIntervalMinutes != preferences.AutoSaveIntervalMinutes;
        bool recoveryChanged = updated.RecoveryEnabled != preferences.RecoveryEnabled ||
            updated.RecoveryIntervalMinutes != preferences.RecoveryIntervalMinutes ||
            updated.IdleSaveEnabled != preferences.IdleSaveEnabled ||
            updated.IdleDelaySeconds != preferences.IdleDelaySeconds;
        if (preferences.SmoothKeyboardNavigation && !updated.SmoothKeyboardNavigation)
            CancelKeyboardNavigation();
        ApplyEditorPreferences(updated);
        if (autoSaveChanged)
        {
            StopOriginalAutoSave();
            ScheduleOriginalAutoSave();
        }
        if (recoveryChanged && !closing)
            RefreshRecoverySchedule();
    }

    private async void OnSettingsClicked(object sender, RoutedEventArgs args)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable)
            return;

        editorBusy = true;
        RefreshButtons();
        using var settingsLifetime = new CancellationTokenSource();
        try
        {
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
            var objectProperties = new ComboBox
            {
                Header = "개체 속성 표시", HorizontalAlignment = HorizontalAlignment.Stretch,
                Items = { "오른쪽 패널", "별도 창" }, SelectedIndex = (int)preferences.ObjectProperties,
            };
            AutomationProperties.SetAutomationId(objectProperties, "ObjectPropertiesPresentation");
            var openDocumentsInTabs = new CheckBox
            {
                Content = "새 문서와 열기를 탭에서 실행",
                IsChecked = preferences.OpenDocumentsInTabs,
            };
            AutomationProperties.SetAutomationId(openDocumentsInTabs, "OpenDocumentsInTabs");
            var tabPlacement = new ComboBox
            {
                Header = "문서 탭 위치", HorizontalAlignment = HorizontalAlignment.Stretch,
                Items = { "상단 메뉴 옆", "상단 메뉴 아래" }, SelectedIndex = (int)preferences.TabPlacement,
            };
            AutomationProperties.SetAutomationId(tabPlacement, "DocumentTabPlacement");
            var restoreWorkspace = new CheckBox
            {
                Content = "다시 시작할 때 창과 문서 탭 복원",
                IsChecked = preferences.RestoreWorkspaceOnStartup,
            };
            AutomationProperties.SetAutomationId(restoreWorkspace, "RestoreWorkspaceOnStartup");
            var general = new StackPanel
            {
                Spacing = 16, Children = { theme, provider, objectProperties, openDocumentsInTabs, tabPlacement, restoreWorkspace },
            };

            var smoothNavigation = new CheckBox
            {
                Content = "커서와 키보드로 화면을 부드럽게 이동",
                IsChecked = preferences.SmoothKeyboardNavigation,
            };
            AutomationProperties.SetAutomationId(smoothNavigation, "SmoothKeyboardNavigation");
            general.Children.Add(smoothNavigation);

            var showRecent = new CheckBox { Content = "최근에 사용한 글꼴 보이기", IsChecked = preferences.ShowRecentFonts };
            AutomationProperties.SetAutomationId(showRecent, "ShowRecentFonts");
            ComboBox recentCount = new()
            {
                Header = "표시할 글꼴 수", IsEnabled = preferences.ShowRecentFonts,
                ItemsSource = Enumerable.Range(1, EditorPreferences.MaxRecentFonts).ToArray(),
                SelectedIndex = preferences.RecentFontCount - 1,
            };
            AutomationProperties.SetAutomationId(recentCount, "RecentFontCount");
            showRecent.Checked += (_, _) => recentCount.IsEnabled = true;
            showRecent.Unchecked += (_, _) => recentCount.IsEnabled = false;
            var fontSets = preferences.FontSets.ToList();
            async void SaveFontSets()
            {
                var value = fontSets.ToArray();
                await SaveEditorPreferenceAsync(current => current with { FontSets = value });
            }
            var fonts = new StackPanel
            {
                Spacing = 12,
                Children = { showRecent, recentCount, CreateFontSetSettings(fontSets, SaveFontSets), CreateInstalledFontSettings() },
            };

            var files = new StackPanel { Spacing = 12 };
            files.Children.Add(CreateExplorerPreviewSettings());
            files.Children.Add(SettingsHeading("문서 저장"));
            var autoSave = new CheckBox { Content = "편집한 원본 문서 자동 저장", IsChecked = preferences.AutoSaveOriginal };
            NumberBox autoInterval = AddRecoverySetting(files, autoSave, "AutoSaveOriginal",
                "자동 저장 간격(분)", "AutoSaveIntervalMinutes", preferences.AutoSaveIntervalMinutes,
                EditorPreferences.MinRecoveryIntervalMinutes, EditorPreferences.MaxRecoveryIntervalMinutes);
            files.Children.Add(new TextBlock
            {
                Text = "자동 저장할 때 바로 전 버전을 문서와 같은 폴더에 .bak 파일로 보관합니다.",
                TextWrapping = TextWrapping.Wrap,
            });
            var manualBackup = new CheckBox { Content = "수동 저장할 때도 .bak 파일 만들기", IsChecked = preferences.BackupOnManualSave };
            AutomationProperties.SetAutomationId(manualBackup, "BackupOnManualSave");
            files.Children.Add(manualBackup);
            files.Children.Add(SettingsHeading("복구용 자동 저장"));
            files.Children.Add(new TextBlock
            {
                Text = "앱이 예기치 않게 종료되면 복구용 사본에서 편집을 이어갈 수 있습니다.",
                TextWrapping = TextWrapping.Wrap,
            });
            var recoveryEnabled = new CheckBox { Content = "정해진 간격으로 복구용 사본 저장", IsChecked = preferences.RecoveryEnabled };
            var idleEnabled = new CheckBox { Content = "편집이 멈추면 복구용 사본 저장", IsChecked = preferences.IdleSaveEnabled };
            NumberBox recoveryInterval = AddRecoverySetting(files, recoveryEnabled, "RecoveryEnabled",
                "저장 간격(분)", "RecoveryIntervalMinutes", preferences.RecoveryIntervalMinutes,
                EditorPreferences.MinRecoveryIntervalMinutes, EditorPreferences.MaxRecoveryIntervalMinutes);
            NumberBox idleDelay = AddRecoverySetting(files, idleEnabled, "IdleSaveEnabled",
                "대기 시간(초)", "IdleDelaySeconds", preferences.IdleDelaySeconds,
                EditorPreferences.MinIdleDelaySeconds, EditorPreferences.MaxIdleDelaySeconds);

            var tabs = new Pivot();
            AddSettingsTab(tabs, "일반", "SettingsGeneralTab", ScrollSettings(general));
            AddSettingsTab(tabs, "글꼴", "SettingsFontsTab", ScrollSettings(fonts));
            AddSettingsTab(tabs, "파일", "SettingsFilesTab", ScrollSettings(files));
            AddSettingsTab(tabs, "단축키", "SettingsShortcutsTab", CreateShortcutSettings());
            AddSettingsTab(tabs, "업데이트", "SettingsUpdatesTab", CreateUpdateSettings(settingsLifetime.Token, settingsLifetime.Cancel));

            void ObserveChoice(ComboBox choice, Func<EditorPreferences, int, EditorPreferences> change)
            {
                choice.SelectionChanged += async (_, _) =>
                {
                    int value = choice.SelectedIndex;
                    if (value >= 0) await SaveEditorPreferenceAsync(current => change(current, value));
                };
            }
            void ObserveToggle(CheckBox box, Func<EditorPreferences, bool, EditorPreferences> change)
            {
                async void Changed(object sender, RoutedEventArgs args)
                {
                    bool value = box.IsChecked == true;
                    await SaveEditorPreferenceAsync(current => change(current, value));
                }
                box.Checked += Changed;
                box.Unchecked += Changed;
            }
            void ObserveNumber(NumberBox field, Func<EditorPreferences, int, EditorPreferences> change)
            {
                field.ValueChanged += async (_, args) =>
                {
                    if (!double.IsFinite(args.NewValue)) return;
                    int value = (int)Math.Clamp(Math.Round(args.NewValue, MidpointRounding.AwayFromZero), field.Minimum, field.Maximum);
                    await SaveEditorPreferenceAsync(current => change(current, value));
                };
            }

            ObserveChoice(theme, (s, v) => s with { Theme = (EditorTheme)v });
            ObserveChoice(provider, (s, v) => s with { DefaultAgent = (LocalAgentProvider)v });
            ObserveChoice(objectProperties, (s, v) => s with { ObjectProperties = (ObjectPropertiesPresentation)v });
            ObserveChoice(tabPlacement, (s, v) => s with { TabPlacement = (DocumentTabPlacement)v });
            ObserveChoice(recentCount, (s, v) => s with { RecentFontCount = v + 1 });
            ObserveToggle(openDocumentsInTabs, (s, v) => s with { OpenDocumentsInTabs = v });
            ObserveToggle(restoreWorkspace, (s, v) => s with { RestoreWorkspaceOnStartup = v });
            ObserveToggle(smoothNavigation, (s, v) => s with { SmoothKeyboardNavigation = v });
            ObserveToggle(showRecent, (s, v) => s with { ShowRecentFonts = v });
            ObserveToggle(autoSave, (s, v) => s with { AutoSaveOriginal = v });
            ObserveToggle(manualBackup, (s, v) => s with { BackupOnManualSave = v });
            ObserveToggle(recoveryEnabled, (s, v) => s with { RecoveryEnabled = v });
            ObserveToggle(idleEnabled, (s, v) => s with { IdleSaveEnabled = v });
            ObserveNumber(autoInterval, (s, v) => s with { AutoSaveIntervalMinutes = v });
            ObserveNumber(recoveryInterval, (s, v) => s with { RecoveryIntervalMinutes = v });
            ObserveNumber(idleDelay, (s, v) => s with { IdleDelaySeconds = v });

            await PropertyWindow.ShowAsync(OwnerWindow, "설정", tabs, apply: null, height: 500, cancellation: settingsLifetime.Token);
        }
        catch (Exception error)
        {
            if (!closing)
                StatusText.Text = "설정을 열거나 저장할 수 없습니다. " + error.Message;
        }
        finally
        {
            settingsLifetime.Cancel();
            editorBusy = false;
            if (!closing)
            {
                RefreshButtons();
                RestorePageEditFocus();
            }
        }
        await CompleteRequestedUpdateAsync();
    }

    private static TextBlock SettingsHeading(string text)
    {
        var heading = new TextBlock { Text = text, FontWeight = FontWeights.SemiBold };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        return heading;
    }

    private static void AddSettingsTab(Pivot tabs, string title, string id, FrameworkElement content)
    {
        var tab = new PivotItem { Header = title, Content = content, Margin = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        AutomationProperties.SetName(tab, title);
        AutomationProperties.SetAutomationId(tab, id);
        tabs.Items.Add(tab);
    }

    private static ScrollViewer ScrollSettings(FrameworkElement content) => new()
    {
        Content = content,
        Padding = new Thickness(0, 10, 8, 8),
        HorizontalScrollMode = ScrollMode.Disabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };

    private static NumberBox AddRecoverySetting(StackPanel panel, CheckBox enabled, string enabledId,
        string title, string id, int value, int min, int max)
    {
        var time = new NumberBox
        {
            Header = title, Value = value, Minimum = min, Maximum = max, Width = 160,
            HorizontalAlignment = HorizontalAlignment.Left, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            IsEnabled = enabled.IsChecked == true, Margin = new Thickness(28, 0, 0, 0),
        };
        AutomationProperties.SetAutomationId(enabled, enabledId);
        AutomationProperties.SetAutomationId(time, id);
        enabled.Checked += (_, _) => time.IsEnabled = true;
        enabled.Unchecked += (_, _) => time.IsEnabled = false;
        panel.Children.Add(enabled);
        panel.Children.Add(time);
        return time;
    }
}
