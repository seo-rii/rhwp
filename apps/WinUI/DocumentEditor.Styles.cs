using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

/// <summary>스타일 만들기·고치기·지우기와 모양 복사.</summary>
public sealed partial class DocumentEditor
{
    private const int StyleNameUnits = 250;
    private const int StyleLimit = 256;
    private MenuFlyoutItem? styleManagerItem;
    private MenuFlyoutItem? copyFormatItem;
    private MenuFlyoutItem? pasteFormatItem;
    /// <summary>모양을 복사해 둔 문서. 한 번 붙이면 비운다.</summary>
    private ulong? copiedFormatDocument;

    private enum StyleCommand { Apply, Create, Edit, Delete }
    private sealed record StyleChoice(StyleCommand Command, NativeStyle Style);

    /// <summary>스타일 창과 글자·문단 모양 창을 오가는 동안 지닌 값.</summary>
    private sealed class StyleDraft(NativeStyle? existing, JsonObject values)
    {
        public NativeStyle? Existing { get; } = existing;
        /// <summary>글자·문단 모양 창에 보일 값. 창에서 바꾸면 따라 바뀐다.</summary>
        public JsonObject Values { get; } = values;
        public string Name = existing?.Name ?? "";
        public string EnglishName = existing?.EnglishName ?? "";
        public bool CharacterStyle = existing?.CharacterStyle ?? false;
        public byte? NextStyleId = existing?.NextStyleId;
        public JsonObject Character { get; } = [];
        public JsonObject Paragraph { get; } = [];
    }

    private void AddStyleMenu()
    {
        styleManagerItem = StoryMenuItem("스타일 관리…", "ManageStyles", ManageStylesAsync);
        copyFormatItem = StoryMenuItem("모양 복사", "CopyFormat", CopyFormatAsync);
        pasteFormatItem = StoryMenuItem("복사한 모양 붙이기", "PasteFormat", PasteFormatAsync);
        MenuFlyoutItemBase after = FormattingMenu.Items.First(item => item is MenuFlyoutItem { Text: "문단 양식…" });
        InsertAfter(FormattingMenu.Items, after, styleManagerItem, CreateListMenu(), new MenuFlyoutSeparator(),
            copyFormatItem, pasteFormatItem);
        UpdateShortcutHints();
    }

    private void RefreshStyleMenu(bool available)
    {
        if (styleManagerItem is null || copyFormatItem is null || pasteFormatItem is null)
            return;
        styleManagerItem.IsEnabled = available;
        bool target = available && TextShapeTarget() is not null;
        copyFormatItem.IsEnabled = target;
        pasteFormatItem.IsEnabled = target && page?.Target.DocumentId == copiedFormatDocument;
        RefreshListMenu(available);
    }

    private async Task ManageStylesAsync()
    {
        await SettleDirectInputAsync();
        byte selected = 0;
        // 만들거나 고친 뒤에는 바뀐 목록을 다시 보여 준다.
        while (DocumentActionsAvailable && page is { } current)
        {
            DocumentTarget target = current.Target;
            if (await TryReadAsync(async () => await worker.GetStylesAsync(target, CancellationToken.None)) is not { Length: > 0 } styles)
                return;
            bool placed = TextShapeTarget() is not null;
            StyleChoice? choice = null;
            await RunReferenceDialogAsync(async root =>
            {
                choice = await ShowStylesDialogAsync(root, styles, selected, placed);
                return null;
            });
            if (choice is null)
                return;
            selected = choice.Style.Id;
            switch (choice.Command)
            {
                case StyleCommand.Apply:
                    await QueueFormattingAsync(false, (sheet, _, cells) => worker.ApplyParagraphStyleAsync(sheet.Target,
                        choice.Style.Id, CancellationToken.None, cells));
                    return;
                case StyleCommand.Delete:
                    if (await RunReferenceDialogAsync(root => ConfirmStyleDeletionAsync(root, choice.Style)) is { } delete)
                    {
                        await ApplyToolEditAsync(target, live => worker.EditStyleAsync(live, delete, CancellationToken.None));
                        selected = 0;
                    }
                    break;
                default:
                    if (await EditStyleDraftAsync(target, styles, choice.Command == StyleCommand.Edit ? choice.Style : null) is not { } action)
                        break;
                    if (choice.Command == StyleCommand.Create)
                        selected = (byte)styles.Length;
                    await ApplyToolEditAsync(target, live => worker.EditStyleAsync(live, action, CancellationToken.None));
                    break;
            }
        }
    }

    private static async Task<StyleChoice?> ShowStylesDialogAsync(XamlRoot root, NativeStyle[] styles, byte selected,
        bool placed)
    {
        StyleChoice? choice = null;
        var list = new ListView
        {
            ItemsSource = styles.Select(style => style.CharacterStyle ? style.Name + " (글자)" : style.Name).ToArray(),
            SelectionMode = ListViewSelectionMode.Single, SelectedIndex = Math.Min(selected, styles.Length - 1),
            MaxHeight = 320, MinWidth = 340,
        };
        AutomationProperties.SetAutomationId(list, "StyleItems");
        AutomationProperties.SetName(list, "스타일");
        ContentDialog dialog = null!;
        void Choose(StyleCommand command)
        {
            choice = new(command, styles[Math.Max(0, list.SelectedIndex)]);
            dialog.Hide();
        }
        Button create = ToolButton("새로 만들기…", "StyleCreate", () => Choose(StyleCommand.Create));
        Button edit = ToolButton("고치기…", "StyleEdit", () => Choose(StyleCommand.Edit));
        Button delete = ToolButton("지우기…", "StyleDelete", () => Choose(StyleCommand.Delete));
        dialog = CreateReferenceDialog(root, "스타일", new StackPanel
        {
            Spacing = 12,
            Children = { list, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { create, edit, delete } } },
        }, "문단에 적용");
        dialog.CloseButtonText = "닫기";
        void Refresh()
        {
            NativeStyle? style = list.SelectedIndex >= 0 ? styles[list.SelectedIndex] : null;
            create.IsEnabled = placed && styles.Length < StyleLimit;
            edit.IsEnabled = style is not null;
            delete.IsEnabled = style is { Id: > 0 };
            dialog.IsPrimaryButtonEnabled = placed && style is { CharacterStyle: false };
        }
        list.SelectionChanged += (_, _) => Refresh();
        dialog.Opened += (_, _) => list.ScrollIntoView(list.SelectedItem);
        Refresh();
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            choice = new(StyleCommand.Apply, styles[list.SelectedIndex]);
        return choice;
    }

    private static async Task<object?> ConfirmStyleDeletionAsync(XamlRoot root, NativeStyle style)
    {
        ContentDialog dialog = CreateReferenceDialog(root, "스타일 지우기", new TextBlock
        {
            Text = $"‘{style.Name}’ 스타일을 지울까요? 이 스타일을 쓰는 문단은 바탕글로 바뀝니다.", TextWrapping = TextWrapping.Wrap,
        }, "지우기");
        dialog.IsPrimaryButtonEnabled = true;
        dialog.DefaultButton = ContentDialogButton.Close;
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? new { kind = "delete", id = style.Id } : null;
    }

    private async Task<object?> EditStyleDraftAsync(DocumentTarget target, NativeStyle[] styles, NativeStyle? existing)
    {
        CancellationToken token = CancellationToken.None;
        JsonObject? values = null;
        if (existing is not null)
            values = await TryReadAsync(async () => await worker.GetStyleShapeAsync(target, existing.Id, token));
        else if (TextShapeTarget() is { } at)
        {
            // 새 스타일은 커서가 있는 문단의 모양에서 시작한다.
            TextPosition focus = at.Selection.Focus;
            values = await TryReadAsync(async () => (await worker.ReadTextShapeAsync(target, new(focus, focus), false, token)).Values);
        }
        if (values is null)
            return null;
        var draft = new StyleDraft(existing, values);
        // 창은 한 번에 하나만 뜨므로 글자·문단 모양을 고친 뒤 스타일 창으로 돌아온다.
        while (DocumentActionsAvailable && page?.Target == target)
        {
            bool? paragraph = null;
            object? action = await RunReferenceDialogAsync(root => ShowStyleDraftDialogAsync(root, styles, draft,
                chosen => paragraph = chosen));
            if (paragraph is not { } shape)
                return action;
            await RunReferenceDialogAsync(async _ =>
            {
                var form = new TextShapeDialog(Root, draft.Values[shape ? "paragraph" : "character"]!.AsObject(), shape,
                    editable: true, languages: false,
                    systemFontChooserAvailable ? () => worker.GetSystemFontFamiliesAsync(target, token) : null);
                await form.ShowAsync(() =>
                {
                    if (form.TakeChanges() is { } changed)
                        TextShapePatch.Merge(shape ? draft.Paragraph : draft.Character, changed);
                    return Task.CompletedTask;
                });
                return null;
            });
        }
        return null;
    }

    private static async Task<object?> ShowStyleDraftDialogAsync(XamlRoot root, NativeStyle[] styles, StyleDraft draft,
        Action<bool> editShape)
    {
        TextBox name = ToolText("스타일 이름", "StyleName", draft.Name, StyleNameUnits);
        TextBox english = ToolText("영문 이름", "StyleEnglishName", draft.EnglishName, StyleNameUnits);
        var kind = new RadioButtons
        {
            Header = "종류", MaxColumns = 2, Items = { "문단", "글자" }, SelectedIndex = draft.CharacterStyle ? 1 : 0,
            IsEnabled = draft.Existing is null,
        };
        AutomationProperties.SetAutomationId(kind, "StyleKind");
        NativeStyle[] paragraphs = [.. styles.Where(style => !style.CharacterStyle)];
        string[] choices = [.. paragraphs.Select(style => style.Name)];
        if (draft.Existing is null)
            choices = ["이 스타일", .. choices];
        int shift = draft.Existing is null ? 1 : 0;
        int next = Array.FindIndex(paragraphs, style => style.Id == draft.NextStyleId);
        ComboBox follow = ToolChoice("다음 문단에 적용할 스타일", "StyleNext", choices, next < 0 && shift == 0 ? -1 : next + shift);
        ContentDialog dialog = null!;
        void Keep()
        {
            draft.Name = name.Text;
            draft.EnglishName = english.Text;
            draft.CharacterStyle = kind.SelectedIndex == 1;
            draft.NextStyleId = follow.SelectedIndex >= shift ? paragraphs[follow.SelectedIndex - shift].Id : draft.Existing?.NextStyleId;
        }
        void Edit(bool paragraph)
        {
            Keep();
            editShape(paragraph);
            dialog.Hide();
        }
        Button character = ToolButton("글자 모양…", "StyleCharacterShape", () => Edit(false));
        Button paragraph = ToolButton("문단 모양…", "StyleParagraphShape", () => Edit(true));
        dialog = CreateReferenceDialog(root, draft.Existing is null ? "스타일 만들기" : "스타일 고치기", new StackPanel
        {
            Spacing = 12, MinWidth = 340,
            Children =
            {
                name, english, kind, follow,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { character, paragraph } },
            },
        }, draft.Existing is null ? "만들기" : "고치기");
        void Refresh()
        {
            bool paragraphs = kind.SelectedIndex != 1;
            follow.IsEnabled = paragraph.IsEnabled = paragraphs;
            string trimmed = name.Text.Trim();
            dialog.IsPrimaryButtonEnabled = trimmed.Length > 0 && !trimmed.Any(char.IsControl) &&
                !styles.Any(style => style.Name == trimmed && style.Id != draft.Existing?.Id);
        }
        name.TextChanged += (_, _) => Refresh();
        kind.SelectionChanged += (_, _) => Refresh();
        Refresh();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return null;
        Keep();
        // 글자 스타일은 문단 모양을 갖지 않는다.
        JsonObject shaped = draft.CharacterStyle ? [] : draft.Paragraph;
        return draft.Existing is { } existing
            ? new
            {
                kind = "update", id = existing.Id, name = draft.Name.Trim(), englishName = draft.EnglishName.Trim(),
                nextStyleId = draft.NextStyleId, character = draft.Character, paragraph = shaped,
            }
            : new
            {
                kind = "create", name = draft.Name.Trim(), englishName = draft.EnglishName.Trim(),
                characterStyle = draft.CharacterStyle, nextStyleId = draft.CharacterStyle ? null : draft.NextStyleId,
                character = draft.Character, paragraph = shaped,
            };
    }

    /// <summary>Alt+C는 복사해 둔 모양이 있고 고른 글이나 셀이 있으면 붙이고, 아니면 복사한다.</summary>
    private Task CopyOrPasteFormatAsync() =>
        pasteFormatItem is { IsEnabled: true } && TextShapeTarget() is { } target &&
        (target.Block is not null || !SamePosition(target.Selection.Anchor, target.Selection.Focus))
            ? PasteFormatAsync() : CopyFormatAsync();

    private async Task CopyFormatAsync()
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || TextShapeTarget() is not { } requested)
            return;
        await EnqueueDirectEdit(async () =>
        {
            CancellationToken token = CancellationToken.None;
            TextPosition focus = requested.Selection.Focus;
            if (page?.Target != requested.Page.Target)
                return;
            if (editorInfo is not { Editing: true } info || info.Target != requested.Page.Target)
                editorInfo = await worker.BeginEditAsync(requested.Page.Target, new(focus, focus), token);
            await worker.CopyFormatAsync(requested.Page.Target, focus, token);
            copiedFormatDocument = requested.Page.Target.DocumentId;
            StatusText.Text = "모양을 복사했습니다. 바꿀 글이나 셀을 고르고 Alt+C를 누르세요.";
        });
        RefreshStyleMenu(DocumentActionsAvailable);
    }

    private async Task PasteFormatAsync()
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || TextShapeTarget() is not { } requested ||
            copiedFormatDocument != requested.Page.Target.DocumentId)
            return;
        await EnqueueDirectEdit(async () =>
        {
            if (TextShapeTarget() is not { } active || active.Page.Target != requested.Page.Target)
                return;
            CancellationToken token = CancellationToken.None;
            if (editorInfo is not { Editing: true } info || info.Target != active.Page.Target)
            {
                TextPosition focus = active.Selection.Focus;
                editorInfo = await worker.BeginEditAsync(active.Page.Target, new(focus, focus), token);
            }
            EditResult edit = await worker.PasteFormatAsync(active.Page.Target, active.Selection, active.Block is not null,
                token, ExplicitCells(active.Block));
            copiedFormatDocument = null;
            StatusText.Text = "";
            formattingRead?.Cancel();
            lastFormattingContext = null;
            if (!edit.Outcome.DocumentChanged)
                return;
            await RefreshEditedPageAsync(active.Page, edit);
            if (active.Block is { } block)
                await RestoreFormattedCellBlockAsync(block, edit.Target);
            else
                await UpdateDirectGeometryAsync(followCaret: false, focus: true);
        });
        RefreshStyleMenu(DocumentActionsAvailable);
    }
}
