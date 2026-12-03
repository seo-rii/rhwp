using Microsoft.UI.Xaml;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Storage.Streams;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private const string RichClipboardFormat = "application/vnd.rhwp.fragment.v1+hwpx";

    private void OnCopyClicked(object sender, RoutedEventArgs args) => EnqueueClipboardAction(VirtualKey.C);
    private void OnCutClicked(object sender, RoutedEventArgs args) => EnqueueClipboardAction(VirtualKey.X);
    private void OnPasteClicked(object sender, RoutedEventArgs args) => EnqueueClipboardAction(VirtualKey.V);

    private void EnqueueClipboardAction(VirtualKey key)
    {
        if (!HasActiveComposition)
            _ = EnqueueDirectEdit(() => ApplyClipboardAsync(key));
    }

    private async Task ApplyClipboardAsync(VirtualKey key)
    {
        if (page is not PageInfo current) return;
        var token = CancellationToken.None;
        var selection = editorInfo?.Selection;
        bool rich = await worker.SupportsClipboardFragmentsAsync(token);
        EditResult edit;
        if (key == VirtualKey.V)
        {
            if (!directEditing || selection is null) return;
            DataPackageView source = Clipboard.GetContent();
            if (rich && source.Contains(RichClipboardFormat))
            {
                if (await source.GetDataAsync(RichClipboardFormat) is not IRandomAccessStream stream)
                    throw new InvalidDataException("클립보드에서 문서 조각을 읽을 수 없습니다.");
                using (stream)
                {
                    if (stream.Size is 0 or > NativeWorkerDispatcher.MaxClipboardFragmentBytes)
                        throw new InvalidDataException("문서 조각 크기가 올바르지 않습니다.");
                    var bytes = new byte[checked((int)stream.Size)];
                    stream.Seek(0);
                    using var input = stream.AsStreamForRead();
                    await input.ReadExactlyAsync(bytes, token);
                    edit = await worker.PasteFragmentAsync(current.Target, bytes, token);
                }
            }
            else if (selection.Focus.CellPath.Length == 0 && source.Contains(StandardDataFormats.Html))
            {
                string html = HtmlFormatHelper.GetStaticFragment(await source.GetHtmlFormatAsync());
                if (html.Length == 0) return;
                edit = await worker.PasteHtmlAsync(current.Target, html, token);
            }
            else if (source.Contains(StandardDataFormats.Text))
            {
                string text = await source.GetTextAsync();
                if (text.Length == 0) return;
                edit = await worker.PasteTextAsync(current.Target, text, token);
            }
            else return;
        }
        else
        {
            var picture = selectedPicture?.Picture.Address;
            var table = selectedTable?.Context.Position ?? (selectedTableCells is { Phase: CellSelectionPhase.WholeTable } whole
                ? whole.Selection.Anchor : null);
            bool textRange = directEditing && selection is not null && !SamePosition(selection.Anchor, selection.Focus);
            if (picture is null && table is null && !textRange) return;
            if (!rich && (picture is not null || table is not null)) return;
            object source = picture is not null ? new { kind = "picture", address = picture } :
                table is not null ? new { kind = "table", position = table } : new { kind = "text", selection };
            ClipboardFragment? fragment = rich ? await worker.CopyFragmentAsync(current.Target, source, token) : null;
            ClipboardSelection copied = fragment?.Selection ?? await worker.CopySelectionAsync(current.Target, token);
            var data = new DataPackage();
            data.SetText(copied.PlainText);
            if (!string.IsNullOrEmpty(copied.Html)) data.SetHtmlFormat(HtmlFormatHelper.CreateHtmlFormat(copied.Html));
            using var portable = fragment is null ? null : new InMemoryRandomAccessStream();
            if (portable is not null && fragment is not null)
            {
                if (await portable.WriteAsync(fragment.Bytes.AsBuffer()) != fragment.Bytes.Length)
                    throw new IOException("문서 조각 전체를 클립보드에 기록할 수 없습니다.");
                portable.Seek(0);
                data.SetData(RichClipboardFormat, portable);
            }
            Clipboard.SetContent(data);
            Clipboard.Flush();
            if (key == VirtualKey.C) return;
            if (table is not null || picture is not null)
            {
                await DeleteSelectedObjectAsync(current, table, picture);
                return;
            }
            edit = rich ? await worker.RemoveFragmentAsync(current.Target, source, token)
                : await worker.CutSelectionAsync(current.Target, selection!, token);
        }

        preferredX = null;
        await RefreshEditedPageAsync(current, edit);
        await UpdateDirectGeometryAsync(followCaret: true);
        RestorePageEditFocus();
    }

    private void RefreshClipboardActions(bool available)
    {
        bool canPaste = available && directEditing && editorInfo?.Selection is not null;
        bool hasRange = canPaste && editorInfo?.Selection is { } selection &&
            !SamePosition(selection.Anchor, selection.Focus);
        bool hasObject = available && (selectedPicture is not null || selectedTable is not null ||
            selectedTableCells is { Phase: CellSelectionPhase.WholeTable });
        CopyMenuItem.IsEnabled = hasRange || hasObject;
        CutMenuItem.IsEnabled = hasRange || hasObject;
        PasteMenuItem.IsEnabled = canPaste;
    }
}
