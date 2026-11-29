using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private int? documentMarkupLimit;
    private bool supportsDocx;
    private (DocumentMarkupFormat Format, CancellationTokenSource Operation)? markupExport;

    private void RefreshMarkupExportActions(bool available)
    {
        bool supported = documentMarkupLimit is not null;
        Refresh(ExportDocxDocumentMenuItem, DocumentMarkupFormat.Docx, "Word 문서(.docx)…", supported && supportsDocx);
        Refresh(ExportWordDocumentMenuItem, DocumentMarkupFormat.WordCompatible, "Word 호환 문서(.doc)…", supported);
        Refresh(ExportHtmlDocumentMenuItem, DocumentMarkupFormat.Html, "HTML 문서…", supported);

        void Refresh(MenuFlyoutItem item, DocumentMarkupFormat format, string label, bool enabled)
        {
            bool active = markupExport?.Format == format;
            item.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            item.Text = active ? "내보내기 취소" : label;
            item.IsEnabled = enabled && ((available && page is not null)
                || (active && markupExport is { Operation.IsCancellationRequested: false }));
        }
    }

    private async void OnExportMarkupClicked(object sender, RoutedEventArgs args)
    {
        var (format, label, extension) = sender switch
        {
            MenuFlyoutItem item when item == ExportDocxDocumentMenuItem => (DocumentMarkupFormat.Docx, "Word 문서", ".docx"),
            MenuFlyoutItem item when item == ExportWordDocumentMenuItem => (DocumentMarkupFormat.WordCompatible, "Word 호환 문서 (HTML 기반)", ".doc"),
            _ => (DocumentMarkupFormat.Html, "HTML 문서", ".html")
        };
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

        string suggestedName = Path.GetFileNameWithoutExtension(fileName) ?? UntitledDocumentName;
        using var operation = new CancellationTokenSource();
        markupExport = (format, operation);
        editorBusy = true;
        RefreshButtons();
        try
        {
            CancellationToken token = operation.Token;
            string? destination = await PickExportPathAsync(suggestedName, label, extension);
            token.ThrowIfCancellationRequested();
            if (destination is null)
            {
                StatusText.Text = "내보내기를 취소했습니다.";
                return;
            }

            using var progress = BeginStatusProgress($"{label} 변환");
            byte[] bytes = await worker.ExportDocumentMarkupAsync(current.Target, format, limit, token);
            token.ThrowIfCancellationRequested();
            if (page?.Target != current.Target)
                throw new InvalidOperationException("내보낼 문서가 바뀌었습니다.");

            progress.SetStage($"{label} 저장");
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
