using Microsoft.UI.Xaml;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private void RefreshPdfActions(bool available)
    {
        bool canPreview = available && page is { PageCount: > 0 } && pdfLimits is not null;
        ExportPdfButton.Label = pdfCancellation is not null && !exportingDocumentPdf
            ? "PDF 작업 취소" : "현재 쪽 PDF 미리보기";
        ExportDocumentPdfMenuItem.Text = exportingDocumentPdf ? "PDF 작업 취소" : "문서 전체 PDF…";
        ExportPdfButton.IsEnabled = pdfCancellation is { } preview
            ? !exportingDocumentPdf && !preview.IsCancellationRequested
            : canPreview;
        ExportDocumentPdfMenuItem.IsEnabled = pdfCancellation is { } export
            ? exportingDocumentPdf && !export.IsCancellationRequested
            : canPreview && pdfLimits?.MaxDocumentOutputBytes is not null;
    }

    private async void OnExportDocumentPdfClicked(object sender, RoutedEventArgs args)
    {
        if (exportingDocumentPdf && CancelPdfOperation())
            return;

        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || page is not { PageCount: > 0 } current ||
            pdfLimits?.MaxDocumentOutputBytes is not int maxOutputBytes)
            return;

        using var operation = new CancellationTokenSource();
        pdfCancellation = operation;
        exportingDocumentPdf = true;
        editorBusy = true;
        RefreshButtons();
        try
        {
            CancellationToken token = operation.Token;
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            string suggestedName = Path.GetFileNameWithoutExtension(fileName) ?? UntitledDocumentName;
            string? destination = await PickExportPathAsync(suggestedName, "PDF 문서", ".pdf");
            token.ThrowIfCancellationRequested();
            if (destination is null)
            {
                StatusText.Text = "PDF 저장을 취소했습니다.";
                return;
            }

            using var progress = BeginStatusProgress("문서 전체 PDF 변환");
            byte[] pdf = await worker.ExportDocumentPdfAsync(current, maxOutputBytes, token, progress.ReportPages);
            token.ThrowIfCancellationRequested();
            if (page is not { } active || active.Target != current.Target ||
                active.FontGeneration != current.FontGeneration || active.PageCount != current.PageCount)
                throw new InvalidOperationException("PDF로 저장할 문서가 바뀌었습니다.");

            progress.SetStage("PDF 저장");
            DocumentFileReceipt saved = await DocumentFileStore.PublishAsync(destination, pdf,
                expectedDestination: null, cancellationToken: token);
            StatusText.Text = "PDF를 저장했습니다. " + Path.GetFileName(saved.Path);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            StatusText.Text = "PDF 작업을 취소했습니다.";
        }
        catch (DocumentFileConflictException)
        {
            StatusText.Text = "선택한 경로에 파일이 있습니다. 새 이름으로 저장하세요.";
        }
        catch (Exception error)
        {
            StatusText.Text = "PDF 작업을 완료할 수 없습니다. " + error.Message;
        }
        finally
        {
            pdfCancellation = null;
            exportingDocumentPdf = false;
            editorBusy = false;
            if (!closing)
            {
                RefreshButtons();
                RestorePageEditFocus();
            }
        }
    }
}
