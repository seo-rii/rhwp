using Microsoft.UI.Xaml;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Storage.Streams;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private const string RichClipboardFormat = "application/vnd.rhwp.fragment.v1+hwpx";

    private void OnCopyClicked(object sender, RoutedEventArgs args) => EnqueueClipboardAction(VirtualKey.C);
    private void OnCutClicked(object sender, RoutedEventArgs args) => EnqueueClipboardAction(VirtualKey.X);
    private void OnPasteClicked(object sender, RoutedEventArgs args) => EnqueueClipboardAction(VirtualKey.V);
    private void OnPasteTextClicked(object sender, RoutedEventArgs args) =>
        EnqueueClipboardAction(VirtualKey.V, textOnly: true);

    private void EnqueueClipboardAction(VirtualKey key, bool textOnly = false)
    {
        if (!HasActiveComposition)
            _ = EnqueueDirectEdit(() => ApplyClipboardAsync(key, textOnly));
    }

    /// <summary>표·그림이 있거나 표 칸 안이면 개체까지 받는 붙여넣기를 쓴다.</summary>
    private async Task<EditResult?> PasteHtmlAsync(DocumentTarget target, TextSelection selection, string html,
        CancellationToken token)
    {
        bool nested = selection.Focus.CellPath.Length != 0;
        if (typing.HtmlObjectBytes == 0)
            return nested ? null : await worker.PasteHtmlAsync(target, html, token);
        if (!nested && !ClipboardHtml.HasObjects(html))
            return await worker.PasteHtmlAsync(target, html, token);
        html = await Task.Run(() => ClipboardHtml.EmbedImages(html, Path.GetTempPath(), typing.HtmlObjectBytes), token);
        return await worker.PasteHtmlObjectsAsync(target, html, token);
    }

    private async Task<byte[]?> ReadClipboardPictureAsync(DataPackageView source)
    {
        if (pictureLimits is not { InputBytes: > 0 } limits)
            return null;
        if (source.Contains(StandardDataFormats.StorageItems))
        {
            var items = await source.GetStorageItemsAsync();
            if (items.Count == 1 && items[0] is StorageFile file && FileActivation.FirstPicturePath([file.Name]) is not null)
            {
                using var picture = await file.OpenReadAsync();
                return await ReadPictureStreamAsync(picture, limits.InputBytes);
            }
            return null;
        }
        if (!source.Contains(StandardDataFormats.Bitmap))
            return null;

        // 클립보드 그림은 압축하지 않은 DIB일 때가 많다. 잃는 색 없이 PNG로 바꾼다.
        using var bitmap = await (await source.GetBitmapAsync()).OpenReadAsync();
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(bitmap);
        using SoftwareBitmap pixels = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight);
        using var encoded = new InMemoryRandomAccessStream();
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, encoded);
        encoder.SetSoftwareBitmap(pixels);
        await encoder.FlushAsync();
        return await ReadPictureStreamAsync(encoded, limits.InputBytes);
    }

    private static async Task<byte[]> ReadPictureStreamAsync(IRandomAccessStream stream, int maxBytes)
    {
        if (stream.Size == 0 || stream.Size > (ulong)maxBytes)
            throw new InvalidDataException($"그림은 {maxBytes / (1024 * 1024)}MB 이하여야 합니다.");
        var bytes = new byte[checked((int)stream.Size)];
        stream.Seek(0);
        using var input = stream.AsStreamForRead();
        await input.ReadExactlyAsync(bytes);
        return bytes;
    }

    private async Task ApplyClipboardAsync(VirtualKey key, bool textOnly)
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
            if (!textOnly && rich && source.Contains(RichClipboardFormat))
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
            else
            {
                string html = !textOnly && source.Contains(StandardDataFormats.Html)
                    ? HtmlFormatHelper.GetStaticFragment(await source.GetHtmlFormatAsync()) : "";
                byte[]? picture = !textOnly && (html.Length == 0 ? !source.Contains(StandardDataFormats.Text)
                    : ClipboardHtml.IsUnreadableImageOnly(html)) ? await ReadClipboardPictureAsync(source) : null;
                EditResult? pasted = picture is not null ? await worker.InsertPictureAsync(current.Target, picture, token)
                    : html.Length != 0 ? await PasteHtmlAsync(current.Target, selection, html, token) : null;
                if (pasted is null)
                {
                    string text = source.Contains(StandardDataFormats.Text) ? await source.GetTextAsync() : "";
                    if (text.Length == 0) return;
                    pasted = await worker.PasteTextAsync(current.Target, text, token);
                }
                edit = pasted;
            }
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
