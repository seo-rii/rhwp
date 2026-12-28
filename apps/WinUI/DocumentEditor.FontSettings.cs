using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private static StackPanel CreateFontSetSettings(List<EditorFontSet> customSets, Action changed)
    {
        var list = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(list, "대표 글꼴 목록");
        AutomationProperties.SetAutomationId(list, "FontSetList");
        var add = new Button { Content = "추가" };
        var edit = new Button { Content = "편집" };
        var remove = new Button { Content = "삭제" };
        AutomationProperties.SetAutomationId(add, "AddFontSet");
        AutomationProperties.SetAutomationId(edit, "EditFontSet");
        AutomationProperties.SetAutomationId(remove, "RemoveFontSet");
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { add, edit, remove } };
        var panel = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
            Children = { SettingsHeading("대표 글꼴"), list, details, actions },
        };
        int builtInCount = EditorFontSet.BuiltIn.Length;

        void RefreshList(int selectedIndex)
        {
            list.ItemsSource = EditorFontSet.BuiltIn.Concat(customSets).Select(set => set.Name).ToArray();
            list.SelectedIndex = selectedIndex;
        }

        list.SelectionChanged += (_, _) =>
        {
            int selected = list.SelectedIndex;
            edit.IsEnabled = remove.IsEnabled = selected >= builtInCount;
            EditorFontSet? set = selected < 0 ? null : selected < builtInCount
                ? EditorFontSet.BuiltIn[selected] : customSets[selected - builtInCount];
            details.Text = set is null ? "" : set.Families.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
                ? $"모든 언어 · {set.Families[0]}"
                : string.Join("  ·  ", EditorFontSet.Languages.Zip(set.Families, (language, family) => $"{language} {family}"));
        };
        add.Click += async (_, _) =>
        {
            if (await ShowFontSetEditorAsync(add.XamlRoot, customSets, index: -1) is { } set)
            {
                customSets.Add(set);
                changed();
                RefreshList(builtInCount + customSets.Count - 1);
            }
        };
        edit.Click += async (_, _) =>
        {
            int index = list.SelectedIndex - builtInCount;
            if (index >= 0 && await ShowFontSetEditorAsync(edit.XamlRoot, customSets, index) is { } set)
            {
                customSets[index] = set;
                changed();
                RefreshList(builtInCount + index);
            }
        };
        remove.Click += (_, _) =>
        {
            int index = list.SelectedIndex - builtInCount;
            if (index >= 0)
            {
                customSets.RemoveAt(index);
                changed();
                RefreshList(Math.Min(builtInCount + index, builtInCount + customSets.Count - 1));
            }
        };
        RefreshList(0);
        return panel;
    }

    private static async Task<EditorFontSet?> ShowFontSetEditorAsync(XamlRoot root, List<EditorFontSet> customSets, int index)
    {
        EditorFontSet? existing = index >= 0 ? customSets[index] : null;
        var names = new HashSet<string>(EditorFontSet.BuiltIn.Select(set => set.Name), StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < customSets.Count; i++)
        {
            if (i != index)
                names.Add(customSets[i].Name);
        }

        var name = new TextBox { Header = "대표 글꼴 이름", Text = existing?.Name ?? "" };
        AutomationProperties.SetAutomationId(name, "FontSetName");
        var fields = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        fields.ColumnDefinitions.Add(new ColumnDefinition());
        fields.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i <= (EditorFontSet.Languages.Length + 1) / 2; i++)
            fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumnSpan(name, 2);
        fields.Children.Add(name);
        var families = new TextBox[EditorFontSet.Languages.Length];
        for (int i = 0; i < families.Length; i++)
        {
            var family = new TextBox { Header = EditorFontSet.Languages[i], Text = existing?.Families[i] ?? "" };
            AutomationProperties.SetAutomationId(family, $"FontSetLanguage{i}");
            Grid.SetColumn(family, i % 2);
            Grid.SetRow(family, i / 2 + 1);
            fields.Children.Add(family);
            families[i] = family;
        }
        var notice = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 8, Children = { fields, notice } };
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = existing is null ? "대표 글꼴 추가" : "대표 글꼴 편집",
            Content = ScrollSettings(panel),
            PrimaryButtonText = "확인", CloseButtonText = "취소",
        };
        void Validate()
        {
            bool duplicate = names.Contains(name.Text.Trim());
            notice.Text = duplicate ? "이미 같은 이름의 대표 글꼴이 있습니다." : "";
            notice.Visibility = duplicate ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = !duplicate && !string.IsNullOrWhiteSpace(name.Text) &&
                families.All(field => !string.IsNullOrWhiteSpace(field.Text));
        }
        name.TextChanged += (_, _) => Validate();
        foreach (TextBox family in families)
            family.TextChanged += (_, _) => Validate();
        Validate();
        return await dialog.ShowAsync() == ContentDialogResult.Primary
            ? new EditorFontSet(name.Text.Trim(), families.Select(field => field.Text.Trim()).ToArray()) : null;
    }

    private StackPanel CreateInstalledFontSettings()
    {
        var open = new Button { Content = "설치된 글꼴 목록", IsEnabled = page is not null && systemFontChooserAvailable };
        AutomationProperties.SetAutomationId(open, "InstalledFontList");
        var notice = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        if (!open.IsEnabled)
        {
            notice.Text = "문서를 열면 설치된 글꼴을 확인할 수 있습니다.";
            notice.Visibility = Visibility.Visible;
        }
        open.Click += async (_, _) =>
        {
            if (page is not { } current)
                return;

            open.IsEnabled = false;
            try
            {
                string[] installed = await worker.GetSystemFontFamiliesAsync(current.Target, CancellationToken.None);
                notice.Visibility = Visibility.Collapsed;
                if (closing || open.XamlRoot is not { } root)
                    return;

                var (search, families) = CreateFontSearch(installed, "InstalledFontSearch", "InstalledFontFamilies");
                var dialog = new ContentDialog
                {
                    XamlRoot = root, Title = $"설치된 글꼴 ({installed.Length:N0})", CloseButtonText = "닫기",
                    Content = new StackPanel { Spacing = 8, Children = { search, families } },
                };
                await dialog.ShowAsync();
            }
            catch (Exception error)
            {
                notice.Text = "설치된 글꼴을 읽을 수 없습니다. " + error.Message;
                notice.Visibility = Visibility.Visible;
            }
            finally
            {
                open.IsEnabled = true;
            }
        };
        return new StackPanel
        {
            Spacing = 8, Margin = new Thickness(0, 8, 0, 0),
            Children = { SettingsHeading("로컬 글꼴"), open, notice },
        };
    }

    private static (TextBox Search, ListView Families) CreateFontSearch(string[] installed, string searchId, string listId)
    {
        var search = new TextBox { PlaceholderText = "글꼴 검색" };
        AutomationProperties.SetName(search, "글꼴 검색");
        AutomationProperties.SetAutomationId(search, searchId);
        var families = new ListView { ItemsSource = installed, Height = 192, SelectionMode = ListViewSelectionMode.Single };
        AutomationProperties.SetName(families, "설치된 글꼴");
        AutomationProperties.SetAutomationId(families, listId);
        search.TextChanged += (_, _) =>
        {
            string? selected = families.SelectedItem as string;
            string query = search.Text.Trim();
            string[] visible = query.Length == 0 ? installed : installed
                .Where(family => family.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
            families.ItemsSource = visible;
            if (selected is not null && visible.Contains(selected))
                families.SelectedItem = selected;
        };
        families.Loaded += (_, _) =>
        {
            if (families.SelectedItem is string selected)
                families.ScrollIntoView(selected);
            search.Focus(FocusState.Programmatic);
        };
        return (search, families);
    }
}
