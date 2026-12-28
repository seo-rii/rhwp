using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Rhwp.WinUI;

/// <summary>문단 번호 모양, 글머리표 모양과 번호 다시 시작.</summary>
public sealed partial class DocumentEditor
{
    private MenuFlyoutSubItem? listMenu;
    private MenuFlyoutItem? restartNumberingItem;

    private MenuFlyoutSubItem CreateListMenu()
    {
        listMenu = new MenuFlyoutSubItem { Text = "번호와 글머리표", IsEnabled = false };
        AutomationProperties.SetAutomationId(listMenu, "ListShapeMenu");
        restartNumberingItem = StoryMenuItem("번호 새로 시작…", "RestartNumbering",
            () => EditListAsync((root, _) => ShowRestartNumberingDialogAsync(root)));
        listMenu.Items.Add(StoryMenuItem("문단 번호 모양…", "NumberingShape", () => EditListAsync(ShowNumberingDialogAsync)));
        listMenu.Items.Add(StoryMenuItem("글머리표 모양…", "BulletShape", () => EditListAsync(ShowBulletDialogAsync)));
        listMenu.Items.Add(restartNumberingItem);
        listMenu.Items.Add(new MenuFlyoutSeparator());
        listMenu.Items.Add(StoryMenuItem("한 수준 위로", "ListLevelUp",
            () => EditListAsync(new { kind = "changeLevel", down = false })));
        listMenu.Items.Add(StoryMenuItem("한 수준 아래로", "ListLevelDown",
            () => EditListAsync(new { kind = "changeLevel", down = true })));
        return listMenu;
    }

    private void RefreshListMenu(bool available)
    {
        if (listMenu is null || restartNumberingItem is null)
            return;
        bool placed = available && TryGetReferenceRange(out _, out _);
        listMenu.IsEnabled = placed;
        // 번호 다시 시작은 본문 문단의 번호만 다룬다.
        restartNumberingItem.IsEnabled = placed && editorInfo?.Selection?.Focus.CellPath.Length == 0;
    }

    private async Task EditListAsync(object action)
    {
        await SettleDirectInputAsync();
        if (DocumentActionsAvailable && TryGetReferenceRange(out PageInfo? current, out _))
            await ApplyToolEditAsync(current.Target, live => worker.EditStyleAsync(live, action, CancellationToken.None));
    }

    private async Task EditListAsync(Func<XamlRoot, NativeListDefinitions, Task<object?>> show)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || !TryGetReferenceRange(out PageInfo? current, out _))
            return;
        DocumentTarget target = current.Target;
        if (await TryReadAsync(async () => await worker.GetListDefinitionsAsync(target, CancellationToken.None)) is not { } lists)
        {
            StatusText.Text = "문단 번호를 읽을 수 없습니다.";
            return;
        }
        if (await RunReferenceDialogAsync(root => show(root, lists)) is { } action)
            await ApplyToolEditAsync(target, live => worker.EditStyleAsync(live, action, CancellationToken.None));
    }

    private static async Task<object?> ShowNumberingDialogAsync(XamlRoot root, NativeListDefinitions lists)
    {
        NativeNumberingLevel[] levels = [.. ListFormats.FromPreset(0)];
        ushort? definition = null;
        bool changed = false, loading = false;
        string[] choices =
        [
            .. Enumerable.Range(0, ListFormats.Presets.Length).Select(index => ListFormats.Summary(ListFormats.FromPreset(index))),
            .. lists.Numberings.Select(item => $"문서 {item.Id}:  {ListFormats.Summary(item.Levels)}"),
        ];
        var list = new ListView
        {
            ItemsSource = choices, SelectionMode = ListViewSelectionMode.Single, SelectedIndex = 0, MaxHeight = 200, MinWidth = 420,
        };
        AutomationProperties.SetAutomationId(list, "NumberingChoices");
        AutomationProperties.SetName(list, "번호 모양");
        var level = ToolChoice("고칠 수준", "NumberingLevel", Enumerable.Range(1, ListFormats.Levels).Select(at => $"{at} 수준"), 0);
        TextBox format = ToolText("번호 서식 (^1은 1 수준 번호)", "NumberingFormat", "", 64);
        format.IsSpellCheckEnabled = false;
        ComboBox shape = ToolChoice("번호 모양", "NumberingShapeCode", ListFormats.NumberShapes.Select(item => item.Label), 0);
        NumberBox start = ToolNumberBox("시작 번호", "NumberingStart", 1, 1, 65535);
        ComboBox align = ToolChoice("번호 정렬", "NumberingAlign", ["왼쪽", "가운데", "오른쪽"], 0);
        NumberBox width = ToolNumberBox("번호 너비 조정 (mm)", "NumberingWidth", 0, -100, 100, 0.5);
        NumberBox gap = ToolNumberBox("본문과의 간격 (글자 크기의 %)", "NumberingGap", 50, 0, 500, 5);
        CheckBox actual = ToolCheck("번호 너비를 실제 글자 너비에 맞춤", "NumberingInstWidth", true);
        CheckBox indent = ToolCheck("자동 내어쓰기", "NumberingAutoIndent", true);
        var where = new RadioButtons { Header = "쓸 곳", MaxColumns = 2, Items = { "고른 문단", "이 구역의 개요 번호" }, SelectedIndex = 0 };
        AutomationProperties.SetAutomationId(where, "NumberingTarget");
        CheckBox everywhere = ToolCheck("이 번호를 이미 쓰는 문단도 함께 바꾸기", "NumberingEverywhere", false);
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(preview, "NumberingPreview");
        var details = new Grid
        {
            ColumnSpacing = 12, RowSpacing = 12, ColumnDefinitions = { new(), new() },
            RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto } },
        };
        FrameworkElement[] cells = [level, format, shape, start, align, width, gap];
        for (int at = 0; at < cells.Length; at++)
        {
            Grid.SetRow(cells[at], at / 2);
            Grid.SetColumn(cells[at], at % 2);
            details.Children.Add(cells[at]);
        }
        var dialog = CreateReferenceDialog(root, "문단 번호 모양", new ScrollViewer
        {
            MaxHeight = 560, Padding = new Thickness(0, 0, 12, 0), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel { Spacing = 12, Children = { list, preview, details, actual, indent, where, everywhere } },
        }, "적용");
        dialog.Resources["ContentDialogMaxWidth"] = 640d;

        void Check()
        {
            preview.Text = ListFormats.Summary(levels);
            everywhere.IsEnabled = definition is not null && changed;
            dialog.IsPrimaryButtonEnabled = where.SelectedIndex >= 0 && IsNumber(start, width, gap) &&
                levels.All(item => item.Format.Length > 0 && !item.Format.Any(char.IsControl));
        }
        void Show()
        {
            loading = true;
            NativeNumberingLevel item = levels[Math.Max(0, level.SelectedIndex)];
            format.Text = item.Format;
            shape.SelectedIndex = Array.FindIndex(ListFormats.NumberShapes, known => known.Code == item.NumberFormat);
            start.Value = Math.Max(1, item.Start);
            align.SelectedIndex = Math.Min((int)item.Align, 2);
            width.Value = Millimeters(item.WidthAdjust);
            gap.Value = item.TextOffset;
            actual.IsChecked = item.UseInstWidth;
            indent.IsChecked = item.AutoIndent;
            loading = false;
            Check();
        }
        void Change()
        {
            if (loading || level.SelectedIndex < 0 || !IsNumber(start, width, gap))
            {
                if (!loading)
                    Check();
                return;
            }
            NativeNumberingLevel before = levels[level.SelectedIndex];
            var item = before with
            {
                Format = format.Text, Start = (uint)start.Value, Align = (byte)Math.Max(0, align.SelectedIndex),
                // 목록에 없는 번호 모양은 고르지 않는 한 그대로 둔다.
                NumberFormat = shape.SelectedIndex < 0 ? before.NumberFormat : ListFormats.NumberShapes[shape.SelectedIndex].Code,
                WidthAdjust = Millimeters(before.WidthAdjust) == width.Value ? before.WidthAdjust : (short)Units(width.Value),
                TextOffset = (short)gap.Value, UseInstWidth = actual.IsChecked == true, AutoIndent = indent.IsChecked == true,
            };
            changed |= item != before;
            levels[level.SelectedIndex] = item;
            Check();
        }
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedIndex < 0)
                return;
            int index = list.SelectedIndex - ListFormats.Presets.Length;
            definition = index < 0 ? null : lists.Numberings[index].Id;
            levels = index < 0 ? ListFormats.FromPreset(list.SelectedIndex) : [.. lists.Numberings[index].Levels];
            changed = false;
            level.ItemsSource = Enumerable.Range(1, levels.Length).Select(at => $"{at} 수준").ToArray();
            level.SelectedIndex = 0;
            Show();
        };
        level.SelectionChanged += (_, _) =>
        {
            if (level.SelectedIndex >= 0)
                Show();
        };
        format.TextChanged += (_, _) => Change();
        shape.SelectionChanged += (_, _) => Change();
        align.SelectionChanged += (_, _) => Change();
        foreach (NumberBox box in new[] { start, width, gap })
            box.ValueChanged += (_, _) => Change();
        foreach (CheckBox box in new[] { actual, indent })
            box.Click += (_, _) => Change();
        where.SelectionChanged += (_, _) => Check();
        Show();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return null;
        bool outline = where.SelectedIndex == 1;
        if (definition is { } used && !changed && !outline)
            return new { kind = "applyList", bullet = false, id = used };
        // 문서에 있던 번호를 고쳤을 때 다른 문단까지 바꾸지 않으려면 새 번호로 만든다.
        ushort? id = definition is not null && (!changed || everywhere.IsChecked == true) ? definition : null;
        return new { kind = "defineNumbering", id, levels, target = outline ? "outline" : "selection" };
    }

    private static async Task<object?> ShowBulletDialogAsync(XamlRoot root, NativeListDefinitions lists)
    {
        NativeBullet[] existing = [.. lists.Bullets.Where(item => item.Image || item.Text.Trim().Length > 0)];
        var symbols = new GridView
        {
            ItemsSource = ListFormats.Bullets.Select(item => item.Shown).Concat(existing.Select(item => item.Image ? "그림" : item.Text)).ToArray(),
            SelectionMode = ListViewSelectionMode.Single, SelectedIndex = 0, MaxHeight = 200, MaxWidth = 420, MinWidth = 340,
        };
        AutomationProperties.SetAutomationId(symbols, "BulletChoices");
        AutomationProperties.SetName(symbols, "글머리표");
        TextBox other = ToolText("다른 글자 쓰기", "BulletCharacter", "", 2);
        NumberBox gap = ToolNumberBox("본문과의 간격 (글자 크기의 %)", "BulletGap", 50, 0, 500, 5);
        NumberBox width = ToolNumberBox("글머리표 너비 조정 (mm)", "BulletWidth", 0, -100, 100, 0.5);
        ComboBox align = ToolChoice("글머리표 정렬", "BulletAlign", ["왼쪽", "가운데", "오른쪽"], 0);
        var dialog = CreateReferenceDialog(root, "글머리표 모양",
            new StackPanel { Spacing = 12, Children = { symbols, other, gap, width, align } }, "적용");
        NativeBullet? Used() => other.Text.Length == 0 && symbols.SelectedIndex >= ListFormats.Bullets.Length
            ? existing[symbols.SelectedIndex - ListFormats.Bullets.Length] : null;
        void Refresh()
        {
            // 문서에 있는 글머리표는 정한 모양 그대로 쓴다.
            gap.IsEnabled = width.IsEnabled = align.IsEnabled = Used() is null;
            bool written = other.Text.Length == 0 ? symbols.SelectedIndex >= 0
                : other.Text.EnumerateRunes().Count() == 1 && !char.IsWhiteSpace(other.Text[0]) && !char.IsControl(other.Text[0]);
            dialog.IsPrimaryButtonEnabled = written && IsNumber(gap, width);
        }
        symbols.SelectionChanged += (_, _) => Refresh();
        other.TextChanged += (_, _) => Refresh();
        gap.ValueChanged += (_, _) => Refresh();
        width.ValueChanged += (_, _) => Refresh();
        Refresh();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return null;
        if (Used() is { } bullet)
            return new { kind = "applyList", bullet = true, id = bullet.Id };
        return new
        {
            kind = "defineBullet",
            bullet = new
            {
                @char = other.Text.Length > 0 ? other.Text : ListFormats.Bullets[symbols.SelectedIndex].Stored,
                align = Math.Max(0, align.SelectedIndex), useInstWidth = true, autoIndent = true,
                widthAdjust = Units(width.Value), textOffset = (int)gap.Value,
            },
        };
    }

    private static async Task<object?> ShowRestartNumberingDialogAsync(XamlRoot root)
    {
        var kind = new RadioButtons
        {
            Items = { "앞 번호 목록에 이어서", "이전 번호 목록에 이어서", "새 번호 목록 시작" }, SelectedIndex = 2,
        };
        AutomationProperties.SetAutomationId(kind, "RestartKind");
        AutomationProperties.SetName(kind, "번호 매기기");
        NumberBox start = ToolNumberBox("시작 번호", "RestartStart", 1, 1, 65535);
        var dialog = CreateReferenceDialog(root, "번호 새로 시작", new StackPanel { Spacing = 12, MinWidth = 300, Children = { kind, start } }, "적용");
        void Refresh()
        {
            start.IsEnabled = kind.SelectedIndex == 2;
            dialog.IsPrimaryButtonEnabled = kind.SelectedIndex is 0 or 1 || (kind.SelectedIndex == 2 && IsNumber(start));
        }
        kind.SelectionChanged += (_, _) => Refresh();
        start.ValueChanged += (_, _) => Refresh();
        Refresh();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return null;
        object restart = kind.SelectedIndex switch
        {
            0 => new { kind = "continue" },
            1 => new { kind = "previous" },
            _ => new { kind = "new", start = (uint)start.Value },
        };
        return new { kind = "restartNumbering", restart };
    }
}
