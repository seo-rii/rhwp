using Microsoft.UI.Xaml;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private const string WordExportLabel = "Word 호환 문서(.doc)로 내보내기…";
    private const string HtmlExportLabel = "HTML로 내보내기…";

    private int? documentMarkupLimit;
    private (DocumentMarkupFormat Format, CancellationTokenSource Operation)? markupExport;

    private void RefreshMarkupExportActions(bool available)
    {
        bool supported = documentMarkupLimit is not null;
        ExportWordDocumentMenuItem.Visibility = ExportHtmlDocumentMenuItem.Visibility =
            supported ? Visibility.Visible : Visibility.Collapsed;
        bool canExport = available && page is not null && supported;
        bool wordActive = markupExport is { Format: DocumentMarkupFormat.WordCompatible };
        bool htmlActive = markupExport is { Format: DocumentMarkupFormat.Html };
        bool canCancel = markupExport is { Operation.IsCancellationRequested: false };
        ExportWordDocumentMenuItem.Text = wordActive ? "Word 내보내기 취소" : WordExportLabel;
        ExportHtmlDocumentMenuItem.Text = htmlActive ? "HTML 내보내기 취소" : HtmlExportLabel;
        ExportWordDocumentMenuItem.IsEnabled = canExport || (wordActive && canCancel);
        ExportHtmlDocumentMenuItem.IsEnabled = canExport || (htmlActive && canCancel);
    }

    private async void OnExportMarkupClicked(object sender, RoutedEventArgs args)
    {
        bool word = ReferenceEquals(sender, ExportWordDocumentMenuItem);
        DocumentMarkupFormat format = word ? DocumentMarkupFormat.WordCompatible : DocumentMarkupFormat.Html;
        if (markupExport is { } activeExport)
        {
            if (activeExport.Format == format)
            {
                activeExport.Operation.Cancel();
                StatusText.Text = "내보내기를 취소하는 중…";
                RefreshButtons();
            }

            return;
        }

        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || page is not { } current || documentMarkupLimit is not int limit)
            return;

        string label = word ? "Word 호환 문서" : "HTML";
        string extension = word ? ".doc" : ".html";
        string fileType = word ? "Word 호환 문서 (HTML 기반)" : "HTML 문서";
        string suggestedName = Path.GetFileNameWithoutExtension(fileName) ?? UntitledDocumentName;
        using var operation = new CancellationTokenSource();
        markupExport = (format, operation);
        editorBusy = true;
        RefreshButtons();
        try
        {
            CancellationToken token = operation.Token;
            string? destination = await PickExportPathAsync(suggestedName, fileType, extension);
            token.ThrowIfCancellationRequested();
            if (destination is null)
            {
                StatusText.Text = "내보내기를 취소했습니다.";
                return;
            }

            StatusText.Text = $"{label}로 변환 중…";
            byte[] bytes = await worker.ExportDocumentMarkupAsync(current.Target, format, limit, token);
            if (page?.Target != current.Target)
                throw new InvalidOperationException("내보낼 문서가 바뀌었습니다.");

            DocumentFileReceipt saved = await DocumentFileStore.PublishAsync(destination, bytes,
                expectedDestination: null, cancellationToken: token);
            StatusText.Text = "문서를 내보냈습니다. " + Path.GetFileName(saved.Path);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            StatusText.Text = "내보내기를 취소했습니다.";
        }
        catch (DocumentFileConflictException)
        {
            StatusText.Text = "선택한 경로에 파일이 있습니다. 새 이름으로 저장하세요.";
        }
        catch (Exception error)
        {
            StatusText.Text = "문서를 내보낼 수 없습니다. " + error.Message;
        }
        finally
        {
            markupExport = null;
            editorBusy = false;
            if (!closing)
            {
                RefreshButtons();
                RestorePageEditFocus();
            }
        }
    }
}
