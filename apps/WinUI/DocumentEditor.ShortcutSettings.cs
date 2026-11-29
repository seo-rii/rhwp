using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private static readonly (string Category, string Action, string Keys)[] EditorShortcuts =
    [
        ("파일", "새 문서", "Ctrl+N"),
        ("파일", "열기", "Ctrl+O"),
        ("파일", "저장", "Ctrl+S"),
        ("파일", "다른 이름으로 저장", "Ctrl+Shift+S"),
        ("파일", "인쇄", "Ctrl+P"),
        ("보기", "도구 모음 접기·펼치기", "Ctrl+F1"),
        ("편집", "실행 취소", "Ctrl+Z"),
        ("편집", "다시 실행", "Ctrl+Shift+Z / Ctrl+Y"),
        ("편집", "잘라내기", "Ctrl+X"),
        ("편집", "복사", "Ctrl+C"),
        ("편집", "붙여넣기", "Ctrl+V"),
        ("편집", "모두 선택", "Ctrl+A"),
        ("편집", "찾기", "Ctrl+F"),
        ("편집", "문서 이력 관리", "Ctrl+Shift+H"),
        ("편집", "바꾸기", "Ctrl+H / Ctrl+F2"),
        ("서식", "진하게", "Ctrl+B"),
        ("서식", "기울임", "Ctrl+I"),
        ("서식", "밑줄", "Ctrl+U"),
        ("서식", "글자 크기 크게", "Ctrl+]"),
        ("서식", "글자 크기 작게", "Ctrl+["),
        ("서식", "문단 양식", "F6"),
        ("서식", "글자 모양", "Alt+L"),
        ("서식", "문단 모양", "Alt+T"),
        ("입력 및 쪽", "문자표", "Alt+F10"),
        ("입력 및 쪽", "쪽 설정", "F7"),
        ("입력 및 쪽", "쪽 나누기", "Ctrl+Enter"),
        ("입력 및 쪽", "단 나누기", "Ctrl+Shift+Enter"),
        ("입력 및 쪽", "수식 삽입 대화상자에서 적용", "Ctrl+Enter"),
        ("보기", "확대", "Ctrl+↑ / Ctrl+→ / Ctrl+Num+"),
        ("보기", "축소", "Ctrl+↓ / Ctrl+← / Ctrl+Num−"),
        ("보기", "100%", "Ctrl+0"),
        ("보기", "전체 화면", "F11"),
        ("표 및 개체", "표의 다음 셀", "Tab"),
        ("표 및 개체", "표의 이전 셀", "Shift+Tab"),
        ("표 및 개체", "표 셀 블록 선택", "F5"),
        ("표 및 개체", "선택한 개체 지우기", "Delete"),
        ("표 및 개체", "표·그림 선택에서 본문으로", "F2 / Esc"),
    ];

    private bool studioShortcutsInitialized;

    private void InitializeStudioShortcuts()
    {
        if (studioShortcutsInitialized)
            return;
        studioShortcutsInitialized = true;

        var paragraphStyles = new KeyboardAccelerator { Key = VirtualKey.F6 };
        paragraphStyles.Invoked += (_, args) =>
        {
            if (ParagraphStyleButton.Visibility != Visibility.Visible || !CanInvokeFormattingAccelerator(ParagraphStyleButton))
                return;
            args.Handled = true;
            OnParagraphStyleClicked(ParagraphStyleButton, new RoutedEventArgs());
        };
        Root.KeyboardAccelerators.Add(paragraphStyles);

        AddFontSizeShortcut(IncreaseFontSizeMenuItem, (VirtualKey)0xDD, "Ctrl+]"); // VK_OEM_6
        AddFontSizeShortcut(DecreaseFontSizeMenuItem, (VirtualKey)0xDB, "Ctrl+["); // VK_OEM_4
    }

    private void AddFontSizeShortcut(MenuFlyoutItem item, VirtualKey key, string label)
    {
        item.KeyboardAcceleratorTextOverride = label;
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = VirtualKeyModifiers.Control };
        accelerator.Invoked += (_, args) =>
        {
            if (!item.IsEnabled || !CanInvokeFormattingAccelerator(ApplyBoldButton))
                return;
            args.Handled = true;
            OnRelativeFontSizeClicked(item, new RoutedEventArgs());
        };
        Root.KeyboardAccelerators.Add(accelerator);
    }

    private static Grid CreateShortcutSettings()
    {
        var search = new TextBox { PlaceholderText = "명령 또는 키 조합 검색" };
        AutomationProperties.SetName(search, "단축키 검색");
        AutomationProperties.SetAutomationId(search, "ShortcutSearch");
        var rows = new StackPanel { Spacing = 8 };
        ScrollViewer list = ScrollSettings(rows);
        AutomationProperties.SetName(list, "단축키 목록");
        AutomationProperties.SetAutomationId(list, "ShortcutList");
        var panel = new Grid { RowSpacing = 4, Children = { search, list } };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition());
        Grid.SetRow(list, 1);

        void Filter()
        {
            string query = search.Text.Trim();
            string keyQuery = query.Replace(" ", "", StringComparison.Ordinal).Replace('−', '-');
            rows.Children.Clear();
            string? currentCategory = null;
            foreach (var (category, action, keys) in EditorShortcuts)
            {
                if (!category.Contains(query, StringComparison.CurrentCultureIgnoreCase) &&
                    !action.Contains(query, StringComparison.CurrentCultureIgnoreCase) &&
                    !keys.Replace(" ", "", StringComparison.Ordinal).Replace('−', '-')
                        .Contains(keyQuery, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (category != currentCategory)
                {
                    TextBlock heading = SettingsHeading(category);
                    heading.Margin = new Thickness(0, currentCategory is null ? 0 : 8, 0, 0);
                    rows.Children.Add(heading);
                    currentCategory = category;
                }
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var keysLabel = new TextBlock { Text = keys, VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(new TextBlock { Text = action, TextWrapping = TextWrapping.Wrap });
                row.Children.Add(keysLabel);
                Grid.SetColumn(keysLabel, 1);
                rows.Children.Add(row);
            }
            if (rows.Children.Count == 0)
                rows.Children.Add(new TextBlock { Text = "검색 결과가 없습니다." });
            if (list.IsLoaded)
                list.ChangeView(null, 0, null, disableAnimation: true);
        }
        search.TextChanged += (_, _) => Filter();
        Filter();
        return panel;
    }
}
