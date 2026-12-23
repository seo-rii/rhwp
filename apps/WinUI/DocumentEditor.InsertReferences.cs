using System.Globalization;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private bool documentReferencesAvailable;
    private bool endnoteTextAvailable;

    private (PageInfo Page, TextSelection Range)? ReferenceRange(bool hyperlink)
    {
        if (!documentReferencesAvailable)
            return null;

        if (!hyperlink)
            return TryGetBodyInsertionCaret(out var body, out var caret) ? (body, new(caret, caret)) : null;

        if (closing || !directEditing || selectedTableCells is not null || HasActiveComposition ||
            page is not { } current || editorInfo is not { Editing: true, Selection: { } range } info ||
            info.Target != current.Target || info.FontGeneration != current.FontGeneration ||
            !SharesTextLeaf(range.Anchor, range.Focus) || range.Anchor.ScalarOffset == range.Focus.ScalarOffset)
            return null;

        return (current, range);
    }

    private void RefreshInsertReferenceActions()
    {
        var visibility = documentReferencesAvailable ? Visibility.Visible : Visibility.Collapsed;
        InsertHyperlinkMenuItem.Visibility = visibility;
        InsertBookmarkMenuItem.Visibility = visibility;
        InsertFootnoteMenuItem.Visibility = visibility;
        InsertEndnoteMenuItem.Visibility = documentReferencesAvailable && endnoteTextAvailable
            ? Visibility.Visible : Visibility.Collapsed;
        InsertFieldMenuItem.Visibility = visibility;
        PageRestartNumberMenuItem.Visibility = visibility;
        InsertHyperlinkMenuItem.IsEnabled = DocumentActionsAvailable && ReferenceRange(hyperlink: true) is not null;
        bool bodyCaret = DocumentActionsAvailable && ReferenceRange(hyperlink: false) is not null;
        InsertBookmarkMenuItem.IsEnabled = bodyCaret;
        // 새 엔진은 표 칸에도 주석을 넣고 바로 그 글로 들어간다.
        bool noteCaret = storyTextAvailable ? DocumentActionsAvailable && CanInsertNote : bodyCaret;
        InsertFootnoteMenuItem.IsEnabled = noteCaret;
        InsertEndnoteMenuItem.IsEnabled = noteCaret && endnoteTextAvailable;
        InsertFieldMenuItem.IsEnabled = bodyCaret;
        PageRestartNumberMenuItem.IsEnabled = bodyCaret;
        RefreshReferenceEditing();
    }

    private async void OnInsertReferenceClicked(object sender, RoutedEventArgs args)
    {
        bool hyperlink = ReferenceEquals(sender, InsertHyperlinkMenuItem);
        bool bookmark = ReferenceEquals(sender, InsertBookmarkMenuItem);
        bool endnote = ReferenceEquals(sender, InsertEndnoteMenuItem);
        if (endnote && !endnoteTextAvailable)
            return;
        if (storyTextAvailable && !hyperlink && !bookmark)
        {
            await InsertNoteAsync(endnote);
            return;
        }
        if (referenceEditing && (hyperlink || bookmark))
        {
            await (hyperlink ? InsertLinkAsync() : InsertBookmarkAsync());
            return;
        }

        await RunReferenceDialogAsync(hyperlink, async root =>
        {
            string note = endnote ? "미주" : "각주";
            var input = new TextBox
            {
                Header = hyperlink ? "링크 주소" : bookmark ? "책갈피 이름" : $"{note} 내용",
                MaxLength = hyperlink ? 2048 : bookmark ? 256 : 2048,
            };
            string title = hyperlink ? "하이퍼링크 삽입" : bookmark ? "책갈피 삽입" : $"{note} 삽입";
            var dialog = CreateReferenceDialog(root, title, input, "삽입");
            input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled =
                !string.IsNullOrWhiteSpace(input.Text) && !input.Text.Any(char.IsControl);

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return null;

            string value = input.Text.Trim();
            return hyperlink ? new { kind = "hyperlink", url = value }
                : bookmark ? new { kind = "bookmark", name = value }
                : new { kind = endnote ? "endnoteText" : "footnote", text = value };
        });
    }

    private async void OnInsertFieldClicked(object sender, RoutedEventArgs args)
    {
        if (referenceEditing)
        {
            await InsertFieldAsync();
            return;
        }

        await RunReferenceDialogAsync(hyperlink: false, async root =>
        {
            const int maxNameBytes = 256;
            const int maxGuideBytes = 2048;
            var name = new TextBox { Header = $"이름 (최대 {maxNameBytes}바이트)", MaxLength = maxNameBytes };
            var guide = new TextBox
            {
                Header = $"안내 문구 (선택, 최대 {maxGuideBytes}바이트)",
                Text = "입력하세요",
                MaxLength = maxGuideBytes,
            };
            var content = new StackPanel { Spacing = 10 };
            content.Children.Add(name);
            content.Children.Add(guide);
            var dialog = CreateReferenceDialog(root, "누름틀 삽입", content, "삽입");

            bool CanInsert() => !string.IsNullOrWhiteSpace(name.Text) &&
                !name.Text.Any(char.IsControl) && !guide.Text.Any(char.IsControl) &&
                Encoding.UTF8.GetByteCount(name.Text.Trim()) <= maxNameBytes &&
                Encoding.UTF8.GetByteCount(guide.Text) <= maxGuideBytes;

            name.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = CanInsert();
            guide.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = CanInsert();
            return await dialog.ShowAsync() == ContentDialogResult.Primary && CanInsert()
                ? new { kind = "field", name = name.Text.Trim(), guide = guide.Text }
                : null;
        });
    }

    private async void OnRestartPageNumberClicked(object sender, RoutedEventArgs args)
    {
        await RunReferenceDialogAsync(hyperlink: false, async root =>
        {
            var input = new TextBox { Header = "시작 번호 (1–65535)", Text = "1" };
            var dialog = CreateReferenceDialog(root, "새 쪽 번호로 시작", input, "적용");

            bool TryReadNumber(out ushort number) =>
                ushort.TryParse(input.Text, NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
                number > 0;

            dialog.IsPrimaryButtonEnabled = TryReadNumber(out _);
            input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = TryReadNumber(out _);
            return await dialog.ShowAsync() == ContentDialogResult.Primary && TryReadNumber(out ushort number)
                ? new { kind = "pageNumber", number }
                : null;
        });
    }

    private static ContentDialog CreateReferenceDialog(XamlRoot root, string title, UIElement content,
        string primaryButtonText) =>
        new()
        {
            XamlRoot = root,
            Title = title,
            Content = content,
            PrimaryButtonText = primaryButtonText,
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };

    private async Task RunReferenceDialogAsync(bool hyperlink, Func<XamlRoot, Task<object?>> showDialog)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || Root.XamlRoot is not { } root || ReferenceRange(hyperlink) is not { } requested)
            return;

        editorBusy = true;
        RefreshButtons();
        object? action;
        try
        {
            action = await showDialog(root);
        }
        catch (Exception error)
        {
            StatusText.Text = "입력 창을 열 수 없습니다. " + error.Message;
            return;
        }
        finally
        {
            editorBusy = false;
            RefreshButtons();
            RestorePageEditFocus();
        }

        if (action is null || !DocumentActionsAvailable)
            return;

        await EnqueueDirectEdit(async () =>
        {
            if (ReferenceRange(hyperlink) is not { } current || current.Page.Target != requested.Page.Target ||
                current.Page.FontGeneration != requested.Page.FontGeneration ||
                !SamePosition(current.Range.Anchor, requested.Range.Anchor) ||
                !SamePosition(current.Range.Focus, requested.Range.Focus))
                return;

            EditResult edit = await worker.ApplyDocumentObjectAsync(current.Page.Target, current.Range, action,
                CancellationToken.None);
            await RefreshEditedPageAsync(current.Page, edit);
            await UpdateDirectGeometryAsync(followCaret: true, focus: true);
        });
    }
}
