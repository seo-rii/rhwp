using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private CancellationTokenSource? printCancellation;
    private PrintPreviewDialog? printPreview;

    private void RefreshPrintAction(bool available)
    {
        bool canPrint = available && page is { PageCount: > 0 };
        PrintPreviewMenuItem.IsEnabled = canPrint;
        PrintMenuItem.Text = printCancellation is null ? "인쇄…" : "인쇄 작업 취소";
        PrintMenuItem.IsEnabled = printCancellation is { } pending
            ? !pending.IsCancellationRequested
            : canPrint;
    }

    private async void OnPrintClicked(object sender, RoutedEventArgs args) => await PrintDocumentAsync();

    private async void OnPrintAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await PrintDocumentAsync();
    }

    private async Task PrintDocumentAsync()
    {
        if (printCancellation is { } pending)
        {
            pending.Cancel();
            StatusText.Text = "인쇄 작업을 취소하는 중…";
            RefreshButtons();
            return;
        }

        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || page is not { PageCount: > 0 } current)
            return;

        using var operation = new CancellationTokenSource();
        editorBusy = true;
        RefreshButtons();
        try
        {
            // Let the File flyout dismiss before opening a modal dialog.
            await Task.Yield();
            if (closing)
                return;

            nint owner = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
            using var preview = new PrintPreviewDialog(Root.XamlRoot, owner, worker, current, operation.Token);
            printPreview = preview;
            var result = await preview.ShowAsync();
            printPreview = null;
            if (result != ContentDialogResult.Primary || preview.Job is not { } job)
                return;

            if (page is not { } active || active.Target != current.Target || active.FontGeneration != current.FontGeneration)
                throw new InvalidOperationException("인쇄할 문서가 바뀌었습니다.");

            operation.Token.ThrowIfCancellationRequested();
            var ranges = preview.Ranges;
            string title = fileName ?? "RHWP";
            printCancellation = operation;
            using var progress = BeginStatusProgress("프린터로 보내는 중");
            RefreshButtons();
            await Task.Run(() => job.Print(worker, current, ranges, title, operation.Token, progress.ReportPages));
            StatusText.Text = "인쇄 작업을 프린터로 보냈습니다.";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "인쇄를 취소했습니다.";
        }
        catch (Exception error)
        {
            StatusText.Text = "인쇄할 수 없습니다. " + error.Message;
        }
        finally
        {
            printPreview = null;
            printCancellation = null;
            editorBusy = false;
            if (!closing)
            {
                RefreshButtons();
                RestorePageEditFocus();
            }
        }
    }
}
