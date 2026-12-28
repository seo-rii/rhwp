using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Rhwp.WinUI;

/// <summary>메모 넣기·고치기·댓글·지우기와 메모 모양.</summary>
public sealed partial class DocumentEditor
{
    private const int MemoTextLength = 100_000;
    private const int MemoAuthorLength = 64;
    /// <summary>한컴 선 굵기 0~15의 실제 굵기(mm).</summary>
    private static readonly string[] LineWidthLabels =
        ["0.1", "0.12", "0.15", "0.2", "0.25", "0.3", "0.4", "0.5", "0.6", "0.7", "1", "1.5", "2", "3", "4", "5"];
    private static readonly (string Label, byte Code)[] LineTypeChoices =
    [
        ("실선", 1), ("파선", 2), ("점선", 3), ("일점쇄선", 4), ("이점쇄선", 5), ("긴 파선", 6), ("원형 점선", 7), ("이중선", 8),
        ("가는 선 + 굵은 선", 9), ("굵은 선 + 가는 선", 10), ("삼중선", 11),
    ];

    /// <summary>이 앱에서 마지막으로 쓴 작성자. 컴퓨터의 사용자 이름은 문서에 저절로 넣지 않는다.</summary>
    private static string memoAuthor = "";
    private MenuFlyoutItem? insertMemoItem;
    private MenuFlyoutItem? memoListItem;
    private MenuFlyoutItem? memoShapeItem;

    /// <summary>Action이 없으면 메모를 단 글로 간다.</summary>
    private sealed record MemoChoice(NativeMemo Memo, object? Action);

    private void AddMemoMenu()
    {
        insertMemoItem = StoryMenuItem("메모 넣기…", "InsertMemo", InsertMemoAsync);
        memoListItem = StoryMenuItem("메모 목록…", "MemoList", ManageMemosAsync);
        memoShapeItem = StoryMenuItem("메모 모양…", "MemoShape", EditMemoShapeAsync);
        InsertAfter(InsertMenu.Items, InsertEndnoteMenuItem, insertMemoItem, memoListItem, memoShapeItem);
        InsertMenu.Visibility = Visibility.Visible;
    }

    private void RefreshMemoMenu(bool available)
    {
        if (insertMemoItem is null || memoListItem is null || memoShapeItem is null)
            return;
        // 메모는 한 문단 안에서 고른 글에 단다.
        insertMemoItem.IsEnabled = available && TryGetReferenceRange(out _, out TextSelection? range) &&
            SharesTextLeaf(range.Anchor, range.Focus) && !SamePosition(range.Anchor, range.Focus);
        memoListItem.IsEnabled = memoShapeItem.IsEnabled = available;
    }

    private async Task InsertMemoAsync()
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || !TryGetReferenceRange(out PageInfo? current, out _))
            return;
        if (await RunReferenceDialogAsync(ShowInsertMemoDialogAsync) is { } action)
            await ApplyToolEditAsync(current.Target, live => worker.EditMemoAsync(live, action, CancellationToken.None));
    }

    private static async Task<object?> ShowInsertMemoDialogAsync(XamlRoot root)
    {
        TextBox author = ToolText("작성자", "MemoAuthor", memoAuthor, MemoAuthorLength);
        TextBox text = MemoText("메모", "MemoText", "");
        var dialog = CreateReferenceDialog(root, "메모 넣기", new StackPanel { Spacing = 12, MinWidth = 360, Children = { author, text } }, "넣기");
        text.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = text.Text.Trim().Length > 0;
        dialog.Opened += (_, _) => text.Focus(FocusState.Programmatic);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return null;
        memoAuthor = author.Text.Trim();
        return new { kind = "insert", author = memoAuthor, text = MemoLines(text.Text) };
    }

    private static TextBox MemoText(string label, string id, string value)
    {
        TextBox text = ToolText(label, id, value, MemoTextLength);
        text.AcceptsReturn = true;
        text.TextWrapping = TextWrapping.Wrap;
        text.MinHeight = 96;
        text.MaxHeight = 160;
        ScrollViewer.SetVerticalScrollBarVisibility(text, ScrollBarVisibility.Auto);
        return text;
    }

    /// <summary>WinUI 글상자는 줄을 \r로 나눈다.</summary>
    private static string MemoLines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private async Task ManageMemosAsync()
    {
        await SettleDirectInputAsync();
        uint? selected = null;
        // 고치거나 지운 뒤에는 바뀐 목록을 다시 보여 준다.
        while (DocumentActionsAvailable && page is { } current)
        {
            DocumentTarget target = current.Target;
            if (await TryReadAsync(async () => await worker.GetMemosAsync(target, CancellationToken.None)) is not { } memos)
                return;
            MemoChoice? choice = null;
            await RunReferenceDialogAsync(async root =>
            {
                choice = await ShowMemosDialogAsync(root, memos, selected);
                return null;
            });
            if (choice is null)
                return;
            selected = choice.Memo.Id;
            if (choice.Action is { } action)
            {
                await ApplyToolEditAsync(target, live => worker.EditMemoAsync(live, action, CancellationToken.None));
                continue;
            }
            await EnqueueDirectEdit(() => GoToMemoAsync(choice.Memo));
            return;
        }
    }

    private static async Task<MemoChoice?> ShowMemosDialogAsync(XamlRoot root, NativeMemo[] memos, uint? selected)
    {
        if (memos.Length == 0)
        {
            await new ContentDialog
            {
                XamlRoot = root, Title = "메모", CloseButtonText = "닫기",
                Content = "문서에 메모가 없습니다. 글을 고르고 ‘메모 넣기’를 누르세요.",
            }.ShowAsync();
            return null;
        }

        MemoChoice? choice = null;
        static string Shorten(string text, int length)
        {
            string line = text.ReplaceLineEndings(" ");
            return line.Length > length ? line[..(char.IsHighSurrogate(line[length - 1]) ? length - 1 : length)] + "…" : line;
        }
        var list = new ListView
        {
            ItemsSource = memos.Select(memo => (memo.Parent is null ? "" : "    ↳ ") +
                (memo.Author.Length > 0 ? memo.Author : "작성자 없음") + ": " + Shorten(memo.Text, 60)).ToArray(),
            SelectionMode = ListViewSelectionMode.Single, MaxHeight = 200, MinWidth = 420,
            SelectedIndex = Math.Max(0, Array.FindIndex(memos, memo => memo.Id == selected)),
        };
        AutomationProperties.SetAutomationId(list, "MemoItems");
        AutomationProperties.SetName(list, "메모");
        var about = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis };
        AutomationProperties.SetAutomationId(about, "MemoAnchor");
        TextBox text = MemoText("메모 글", "MemoText", "");
        TextBox author = ToolText("댓글 작성자", "MemoAuthor", memoAuthor, MemoAuthorLength);
        TextBox reply = MemoText("댓글", "MemoReply", "");
        reply.MinHeight = 64;
        ContentDialog dialog = null!;
        NativeMemo Current() => memos[Math.Max(0, list.SelectedIndex)];
        void Choose(object action)
        {
            choice = new(Current(), action);
            dialog.Hide();
        }
        Button change = ToolButton("글 바꾸기", "MemoChange", () => Choose(new { kind = "setText", id = Current().Id, text = MemoLines(text.Text) }));
        Button remove = ToolButton("메모 지우기", "MemoRemove", () => Choose(new { kind = "remove", id = Current().Id }));
        Button answer = ToolButton("댓글 달기", "MemoAnswer", () =>
        {
            memoAuthor = author.Text.Trim();
            NativeMemo memo = Current();
            // 댓글에는 댓글을 달 수 없으므로 원래 메모에 단다.
            Choose(new { kind = "reply", id = memo.Parent ?? memo.Id, author = memoAuthor, text = MemoLines(reply.Text) });
        });
        dialog = CreateReferenceDialog(root, "메모", new ScrollViewer
        {
            MaxHeight = 560, Padding = new Thickness(0, 0, 12, 0), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    list, about, text,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { change, remove } },
                    author, reply, answer,
                },
            },
        }, "메모 단 글로 이동");
        dialog.CloseButtonText = "닫기";
        void Refresh()
        {
            NativeMemo memo = Current();
            text.IsReadOnly = !memo.Editable;
            change.IsEnabled = memo.Editable && MemoLines(text.Text) != MemoLines(memo.Text) && text.Text.Trim().Length > 0;
            remove.IsEnabled = memo.Editable;
            answer.IsEnabled = memo.Editable && reply.Text.Trim().Length > 0;
            dialog.IsPrimaryButtonEnabled = memo.Anchor is not null;
        }
        void Show()
        {
            NativeMemo memo = Current();
            text.Text = memo.Text;
            about.Text = string.Join("  ·  ", new[]
            {
                memo.AnchorText.Length > 0 ? $"메모를 단 글: {Shorten(memo.AnchorText, 80)}" : "", memo.Date ?? "",
                memo.Editable ? "" : "이 메모는 고칠 수 없습니다.",
            }.Where(part => part.Length > 0));
            Refresh();
        }
        list.SelectionChanged += (_, _) => Show();
        text.TextChanged += (_, _) => Refresh();
        reply.TextChanged += (_, _) => Refresh();
        Show();
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            choice = new(Current(), null);
        return choice;
    }

    private async Task GoToMemoAsync(NativeMemo memo)
    {
        if (page is not { } current || memo.Anchor is not { } start)
            return;
        TextSelection? body = activeStory is null ? editorInfo?.Selection : storyReturn;
        if (!await EnsureStoryEditingAsync(current, isHeader: true))
            return;
        EditResult edit = await worker.SetSelectionAsync(current.Target, new(start, memo.AnchorEnd ?? start), CancellationToken.None);
        await RefreshEditedPageAsync(current, edit);
        await ShowStoryAsync(null, body);
    }

    private async Task EditMemoShapeAsync()
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || page is not { } current)
            return;
        DocumentTarget target = current.Target;
        uint section = CurrentSection(current);
        if (await TryReadAsync(async () => await worker.GetMemoShapeAsync(target, section, CancellationToken.None)) is not { } shape)
        {
            StatusText.Text = "메모 모양을 읽을 수 없습니다.";
            return;
        }
        if (await RunReferenceDialogAsync(root => ShowMemoShapeDialogAsync(root, shape, section)) is { } action)
            await ApplyToolEditAsync(target, live => worker.EditMemoAsync(live, action, CancellationToken.None));
    }

    private static async Task<object?> ShowMemoShapeDialogAsync(XamlRoot root, NativeMemoShape shape, uint section)
    {
        NumberBox width = ToolNumberBox("메모 상자 너비 (mm)", "MemoWidth", Millimeters(shape.Width), 10, 200, 5);
        ComboBox line = ToolChoice("선 종류", "MemoLineType", LineTypeChoices.Select(item => item.Label),
            Array.FindIndex(LineTypeChoices, item => item.Code == shape.LineType));
        ComboBox thickness = ToolChoice("선 굵기 (mm)", "MemoLineWidth", LineWidthLabels, Math.Min((int)shape.LineWidth, LineWidthLabels.Length - 1));
        (UIElement Field, Func<string> Value) lineColor = ToolColor("선 색", "MemoLineColor", shape.LineColor);
        (UIElement Field, Func<string> Value) fill = ToolColor("바탕색", "MemoFillColor", shape.FillColor);
        (UIElement Field, Func<string> Value) active = ToolColor("고른 메모의 바탕색", "MemoActiveColor", shape.ActiveColor);
        RadioButtons scope = SectionScope("MemoScope");
        var dialog = CreateReferenceDialog(root, "메모 모양", new StackPanel
        {
            Spacing = 12, MinWidth = 320, Children = { width, line, thickness, lineColor.Field, fill.Field, active.Field, scope },
        }, "적용");
        void Refresh() => dialog.IsPrimaryButtonEnabled = IsNumber(width);
        width.ValueChanged += (_, _) => Refresh();
        Refresh();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return null;
        return new
        {
            kind = "setShape", section = scope.SelectedIndex == 0 ? section : (uint?)null,
            shape = new NativeMemoShape(Millimeters(shape.Width) == width.Value ? shape.Width : (uint)Units(width.Value),
                line.SelectedIndex < 0 ? shape.LineType : LineTypeChoices[line.SelectedIndex].Code, (byte)thickness.SelectedIndex,
                lineColor.Value(), fill.Value(), active.Value()),
        };
    }

    /// <summary>색을 보이는 단추. 누르면 색을 고르는 판이 열린다.</summary>
    private static (UIElement Field, Func<string> Value) ToolColor(string label, string id, string value)
    {
        string chosen = value;
        Color color = TryParseCharacterColor(value, out Color parsed) ? parsed : Color.FromArgb(255, 0, 0, 0);
        var swatch = new Border
        {
            Width = 20, Height = 20, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(color), BorderBrush = new SolidColorBrush(Color.FromArgb(96, 128, 128, 128)),
        };
        var text = new TextBlock { Text = chosen, VerticalAlignment = VerticalAlignment.Center };
        var picker = new ColorPicker { IsAlphaEnabled = false, IsMoreButtonVisible = false, Color = color };
        var flyout = new Flyout { Content = picker };
        PropertyColourPicker.Connect(flyout, picker, next =>
        {
            chosen = text.Text = FormatCharacterColor(next);
            swatch.Background = new SolidColorBrush(next);
        });
        var button = new Button
        {
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { swatch, text } }, Flyout = flyout,
        };
        AutomationProperties.SetName(button, label);
        AutomationProperties.SetAutomationId(button, id);
        return (new StackPanel { Spacing = 4, Children = { new TextBlock { Text = label }, button } }, () => chosen);
    }
}
