using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private bool documentReferencesAvailable;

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
        InsertHyperlinkMenuItem.IsEnabled = DocumentActionsAvailable && ReferenceRange(hyperlink: true) is not null;
        bool bodyCaret = DocumentActionsAvailable && ReferenceRange(hyperlink: false) is not null;
        InsertBookmarkMenuItem.IsEnabled = bodyCaret;
        InsertFootnoteMenuItem.IsEnabled = bodyCaret;
    }

    private async void OnInsertReferenceClicked(object sender, RoutedEventArgs args)
    {
        await SettleDirectInputAsync();
        bool hyperlink = ReferenceEquals(sender, InsertHyperlinkMenuItem);
        bool bookmark = ReferenceEquals(sender, InsertBookmarkMenuItem);
        if (!DocumentActionsAvailable || Root.XamlRoot is not { } root || ReferenceRange(hyperlink) is not { } requested)
            return;

        var input = new TextBox
        {
            Header = hyperlink ? "링크 주소" : bookmark ? "책갈피 이름" : "각주 내용",
            MaxLength = hyperlink ? 2048 : bookmark ? 256 : 2048,
        };
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = hyperlink ? "하이퍼링크 삽입" : bookmark ? "책갈피 삽입" : "각주 삽입",
            Content = input,
            PrimaryButtonText = "삽입",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled =
            !string.IsNullOrWhiteSpace(input.Text) && !input.Text.Any(char.IsControl);

        editorBusy = true;
        RefreshButtons();
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;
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

        if (!DocumentActionsAvailable)
            return;

        string value = input.Text.Trim();
        object action = hyperlink ? new { kind = "hyperlink", url = value }
            : bookmark ? new { kind = "bookmark", name = value }
            : new { kind = "footnote", text = value };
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
