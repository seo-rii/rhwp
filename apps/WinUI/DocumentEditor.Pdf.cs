using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;
using Windows.Storage.Streams;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private const int MaxPdfPreviewPixels = 1536;
    private const uint MaxPdfRasterPixels = 8192;
    private const ulong MaxPdfPreviewImageBytes = 12 * 1024 * 1024;
    private LivePdfLimits? pdfLimits;
    private CancellationTokenSource? pdfCancellation;
    private bool exportingDocumentPdf;

    private async Task LoadDocumentExportCapabilitiesAsync()
    {
        try
        {
            (pdfLimits, documentMarkupLimit, supportsDocx) = await worker.GetDocumentExportCapabilitiesAsync(CancellationToken.None);
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
        }

        if (!closing)
            RefreshButtons();
    }

    private async void OnExportPdfClicked(object sender, RoutedEventArgs args)
    {
        if (!exportingDocumentPdf && CancelPdfOperation())
            return;

        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || page is not PageInfo current ||
            pdfLimits is not LivePdfLimits limits)
            return;

        using var operation = new CancellationTokenSource();
        pdfCancellation = operation;
        try
        {
            CancellationToken token = operation.Token;
            StatusText.Text = "PDF 미리보기를 만드는 중…";
            BeginPdfRendering();
            byte[] pdf = await worker.ExportPagePdfAsync(current, limits.MaxOutputBytes, token);
            await PreparePdfPublicationAsync(current, token);
            ReadOnlyMemory<byte> prepared = pdf;
            ImageSource image = await RenderPdfPreviewAsync(CryptographicBuffer.CreateFromByteArray(pdf),
                Root.XamlRoot.RasterizationScale, token);
            token.ThrowIfCancellationRequested();
            if (page != current)
                throw new InvalidOperationException("미리 볼 문서 또는 쪽이 바뀌었습니다.");

            var previewImage = new Image { Source = image, MaxWidth = 480, MaxHeight = 520, Stretch = Stretch.Uniform };
            AutomationProperties.SetAutomationId(previewImage, "CurrentPagePdfImage");
            var preview = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = $"{current.Page + 1}쪽 PDF 미리보기",
                Content = previewImage,
                PrimaryButtonText = "PDF 저장…",
                CloseButtonText = "닫기",
                DefaultButton = ContentDialogButton.Close,
            };
            AutomationProperties.SetAutomationId(preview, "CurrentPagePdfPreview");
            if (await preview.ShowAsync() != ContentDialogResult.Primary)
            {
                StatusText.Text = "PDF 미리보기를 닫았습니다.";
                return;
            }

            token.ThrowIfCancellationRequested();
            ExportDestination? destination = await PickExportPathAsync($"{Path.GetFileNameWithoutExtension(fileName)} - {current.Page + 1}쪽", "PDF 문서", ".pdf", token);
            if (destination is null)
            {
                StatusText.Text = "PDF 저장을 취소했습니다.";
                return;
            }

            token.ThrowIfCancellationRequested();
            if (page != current)
                throw new InvalidOperationException("저장할 문서 또는 쪽이 바뀌었습니다.");
            StatusText.Text = "PDF 저장 중…";
            DocumentFileReceipt? saved = await PublishExportAsync(destination, prepared, token);
            StatusText.Text = saved is null ? "PDF 저장을 취소했습니다." : "PDF를 저장했습니다. " + Path.GetFileName(saved.Path);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            StatusText.Text = "PDF 작업을 취소했습니다.";
        }
        catch (Exception error)
        {
            StatusText.Text = "PDF 작업을 완료할 수 없습니다. " + error.Message;
        }
        finally
        {
            EndPdfOperation();
        }
    }

    private void BeginPdfRendering()
    {
        // Keep document replacement and other exports gated by pdfCancellation.
        // Only the native snapshot path leaves the direct input queue available.
        editorBusy = pdfLimits?.Background != true;
        RefreshButtons();
        if (!editorBusy) RestorePageEditFocus();
    }

    private async Task PreparePdfPublicationAsync(PageInfo expected, CancellationToken token)
    {
        // A queued input may have reached the worker before its new target
        // reached the UI. Do not overwrite a file with that previous revision.
        await pendingDirectEdits.WaitAsync(token);
        token.ThrowIfCancellationRequested();
        if (closing || directQueueRunning || HasActiveComposition || !LivePdfContract.IsCurrent(expected, page))
            throw new InvalidOperationException("PDF로 저장할 문서가 바뀌었습니다. 다시 내보내세요.");

        editorBusy = true;
        RefreshButtons();
    }

    private void EndPdfOperation()
    {
        pdfCancellation = null;
        exportingDocumentPdf = false;
        if (!directQueueRunning) editorBusy = false;
        if (closing) return;
        RefreshButtons();
        if (!directQueueRunning && !HasActiveComposition) RestorePageEditFocus();
    }

    private sealed record ExportDestination(string Path, DocumentFileFingerprint? ApprovedVersion);

    private async Task<ExportDestination?> PickExportPathAsync(string suggestedName, string fileType,
        string extension, CancellationToken token)
    {
        var picker = new FileSavePicker(AppWindow.Id)
        {
            SuggestedFileName = suggestedName,
            DefaultFileExtension = extension,
            ShowOverwritePrompt = false,
        };
        picker.FileTypeChoices.Add(fileType, new List<string> { extension });
        string? path = (await picker.PickSaveFileAsync())?.Path;
        if (path is null)
            return null;
        if (!string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"파일 이름에 {extension} 확장자를 지정하세요.");
        return await ConfirmExportDestinationAsync(path, token);
    }

    private async Task<ExportDestination?> ConfirmExportDestinationAsync(string path, CancellationToken token)
    {
        DocumentFileFingerprint? version = await DocumentFileStore.ReadFingerprintAsync(path, token);
        if (version is not null)
        {
            // A PDF import is read-only. Require a fresh file even if an alias
            // or a concurrent writer made a previously unused path exist.
            if (PdfSource is not null)
                throw new IOException("원본 PDF를 보호하려면 새 파일 이름을 지정하세요.");
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                RequestedTheme = Root.ActualTheme,
                Title = "기존 파일을 덮어쓸까요?",
                Content = path,
                PrimaryButtonText = "덮어쓰기",
                CloseButtonText = "취소",
                DefaultButton = ContentDialogButton.Close,
            };
            AutomationProperties.SetAutomationId(dialog, "ConfirmExportOverwrite");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return null;
        }
        token.ThrowIfCancellationRequested();
        return new(path, version);
    }

    private async Task<DocumentFileReceipt?> PublishExportAsync(ExportDestination destination,
        ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        while (true)
        {
            try
            {
                return await DocumentFileStore.PublishAsync(destination.Path, bytes, destination.ApprovedVersion, token);
            }
            catch (DocumentFileConflictException)
            {
                // A file may appear or be replaced while the document is rendering.
                var current = await ConfirmExportDestinationAsync(destination.Path, token);
                if (current is null)
                    return null;
                destination = current;
            }
        }
    }

    private bool CancelPdfOperation()
    {
        if (pdfCancellation is not { } pending)
            return false;

        pending.Cancel();
        StatusText.Text = "PDF 작업 취소 중…";
        RefreshButtons();
        return true;
    }

    private static async Task<ImageSource> RenderPdfPreviewAsync(IBuffer bytes, double rasterizationScale,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = new InMemoryRandomAccessStream();
        if (await input.WriteAsync(bytes) != bytes.Length)
            throw new IOException("미리보기 스트림에 전체 PDF를 쓰지 못했습니다.");

        token.ThrowIfCancellationRequested();
        input.Seek(0);
        PdfDocument pdf = await PdfDocument.LoadFromStreamAsync(input);
        if (pdf.PageCount != 1)
            throw new InvalidDataException("미리보기에는 한 쪽 PDF가 필요합니다.");

        token.ThrowIfCancellationRequested();
        using PdfPage page = pdf.GetPage(0);
        var size = page.Size;
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0)
            throw new InvalidDataException("PDF 쪽 크기가 올바르지 않습니다.");

        // PDF render options use DIPs. Limit the longest requested edge and
        // let the renderer preserve the page aspect ratio.
        double longestEdge = Math.Max(size.Width, size.Height);
        double edgeDips = Math.Min(longestEdge * 2, MaxPdfPreviewPixels / Math.Max(1, rasterizationScale));
        uint destination = (uint)Math.Max(1, Math.Floor(edgeDips));
        var options = new PdfPageRenderOptions { BitmapEncoderId = BitmapEncoder.PngEncoderId };
        if (size.Width >= size.Height)
            options.DestinationWidth = destination;
        else
            options.DestinationHeight = destination;

        using var raster = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(raster, options);
        token.ThrowIfCancellationRequested();
        if (raster.Size == 0 || raster.Size > MaxPdfPreviewImageBytes)
            throw new InvalidDataException("PDF 미리보기 이미지 크기가 허용 범위를 벗어났습니다.");

        raster.Seek(0);
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(raster);
        token.ThrowIfCancellationRequested();
        uint sourceWidth = decoder.PixelWidth;
        uint sourceHeight = decoder.PixelHeight;
        if (sourceWidth is 0 or > MaxPdfRasterPixels || sourceHeight is 0 or > MaxPdfRasterPixels)
            throw new InvalidDataException("PDF 미리보기의 픽셀 크기가 올바르지 않습니다.");

        // The decoder reports physical pixels, which may exceed the DIP
        // request after Windows applies its scaling and rounding.
        double pixelScale = Math.Min(1, (double)MaxPdfPreviewPixels / Math.Max(sourceWidth, sourceHeight));
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)Math.Max(1, Math.Round(sourceWidth * pixelScale)),
            ScaledHeight = (uint)Math.Max(1, Math.Round(sourceHeight * pixelScale)),
            InterpolationMode = BitmapInterpolationMode.Fant,
        };
        using SoftwareBitmap pixels = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.ColorManageToSRgb);
        token.ThrowIfCancellationRequested();
        if (pixels.PixelWidth is <= 0 or > MaxPdfPreviewPixels ||
            pixels.PixelHeight is <= 0 or > MaxPdfPreviewPixels)
            throw new InvalidDataException("PDF 미리보기의 픽셀 크기가 올바르지 않습니다.");

        var image = new SoftwareBitmapSource();
        await image.SetBitmapAsync(pixels);
        return image;
    }
}
