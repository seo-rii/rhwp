using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.System;

namespace Rhwp.WinUI;

/// <summary>링크·책갈피·누름틀을 넣고 고치고 지운다.</summary>
public sealed partial class DocumentEditor
{
    private bool referenceEditing;
    private MenuFlyoutItem? bookmarkListItem;
    private MenuFlyoutItem? fillFieldsItem;

    private async Task LoadReferenceFeaturesAsync()
    {
        try
        {
            referenceEditing = await worker.SupportsReferenceEditingAsync(CancellationToken.None);
            if (closing || !referenceEditing)
                return;
            bookmarkListItem = StoryMenuItem("책갈피 목록…", "BookmarkList", ManageBookmarksAsync);
            InsertMenu.Items.Insert(InsertMenu.Items.IndexOf(InsertBookmarkMenuItem) + 1, bookmarkListItem);
            fillFieldsItem = StoryMenuItem("누름틀 채우기…", "FillFields", FillFieldsAsync);
            InsertMenu.Items.Insert(InsertMenu.Items.IndexOf(InsertFieldMenuItem) + 1, fillFieldsItem);
            RefreshInsertReferenceActions();
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
        }
    }

    /// <summary>링크와 누름틀은 본문·표 칸·글상자에 넣고, 책갈피는 머리말과 주석에도 넣는다.</summary>
    private void RefreshReferenceEditing()
    {
        if (!referenceEditing || bookmarkListItem is null || fillFieldsItem is null)
            return;
        InsertHyperlinkMenuItem.Visibility = InsertBookmarkMenuItem.Visibility = InsertFieldMenuItem.Visibility =
            Visibility.Visible;
        bool editing = DocumentActionsAvailable && TryGetReferenceRange(out _, out _);
        TextSelection? range = editing ? editorInfo?.Selection : null;
        InsertBookmarkMenuItem.IsEnabled = editing;
        InsertHyperlinkMenuItem.IsEnabled = range is not null && activeStory is null &&
            SharesTextLeaf(range.Anchor, range.Focus);
        InsertFieldMenuItem.IsEnabled = range is not null && activeStory is null &&
            SamePosition(range.Anchor, range.Focus);
        bookmarkListItem.IsEnabled = fillFieldsItem.IsEnabled = DocumentActionsAvailable && page is not null;
    }

    private bool TryGetReferenceRange([NotNullWhen(true)] out PageInfo? current,
        [NotNullWhen(true)] out TextSelection? range)
    {
        current = page;
        range = null;
        if (!referenceEditing || closing || !directEditing || selectedTableCells is not null || HasActiveComposition ||
            current is null || editorInfo is not { Editing: true, CompositionId: null, Selection: { } selection } info ||
            info.Target != current.Target || info.FontGeneration != current.FontGeneration)
            return false;
        range = selection;
        return true;
    }

    private async Task InsertLinkAsync()
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || !TryGetReferenceRange(out PageInfo? current, out TextSelection? range))
            return;
        // 링크 글 안에 커서가 있으면 새로 넣지 않고 그 링크를 고친다.
        bool caret = SamePosition(range.Anchor, range.Focus);
        NativeDocumentLink? existing = null;
        if (caret && await TryReadAsync(async () => await worker.FindLinkAsync(current.Target, range.Focus, CancellationToken.None))
            is { } link && range.Focus.ScalarOffset > link.Selection.Anchor.ScalarOffset &&
            range.Focus.ScalarOffset < link.Selection.Focus.ScalarOffset)
            existing = link;
        await EditLinkAsync(current.Target, range, existing, caret);
    }

    private async Task EditLinkAsync(DocumentTarget target, TextSelection range, NativeDocumentLink? existing, bool caret)
    {
        NativeBookmark[] bookmarks = await TryReadAsync(async () => await worker.GetBookmarksAsync(target, CancellationToken.None)) ?? [];
        object? action = await RunReferenceDialogAsync(root => ShowLinkDialogAsync(root, range.Focus, existing, bookmarks, caret));
        await ApplyReferenceAsync(target, action);
    }

    private static async Task<object?> ShowLinkDialogAsync(XamlRoot root, TextPosition position,
        NativeDocumentLink? existing, NativeBookmark[] bookmarks, bool caret)
    {
        var kind = new RadioButtons
        {
            Header = "연결할 곳", MaxColumns = 2, Items = { "웹·메일 주소", "책갈피" },
            SelectedIndex = existing?.Bookmark is null ? 0 : 1,
        };
        AutomationProperties.SetAutomationId(kind, "LinkKind");
        var address = new TextBox
        {
            Header = "주소", PlaceholderText = "https://example.com", Text = existing?.Url ?? "",
            MaxLength = ReferenceText.LinkBytes, IsSpellCheckEnabled = false,
        };
        AutomationProperties.SetAutomationId(address, "LinkAddress");
        string[] names = [.. bookmarks.Select(mark => mark.Name).Distinct()];
        var bookmark = new ComboBox
        {
            Header = "책갈피", ItemsSource = names, HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = names.Length == 0 ? "문서에 책갈피가 없습니다" : "책갈피를 고르세요",
            IsEnabled = names.Length > 0, SelectedItem = existing?.Bookmark,
        };
        AutomationProperties.SetAutomationId(bookmark, "LinkBookmark");
        var text = new TextBox
        {
            Header = "표시할 글", Text = existing?.Text ?? "", MaxLength = ReferenceText.LinkBytes,
            Visibility = existing is not null || caret ? Visibility.Visible : Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(text, "LinkText");
        var content = new StackPanel { Spacing = 12, MinWidth = 360, Children = { kind, address, bookmark, text } };
        var dialog = CreateReferenceDialog(root, existing is null ? "링크 넣기" : "링크 고치기", content,
            existing is null ? "넣기" : "바꾸기");

        // 표시할 글을 비우면 연결할 곳을 그대로 보여 준다.
        string Shown() => text.Text.Length > 0 ? text.Text
            : kind.SelectedIndex == 0 ? address.Text.Trim() : bookmark.SelectedItem as string ?? "";
        void Refresh()
        {
            bool web = kind.SelectedIndex == 0;
            address.Visibility = web ? Visibility.Visible : Visibility.Collapsed;
            bookmark.Visibility = web ? Visibility.Collapsed : Visibility.Visible;
            dialog.IsPrimaryButtonEnabled = (web
                ? ReferenceText.Fits(address.Text, ReferenceText.LinkBytes) : bookmark.SelectedItem is string) &&
                (text.Visibility == Visibility.Collapsed || ReferenceText.Fits(Shown(), ReferenceText.LinkBytes));
        }
        kind.SelectionChanged += (_, _) => Refresh();
        address.TextChanged += (_, _) => Refresh();
        bookmark.SelectionChanged += (_, _) => Refresh();
        text.TextChanged += (_, _) => Refresh();
        Refresh();

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return null;
        object destination = kind.SelectedIndex == 0
            ? new { url = ReferenceText.CompleteAddress(address.Text) } : new { bookmark = bookmark.SelectedItem as string };
        if (existing is null)
            return new { kind = "insertLink", destination, text = caret ? Shown() : null };
        return new
        {
            kind = "updateLink", position, fieldId = existing.FieldId, destination,
            text = Shown() == existing.Text ? null : Shown(),
        };
    }

    private Task RemoveLinkAsync(DocumentTarget target, TextPosition position, NativeDocumentLink link) =>
        ApplyReferenceAsync(target, new { kind = "removeLink", position, fieldId = link.FieldId });

    private async Task InsertBookmarkAsync()
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || !TryGetReferenceRange(out PageInfo? current, out _))
            return;
        object? action = await RunReferenceDialogAsync(async root =>
        {
            var name = new TextBox { Header = "책갈피 이름", MaxLength = ReferenceText.NameBytes };
            AutomationProperties.SetAutomationId(name, "BookmarkName");
            var dialog = CreateReferenceDialog(root, "책갈피 넣기", name, "넣기");
            name.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled =
                ReferenceText.Fits(name.Text, ReferenceText.NameBytes);
            return await dialog.ShowAsync() == ContentDialogResult.Primary
                ? new { kind = "insertBookmark", name = name.Text.Trim() } : null;
        });
        await ApplyReferenceAsync(current.Target, action);
    }

    private sealed record BookmarkChoice(NativeBookmark Bookmark, object? Action);

    private async Task ManageBookmarksAsync()
    {
        await SettleDirectInputAsync();
        // 이름을 바꾸거나 지운 뒤에는 바뀐 목록을 다시 보여 준다.
        while (DocumentActionsAvailable && page is { } current)
        {
            DocumentTarget target = current.Target;
            if (await TryReadAsync(async () => await worker.GetBookmarksAsync(target, CancellationToken.None)) is not { } bookmarks)
                return;
            BookmarkChoice? choice = null;
            await RunReferenceDialogAsync(async root =>
            {
                choice = await ShowBookmarksDialogAsync(root, bookmarks);
                return null;
            });
            if (choice is null)
                return;
            if (choice.Action is null)
            {
                await EnqueueDirectEdit(() => GoToBookmarkAsync(choice.Bookmark));
                return;
            }
            await ApplyReferenceAsync(target, choice.Action);
        }
    }

    private static async Task<BookmarkChoice?> ShowBookmarksDialogAsync(XamlRoot root, NativeBookmark[] bookmarks)
    {
        if (bookmarks.Length == 0)
        {
            await new ContentDialog
            {
                XamlRoot = root, Title = "책갈피", Content = "문서에 책갈피가 없습니다.", CloseButtonText = "닫기",
            }.ShowAsync();
            return null;
        }

        BookmarkChoice? choice = null;
        var list = new ListView
        {
            ItemsSource = bookmarks.Select(mark => mark.Block ? mark.Name + " (범위)" : mark.Name).ToArray(),
            SelectionMode = ListViewSelectionMode.Single, SelectedIndex = 0, MaxHeight = 280, MinWidth = 320,
        };
        AutomationProperties.SetAutomationId(list, "BookmarkItems");
        AutomationProperties.SetName(list, "책갈피");
        var name = new TextBox { Header = "이름", MaxLength = ReferenceText.NameBytes, MinWidth = 180 };
        AutomationProperties.SetAutomationId(name, "BookmarkNewName");
        var rename = new Button { Content = "이름 바꾸기", VerticalAlignment = VerticalAlignment.Bottom };
        var delete = new Button { Content = "지우기", VerticalAlignment = VerticalAlignment.Bottom };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { name, rename, delete } };
        var dialog = CreateReferenceDialog(root, "책갈피", new StackPanel { Spacing = 12, Children = { list, actions } }, "이동");
        dialog.CloseButtonText = "닫기";

        NativeBookmark Selected() => bookmarks[Math.Max(0, list.SelectedIndex)];
        void Refresh()
        {
            dialog.IsPrimaryButtonEnabled = Selected().Selection is not null;
            string typed = name.Text.Trim();
            rename.IsEnabled = typed != Selected().Name && ReferenceText.Fits(typed, ReferenceText.NameBytes) &&
                bookmarks.All(mark => mark.Name != typed);
        }
        void Finish(object action)
        {
            choice = new(Selected(), action);
            dialog.Hide();
        }
        list.SelectionChanged += (_, _) => name.Text = Selected().Name;
        name.TextChanged += (_, _) => Refresh();
        rename.Click += (_, _) => Finish(new
        {
            kind = "renameBookmark", place = Selected().Place, control = Selected().Control, name = name.Text.Trim(),
        });
        delete.Click += (_, _) => Finish(new
        {
            kind = "deleteBookmark", place = Selected().Place, control = Selected().Control,
        });
        name.Text = Selected().Name;
        Refresh();
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? new(Selected(), null) : choice;
    }

    private async Task GoToBookmarkAsync(NativeBookmark bookmark)
    {
        if (page is not { } current || bookmark.Selection is not { } place)
            return;
        TextSelection? body = activeStory is null ? editorInfo?.Selection : storyReturn;
        if (!await EnsureStoryEditingAsync(current, isHeader: true))
            return;
        EditResult edit = await worker.SetSelectionAsync(current.Target, place, CancellationToken.None);
        await RefreshEditedPageAsync(current, edit);
        await ShowStoryAsync(null, body);
    }

    private async Task InsertFieldAsync()
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || !TryGetReferenceRange(out PageInfo? current, out _))
            return;
        object? action = await RunReferenceDialogAsync(async root =>
            await ShowFieldDialogAsync(root, null) is { } field ? new { kind = "insertField", field } : null);
        await ApplyReferenceAsync(current.Target, action);
    }

    private async Task UpdateFieldAsync(DocumentTarget target, NativeFormField existing)
    {
        object? action = await RunReferenceDialogAsync(async root =>
            await ShowFieldDialogAsync(root, existing.Properties) is { } field && field != existing.Properties
                ? new { kind = "updateField", fieldId = existing.FieldId, field } : null);
        await ApplyReferenceAsync(target, action);
    }

    private static async Task<NativeFieldProperties?> ShowFieldDialogAsync(XamlRoot root, NativeFieldProperties? existing)
    {
        TextBox Input(string label, string id, string value, int limit)
        {
            var input = new TextBox { Header = label, Text = value, MaxLength = limit };
            AutomationProperties.SetAutomationId(input, id);
            return input;
        }

        var guide = Input("안내문", "FieldGuide", existing?.Guide ?? "입력하세요", ReferenceText.GuideBytes);
        var name = Input("이름", "FieldName", existing?.Name ?? "", ReferenceText.NameBytes);
        var memo = Input("도움말", "FieldMemo", existing?.Memo ?? "", ReferenceText.GuideBytes);
        var editable = new CheckBox { Content = "읽기 전용 문서에서도 입력 허용", IsChecked = existing?.Editable ?? true };
        AutomationProperties.SetAutomationId(editable, "FieldEditable");
        var content = new StackPanel { Spacing = 12, MinWidth = 340, Children = { guide, name, memo, editable } };
        var dialog = CreateReferenceDialog(root, existing is null ? "누름틀 넣기" : "누름틀 고치기", content,
            existing is null ? "넣기" : "바꾸기");

        void Refresh() => dialog.IsPrimaryButtonEnabled = ReferenceText.Fits(name.Text, ReferenceText.NameBytes) &&
            ReferenceText.Fits(guide.Text, ReferenceText.GuideBytes, allowEmpty: true) &&
            ReferenceText.Fits(memo.Text, ReferenceText.GuideBytes, allowEmpty: true);
        foreach (TextBox input in new[] { guide, name, memo })
            input.TextChanged += (_, _) => Refresh();
        Refresh();
        return await dialog.ShowAsync() == ContentDialogResult.Primary
            ? new(name.Text.Trim(), guide.Text, memo.Text, editable.IsChecked == true) : null;
    }

    private async Task FillFieldsAsync()
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || page is not { } current ||
            await TryReadAsync(async () => await worker.GetFieldsAsync(current.Target, CancellationToken.None)) is not { } fields)
            return;
        if (fields.Length == 0)
        {
            StatusText.Text = "문서에 누름틀이 없습니다.";
            return;
        }
        object? action = await RunReferenceDialogAsync(root => ShowFillFieldsDialogAsync(root, fields));
        if (action is not null && editorInfo is not { Editing: true })
            await EnqueueDirectEdit(() => EnsureStoryEditingAsync(current, isHeader: true));
        await ApplyReferenceAsync(current.Target, action);
    }

    private static async Task<object?> ShowFillFieldsDialogAsync(XamlRoot root, NativeFilledField[] fields)
    {
        var rows = new StackPanel { Spacing = 12, Margin = new Thickness(0, 0, 16, 0) };
        TextBox[] inputs = [.. fields.Select(field =>
        {
            var input = new TextBox
            {
                Header = field.Name.Length > 0 ? field.Name : "이름 없는 누름틀", Text = field.Value,
                PlaceholderText = field.Guide, MaxLength = ReferenceText.ValueBytes,
            };
            AutomationProperties.SetAutomationId(input, $"FieldValue{field.FieldId}");
            rows.Children.Add(input);
            return input;
        })];
        var dialog = CreateReferenceDialog(root, "누름틀 채우기",
            new ScrollViewer { Content = rows, MaxHeight = 420, MinWidth = 360 }, "채우기");

        NativeFieldValue[] Changed() => [.. fields.Zip(inputs, (field, input) => (field, input.Text))
            .Where(pair => pair.Text != pair.field.Value)
            .Select(pair => new NativeFieldValue(pair.field.FieldId, pair.Text))];
        foreach (TextBox input in inputs)
            input.TextChanged += (_, _) =>
            {
                NativeFieldValue[] changed = Changed();
                dialog.IsPrimaryButtonEnabled = changed.Length > 0 &&
                    changed.All(value => ReferenceText.Fits(value.Value, ReferenceText.ValueBytes, allowEmpty: true));
            };
        return await dialog.ShowAsync() == ContentDialogResult.Primary
            ? new { kind = "fillFields", values = Changed() } : null;
    }

    private sealed record ContextReferences(DocumentTarget Target, TextPosition Position, NativeDocumentLink? Link,
        NativeFormField? Field);

    private async Task<ContextReferences?> FindContextReferencesAsync()
    {
        if (!TryGetReferenceRange(out PageInfo? current, out TextSelection? range) || activeStory is not null ||
            !SharesTextLeaf(range.Anchor, range.Focus))
            return null;
        TextPosition position = range.Focus;
        return new(current.Target, position,
            await TryReadAsync(async () => await worker.FindLinkAsync(current.Target, position, CancellationToken.None)),
            await TryReadAsync(async () => await worker.FindFieldAsync(current.Target, position, CancellationToken.None)));
    }

    private void AddReferenceContextActions(MenuFlyout menu, ContextReferences? found)
    {
        if (found is { Link: { } link })
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(ContextAction("링크 열기", "ContextOpenLink", async (_, _) => await OpenLinkAsync(link), true,
                "Ctrl+클릭"));
            menu.Items.Add(ContextAction("링크 고치기…", "ContextEditLink", async (_, _) =>
                await EditLinkAsync(found.Target, new(found.Position, found.Position), link, caret: true), true));
            menu.Items.Add(ContextAction("링크 지우기", "ContextRemoveLink", async (_, _) =>
                await RemoveLinkAsync(found.Target, found.Position, link), true));
        }
        if (found is { Field: { } field })
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(ContextAction("누름틀 고치기…", "ContextEditField", async (_, _) =>
                await UpdateFieldAsync(found.Target, field), true));
            menu.Items.Add(ContextAction("누름틀 지우기", "ContextRemoveField", async (_, _) =>
                await ApplyReferenceAsync(found.Target, new { kind = "removeField", position = found.Position }), true));
        }
    }

    /// <summary>웹과 메일 주소만 밖에서 연다. 문서가 가리키는 파일이나 프로그램은 실행하지 않는다.</summary>
    private async Task OpenLinkAsync(NativeDocumentLink link)
    {
        if (link.Bookmark is { } name)
        {
            await EnqueueDirectEdit(async () =>
            {
                if (page is not { } current)
                    return;
                NativeBookmark[] bookmarks = await worker.GetBookmarksAsync(current.Target, CancellationToken.None);
                if (bookmarks.FirstOrDefault(mark => mark.Name == name && mark.Selection is not null) is { } bookmark)
                    await GoToBookmarkAsync(bookmark);
                else
                    StatusText.Text = $"'{name}' 책갈피를 찾을 수 없습니다.";
            });
            return;
        }
        if (link.Destination is not (NativeLinkKind.Web or NativeLinkKind.Mail) ||
            !Uri.TryCreate(link.Url, UriKind.Absolute, out Uri? address))
        {
            StatusText.Text = $"이 주소는 열지 않습니다. {link.Url}";
            return;
        }
        if (!await Launcher.LaunchUriAsync(address))
            StatusText.Text = $"링크를 열 수 없습니다. {link.Url}";
    }

    /// <summary>Ctrl+클릭한 자리에 링크가 있으면 열고, 없으면 표 칸을 고른다.</summary>
    private async Task FollowLinkOrToggleCellAsync(PageInfo current, Point location)
    {
        if (referenceEditing && page?.Target == current.Target &&
            await worker.HitTestAsync(current, location.X, location.Y, CancellationToken.None) is { } hit &&
            await TryReadAsync(async () => await worker.FindLinkAsync(current.Target, hit.Position, CancellationToken.None)) is { } link &&
            (await worker.GetSelectionRectanglesAsync(current, link.Selection, CancellationToken.None))
                .Any(part => part.Page == current.Page && ContainsContextPoint(part.Bounds, location)))
        {
            // 책갈피로 가는 편집은 지금 도는 차례가 끝난 뒤에 넣는다.
            DispatcherQueue.TryEnqueue(async () => await OpenLinkAsync(link));
            return;
        }
        await ToggleTableCellAsync(current, location);
    }

    private static async Task<T?> TryReadAsync<T>(Func<Task<T?>> read) where T : class
    {
        try
        {
            return await read();
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException)
        {
            Debug.WriteLine(error);
            return null;
        }
    }

    private async Task<object?> RunReferenceDialogAsync(Func<XamlRoot, Task<object?>> show)
    {
        if (Root.XamlRoot is not { } root)
            return null;
        editorBusy = true;
        RefreshButtons();
        try
        {
            return await show(root);
        }
        catch (Exception error)
        {
            StatusText.Text = "입력 창을 열 수 없습니다. " + error.Message;
            return null;
        }
        finally
        {
            editorBusy = false;
            RefreshButtons();
            RestorePageEditFocus();
        }
    }

    private async Task ApplyReferenceAsync(DocumentTarget target, object? action)
    {
        if (action is null || !DocumentActionsAvailable)
            return;
        await EnqueueDirectEdit(async () =>
        {
            if (page is not { } current || current.Target != target)
                return;
            EditResult edit = await worker.EditReferenceAsync(target, action, CancellationToken.None);
            await RefreshEditedPageAsync(current, edit);
            await UpdateDirectGeometryAsync(followCaret: true, focus: true);
        });
    }
}
