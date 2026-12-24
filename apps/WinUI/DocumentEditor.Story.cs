using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;

namespace Rhwp.WinUI;

/// <summary>쪽 위에서 바로 고치는 머리말·꼬리말과 각주·미주.</summary>
public sealed partial class DocumentEditor
{
    private sealed record StoryToolbarButtons(TextBlock Title, AppBarButton Previous, AppBarButton Next,
        AppBarButton Fields, AppBarButton Delete, AppBarButton Leave);

    private static readonly (string Label, byte Template)[] HeaderFooterTemplates =
    [
        ("왼쪽 쪽 번호", 1), ("가운데 쪽 번호", 2), ("오른쪽 쪽 번호", 3),
        ("쪽 번호, 파일 이름", 4), ("파일 이름, 쪽 번호", 5),
        ("왼쪽 쪽 번호(굵게, 밑줄)", 6), ("가운데 쪽 번호(굵게, 밑줄)", 7), ("오른쪽 쪽 번호(굵게, 밑줄)", 8),
        ("쪽 번호, 파일 이름(굵게, 밑줄)", 9), ("파일 이름, 쪽 번호(굵게, 밑줄)", 10),
    ];

    private bool storyTextAvailable;
    private NativeStory? activeStory;
    private uint storyPage;
    private TextSelection? storyReturn;
    private StoryToolbarButtons? storyToolbar;

    private async Task LoadStoryCapabilitiesAsync()
    {
        try
        {
            storyTextAvailable = await worker.SupportsStoryTextAsync(CancellationToken.None);
            if (closing || !storyTextAvailable)
                return;
            BuildStoryCommands();
            RefreshHeaderFooterActions();
            RefreshInsertActions();
            RefreshStoryActions();
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
        }
    }

    private void BuildStoryCommands()
    {
        HeaderEditMenuItem.Text = "머리말 편집";
        FooterEditMenuItem.Text = "꼬리말 편집";
        InsertFootnoteMenuItem.Text = "각주";
        InsertEndnoteMenuItem.Text = "미주";

        foreach (bool isHeader in new[] { true, false })
        {
            string label = isHeader ? "머리말" : "꼬리말", id = isHeader ? "Header" : "Footer";
            var menu = new MenuFlyoutSubItem { Text = label };
            foreach (byte applyTo in new byte[] { 0, 2, 1 })
            {
                var range = new MenuFlyoutSubItem { Text = NativeStory.RangeLabel(applyTo) };
                range.Items.Add(StoryMenuItem("편집", $"Open{id}{applyTo}",
                    () => OpenHeaderFooterStoryAsync(isHeader, applyTo)));
                range.Items.Add(new MenuFlyoutSeparator());
                foreach (var (name, template) in HeaderFooterTemplates)
                    range.Items.Add(StoryMenuItem(name, $"{id}{applyTo}Template{template}",
                        () => ApplyHeaderFooterTemplateAsync(isHeader, applyTo, template)));
                menu.Items.Add(range);
            }
            HeaderFooterManageMenu.Items.Add(menu);
        }

        var title = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
        AutomationProperties.SetAutomationId(title, "StoryToolbarTitle");
        AutomationProperties.SetLiveSetting(title, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        StoryToolbar.PrimaryCommands.Add(new AppBarElementContainer { Content = title });
        var previous = StoryButton("이전", "StoryPrevious", new SymbolIcon(Symbol.Back),
            () => OpenNeighborHeaderFooterAsync(forward: false));
        var next = StoryButton("다음", "StoryNext", new SymbolIcon(Symbol.Forward),
            () => OpenNeighborHeaderFooterAsync(forward: true));
        var fields = StoryButton("필드 넣기", "StoryFields", new SymbolIcon(Symbol.Add), null);
        var choices = new MenuFlyout();
        foreach (var (name, field) in new[] { ("쪽 번호", "pageNumber"), ("전체 쪽수", "pageCount"), ("파일 이름", "fileName") })
            choices.Items.Add(StoryMenuItem(name, "StoryField-" + field,
                () => RunStoryActionAsync(new { kind = "insertField", field })));
        fields.Flyout = choices;
        var delete = StoryButton("지우기", "StoryDelete", new SymbolIcon(Symbol.Delete), DeleteActiveStoryAsync);
        var leave = StoryButton("본문으로", "StoryLeave", new SymbolIcon(Symbol.Accept),
            () => EnqueueDirectEdit(LeaveStoryAsync));
        ToolTipService.SetToolTip(leave, "본문으로 (Esc)");
        storyToolbar = new(title, previous, next, fields, delete, leave);
    }

    private static MenuFlyoutItem StoryMenuItem(string label, string id, Func<Task> action)
    {
        var item = new MenuFlyoutItem { Text = label };
        AutomationProperties.SetAutomationId(item, id);
        item.Click += async (_, _) => await action();
        return item;
    }

    private AppBarButton StoryButton(string label, string id, IconElement icon, Func<Task>? action)
    {
        var button = new AppBarButton { Label = label, Icon = icon };
        AutomationProperties.SetAutomationId(button, id);
        ToolTipService.SetToolTip(button, label);
        if (action is not null)
            button.Click += async (_, _) => await action();
        StoryToolbar.PrimaryCommands.Add(button);
        return button;
    }

    private void RefreshStoryActions()
    {
        if (HeaderFooterManageMenu is null || PageHideMenuItem is null)
            return;
        Visibility visibility = storyTextAvailable ? Visibility.Visible : Visibility.Collapsed;
        HeaderFooterManageMenu.Visibility = PageHideMenuItem.Visibility = visibility;
        HeaderFooterManageMenu.IsEnabled = PageHideMenuItem.IsEnabled =
            storyTextAvailable && DocumentActionsAvailable && page is not null;
        RefreshStoryToolbar();
    }

    private void RefreshStoryToolbar()
    {
        if (storyToolbar is not { } buttons)
            return;
        // 머리말 안 표 칸에서는 표 도구 모음이 같은 자리에 나온다.
        Visibility visibility = directEditing && activeStory is not null &&
            TableContextToolbar.Visibility == Visibility.Collapsed ? Visibility.Visible : Visibility.Collapsed;
        if (StoryToolbar.Visibility != visibility)
            StoryToolbar.Visibility = visibility;
        if (activeStory is not { } story)
            return;

        if (buttons.Title.Text != story.Scope)
            buttons.Title.Text = story.Scope;
        Visibility headerFooter = story.IsHeaderFooter ? Visibility.Visible : Visibility.Collapsed;
        buttons.Previous.Visibility = buttons.Next.Visibility = buttons.Fields.Visibility = headerFooter;
        buttons.Previous.IsEnabled = buttons.Next.IsEnabled = buttons.Delete.IsEnabled = buttons.Leave.IsEnabled =
            DocumentActionsAvailable;
        buttons.Fields.IsEnabled = DocumentActionsAvailable && editorInfo?.Selection?.Focus is { } focus && !story.IsNested(focus);
    }

    /// <summary>표 칸이나 글상자 안의 자리. 머리말·꼬리말과 주석 글은 표가 아니다.</summary>
    private bool InTableCell([NotNullWhen(true)] TextPosition? position) => position is { CellPath.Length: > 0 } &&
        (activeStory is not { } story || story.IsNested(position));

    /// <summary>같은 글이 여러 쪽에 그려질 때 편집 중인 쪽을 넘긴다.</summary>
    private uint? StoryPageHint(PageInfo current, TextPosition position) =>
        activeStory is not null && position.CellPath.Length > 0 && storyPage < current.PageCount ? storyPage : null;

    private void AdoptStory(PageCaret? caret, bool leave = false)
    {
        if (caret is null && !leave)
            return;
        NativeStory? story = caret?.Story;
        if (story is null)
            storyReturn = null;
        else
            storyPage = caret!.Page;
        if (activeStory == story)
            return;
        activeStory = story;
        RefreshDocumentStatusBar(page);
        RefreshInsertActions();
        RefreshStoryToolbar();
    }

    /// <summary>머리말·꼬리말을 고치는 동안에는 그 자리를 먼저 찾고, 끌기는 시작한 글 안에 둔다.</summary>
    private Task<TextHit?> HitActiveTextAsync(PageInfo current, Point location, bool extend, CancellationToken token) =>
        worker.HitTestAsync(current, location.X, location.Y, token, headerFooter: activeStory is { IsHeaderFooter: true },
            within: extend && activeStory is { } story && dragAnchor is { } anchor && !story.IsNested(anchor) ? anchor : null);

    private async Task EnterDoubleClickedStoryAsync(PageInfo current, Point point, PageClick click)
    {
        if (!ReferenceEquals(lastPageClick, click) || activeStory is not null || page?.Target != current.Target)
            return;
        CancellationToken token = CancellationToken.None;
        TextSelection? body = editorInfo?.Selection;
        if (await worker.HitTestAsync(current, point.X, point.Y, token, headerFooter: true) is
            { Caret: { Story: { IsHeaderFooter: true } } caret } hit)
        {
            var cursor = new TextSelection(hit.Position, hit.Position);
            if (editorInfo is { Editing: true } info && info.Target == current.Target)
            {
                EditResult selected = await worker.SetSelectionAsync(current.Target, cursor, token);
                editorInfo = info with { Selection = selected.Outcome.Selection };
            }
            else
                editorInfo = await worker.BeginEditAsync(current.Target, cursor, token);
            await ShowStoryAsync(caret.Page, body, follow: false);
            return;
        }

        bool isHeader = point.Y < current.Height / 2;
        NativeHeaderFooter area = await worker.GetHeaderFooterAsync(current, isHeader, token);
        if (area.Bounds is { } bounds && ContainsContextPoint(bounds, point))
        {
            await OpenHeaderFooterStoryCoreAsync(current, isHeader, null);
            return;
        }

        // 본문 번호를 두 번 누르면 그 주석 글로 간다.
        if (click.TextHit is { } text && await worker.CaretAsync(current.Target, text, token) is { } beside &&
            beside.Page == current.Page && Math.Abs(beside.X - point.X) <= beside.Height * 0.6 &&
            await worker.FindNoteAsync(current.Target, text, token) is not null)
        {
            EditResult placed = await worker.SetSelectionAsync(current.Target, new(text, text), token);
            EditResult note = await worker.EditStoryAsync(placed.Target, new { kind = "openNote" }, token);
            await RefreshEditedPageAsync(current, note);
            await ShowStoryAsync(null, null);
        }
    }

    private async Task OpenHeaderFooterStoryAsync(bool isHeader, byte? applyTo = null)
    {
        await SettleDirectInputAsync();
        if (!storyTextAvailable || !DocumentActionsAvailable || page is null)
            return;
        await EnqueueDirectEdit(async () =>
        {
            if (page is { } current)
                await OpenHeaderFooterStoryCoreAsync(current, isHeader, applyTo);
        });
    }

    private async Task OpenHeaderFooterStoryCoreAsync(PageInfo current, bool isHeader, byte? applyTo)
    {
        TextSelection? body = activeStory is null ? editorInfo?.Selection : storyReturn;
        if (!await EnsureStoryEditingAsync(current, isHeader))
            return;
        EditResult edit = await worker.OpenHeaderFooterAsync(current, isHeader, applyTo, CancellationToken.None);
        await RefreshEditedPageAsync(current, edit);
        await ShowStoryAsync(current.Page, body);
    }

    /// <summary>편집을 시작하지 않은 문서는 그 쪽 본문 첫 자리에서 시작한다.</summary>
    private async Task<bool> EnsureStoryEditingAsync(PageInfo current, bool isHeader)
    {
        if (editorInfo is { Editing: true } info && info.Target == current.Target)
            return true;
        CancellationToken token = CancellationToken.None;
        TextPosition start = (await worker.GetHeaderFooterAsync(current, isHeader, token)).StartPosition ??
            new TextPosition(current.Section ?? 0, 0, 0, []);
        editorInfo = await worker.BeginEditAsync(current.Target, new(start, start), token);
        return true;
    }

    private async Task ShowStoryAsync(uint? editedPage, TextSelection? body, bool follow = true)
    {
        ClearTableObjectSelection();
        ClearPictureObjectSelection();
        ClearShapeObjectSelection();
        ClearTableCellBlock();
        EmptyInputControl();
        shapeTextOwner = null;
        directEditing = true;
        preferredX = null;
        if (editedPage is { } shown && editorInfo?.Selection is { } selection && page is { } current &&
            await worker.CaretAsync(current.Target, selection.Focus, CancellationToken.None, shown) is { } caret)
            AdoptStory(caret);
        await UpdateDirectGeometryAsync(followCaret: follow, focus: true);
        if (activeStory is not null)
            storyReturn = body;
    }

    private async Task OpenNeighborHeaderFooterAsync(bool forward)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable)
            return;
        await EnqueueDirectEdit(async () =>
        {
            if (activeStory is not { IsHeaderFooter: true } story || page is not { } current)
                return;
            bool isHeader = story.Kind == NativeStoryKind.Header;
            CancellationToken token = CancellationToken.None;
            if (await worker.FindHeaderFooterPageAsync(current, storyPage, isHeader, forward, token) is not { } neighbor)
            {
                StatusText.Text = forward ? $"다음 {story.Label}이 없습니다." : $"이전 {story.Label}이 없습니다.";
                return;
            }
            await OpenHeaderFooterStoryCoreAsync(current with { Page = neighbor }, isHeader, null);
        });
    }

    private async Task ApplyHeaderFooterTemplateAsync(bool isHeader, byte applyTo, byte template)
    {
        await SettleDirectInputAsync();
        if (!storyTextAvailable || !DocumentActionsAvailable || page is not { } requested)
            return;
        string label = isHeader ? "머리말" : "꼬리말";
        uint section = requested.Section ?? 0;
        NativeHeaderFooter shown = await worker.GetHeaderFooterAsync(requested, isHeader, CancellationToken.None);
        if (shown.Section == section && shown.ApplyTo == applyTo && shown.Paragraphs.Any(paragraph => paragraph.Text.Length > 0) &&
            !await ConfirmStoryChangeAsync($"{label} 바꾸기", $"지금 {label}의 내용을 지우고 새로 채웁니다.", "바꾸기"))
            return;

        await EnqueueDirectEdit(async () =>
        {
            if (page is not { } current || current.Target != requested.Target)
                return;
            TextSelection? body = activeStory is null ? editorInfo?.Selection : storyReturn;
            if (!await EnsureStoryEditingAsync(current, isHeader))
                return;
            EditResult edit = await worker.EditStoryAsync(current.Target,
                new { kind = "applyHeaderFooterTemplate", section, isHeader, applyTo, template }, CancellationToken.None);
            await RefreshEditedPageAsync(current, edit);
            await ShowStoryAsync(requested.Page, body);
        });
    }

    private async Task DeleteActiveStoryAsync()
    {
        await SettleDirectInputAsync();
        if (activeStory is not { } story || !DocumentActionsAvailable)
            return;
        if (!await ConfirmStoryChangeAsync($"{story.Label} 지우기",
            story.IsHeaderFooter ? $"{story.Scope}을 지웁니다." : $"{story.Label}와 본문의 번호를 함께 지웁니다.", "지우기"))
            return;

        object action = story.IsHeaderFooter
            ? new { kind = "deleteHeaderFooter", section = story.Section, isHeader = story.Kind == NativeStoryKind.Header,
                applyTo = story.ApplyTo ?? 0 }
            : new { kind = "deleteNote" };
        await EnqueueDirectEdit(async () =>
        {
            if (activeStory != story || page is not { } current)
                return;
            TextSelection? body = storyReturn;
            EditResult edit = await worker.EditStoryAsync(current.Target, action, CancellationToken.None);
            await RefreshEditedPageAsync(current, edit);
            if (story.IsHeaderFooter)
                await ReturnToBodyAsync(body);
            else
                await ShowBodyCaretAsync();
        });
    }

    private async Task<bool> ConfirmStoryChangeAsync(string title, string message, string action)
    {
        if (Root.XamlRoot is not { } root)
            return false;
        editorBusy = true;
        RefreshButtons();
        try
        {
            return await new ContentDialog
            {
                XamlRoot = root,
                Title = title,
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = action,
                CloseButtonText = "취소",
                DefaultButton = ContentDialogButton.Close,
            }.ShowAsync() == ContentDialogResult.Primary;
        }
        finally
        {
            editorBusy = false;
            RefreshButtons();
            RestorePageEditFocus();
        }
    }

    private bool TryLeaveStoryKey(KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Escape || activeStory is null || IsKeyPressed(VirtualKey.Control) ||
            IsKeyPressed(VirtualKey.Shift) || !CanQueueDirectEdit)
            return false;
        _ = EnqueueDirectEdit(LeaveStoryAsync);
        return true;
    }

    private async Task LeaveStoryAsync()
    {
        if (activeStory is not { } story || page is not { } current)
            return;
        if (story.IsHeaderFooter)
        {
            await ReturnToBodyAsync(storyReturn);
            return;
        }
        EditResult edit = await worker.EditStoryAsync(current.Target, new { kind = "leave" }, CancellationToken.None);
        await RefreshEditedPageAsync(current, edit);
        await ShowBodyCaretAsync();
    }

    /// <summary>머리말로 들어오기 전 본문 자리로 돌아간다. 그 자리가 없어졌으면 그 구역 앞으로 간다.</summary>
    private async Task ReturnToBodyAsync(TextSelection? body)
    {
        if (page is not { } current)
            return;
        CancellationToken token = CancellationToken.None;
        EditResult edit;
        try
        {
            edit = body is { Focus.CellPath.Length: 0 }
                ? await worker.SetSelectionAsync(current.Target, body, token)
                : await worker.EditStoryAsync(current.Target, new { kind = "leave" }, token);
        }
        catch (NativeRequestException) when (body is not null)
        {
            edit = await worker.EditStoryAsync(current.Target, new { kind = "leave" }, token);
        }
        await RefreshEditedPageAsync(current, edit);
        await ShowBodyCaretAsync();
    }

    private async Task ShowBodyCaretAsync()
    {
        AdoptStory(null, leave: true);
        EmptyInputControl();
        preferredX = null;
        await UpdateDirectGeometryAsync(followCaret: true, focus: true);
    }

    private async Task RunStoryActionAsync(object action)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable)
            return;
        await EnqueueDirectEdit(async () =>
        {
            if (activeStory is null || page is not { } current)
                return;
            EditResult edit = await worker.EditStoryAsync(current.Target, action, CancellationToken.None);
            await RefreshEditedPageAsync(current, edit);
            await UpdateDirectGeometryAsync(followCaret: true, focus: true);
        });
    }

    private bool CanInsertNote => activeStory is null && TryGetInsertionCaret(true, out _, out _);

    private async Task InsertNoteAsync(bool endnote)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || !CanInsertNote)
            return;
        await EnqueueDirectEdit(async () =>
        {
            if (!CanInsertNote || page is not { } current)
                return;
            EditResult edit = await worker.EditStoryAsync(current.Target, new { kind = "insertNote", endnote },
                CancellationToken.None);
            await RefreshEditedPageAsync(current, edit);
            await ShowStoryAsync(null, null);
        });
    }

    private async Task<NativeStoryKind?> FindContextNoteAsync(PageInfo current)
    {
        if (!storyTextAvailable || activeStory is not null || editorInfo is not { Editing: true, Selection: { } range } info ||
            info.Target != current.Target || !SamePosition(range.Anchor, range.Focus))
            return null;
        try
        {
            return await worker.FindNoteAsync(current.Target, range.Focus, CancellationToken.None);
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException)
        {
            Debug.WriteLine(error);
            return null;
        }
    }

    private void AddStoryContextActions(MenuFlyout menu, NativeStoryKind? note)
    {
        if (note is { } kind)
            menu.Items.Add(ContextAction(kind == NativeStoryKind.Endnote ? "미주 글로 가기" : "각주 글로 가기",
                "ContextOpenNote", async (_, _) => await OpenContextNoteAsync(), true));
        if (activeStory is not null)
            menu.Items.Add(ContextAction("본문으로", "ContextLeaveStory",
                async (_, _) => await EnqueueDirectEdit(LeaveStoryAsync), true, "Esc"));
    }

    private Task OpenContextNoteAsync() => EnqueueDirectEdit(async () =>
    {
        if (page is not { } current)
            return;
        EditResult edit = await worker.EditStoryAsync(current.Target, new { kind = "openNote" }, CancellationToken.None);
        await RefreshEditedPageAsync(current, edit);
        await ShowStoryAsync(null, null);
    });

    private async void OnPageHideClicked(object sender, RoutedEventArgs args)
    {
        await SettleDirectInputAsync();
        if (!storyTextAvailable || !DocumentActionsAvailable || page is not { } requested || Root.XamlRoot is not { } root)
            return;

        NativePageHide? changed = null;
        editorBusy = true;
        RefreshButtons();
        try
        {
            NativePageHide hidden = await worker.GetPageHideAsync(requested, CancellationToken.None);
            changed = await ShowPageHideDialogAsync(root, requested, hidden);
            if (changed == hidden)
                changed = null;
        }
        catch (Exception error)
        {
            if (!closing)
                StatusText.Text = "감추기를 열 수 없습니다. " + error.Message;
        }
        finally
        {
            editorBusy = false;
            RefreshButtons();
            RestorePageEditFocus();
        }
        if (changed is not { } hide || !DocumentActionsAvailable)
            return;

        await EnqueueDirectEdit(async () =>
        {
            if (page is not { } current || current.Target != requested.Target ||
                !await EnsureStoryEditingAsync(requested, isHeader: true))
                return;
            EditResult edit = await worker.EditStoryAsync(current.Target,
                new { kind = "setPageHide", page = requested.Page, hide }, CancellationToken.None);
            await RefreshEditedPageAsync(current, edit);
            await UpdateDirectGeometryAsync(followCaret: false, focus: directEditing);
        });
    }

    private static async Task<NativePageHide?> ShowPageHideDialogAsync(XamlRoot root, PageInfo page, NativePageHide hidden)
    {
        var choices = new[]
        {
            Choice("머리말", "PageHideHeader", hidden.Header), Choice("꼬리말", "PageHideFooter", hidden.Footer),
            Choice("바탕쪽", "PageHideMaster", hidden.MasterPage), Choice("쪽 테두리", "PageHideBorder", hidden.Border),
            Choice("쪽 배경", "PageHideFill", hidden.Fill), Choice("쪽 번호", "PageHideNumber", hidden.PageNumber),
        };
        var content = new StackPanel { Spacing = 4 };
        content.Children.Add(new TextBlock { Text = $"{page.Page + 1}쪽에서 감출 것을 고르세요.", TextWrapping = TextWrapping.Wrap });
        foreach (CheckBox choice in choices)
            content.Children.Add(choice);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "감추기",
            Content = content,
            PrimaryButtonText = "적용",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return null;
        bool On(int index) => choices[index].IsChecked == true;
        return new(On(0), On(1), On(2), On(3), On(4), On(5));

        static CheckBox Choice(string label, string id, bool value)
        {
            var box = new CheckBox { Content = label, IsChecked = value };
            AutomationProperties.SetAutomationId(box, id);
            return box;
        }
    }
}
