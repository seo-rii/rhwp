using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private DocumentWorkProgress? currentWork;
    private DocumentWorkProgress? openingPaintProgress;
    private DocumentWorkStatus? displayedWork;
    private DispatcherQueueTimer? workTimer;

    private DocumentWorkProgress BeginStatusProgress(string label)
    {
        var previous = currentWork;
        var next = new DocumentWorkProgress(label, EndStatusProgress);
        currentWork = next;
        previous?.Dispose();
        if (workTimer is null)
        {
            workTimer = DispatcherQueue.CreateTimer();
            workTimer.Interval = TimeSpan.FromMilliseconds(100);
            workTimer.Tick += (_, _) => DisplayStatusProgress();
        }
        // Short operations finish before the first frame and do not flash the bar.
        workTimer.Start();
        if (displayedWork is not null) DisplayStatusProgress();
        return next;
    }

    private void DisplayStatusProgress()
    {
        if (currentWork is not { } operation) return;
        var status = operation.Status;
        if (displayedWork == status) return;

        if (displayedWork?.Label != status.Label)
            AutomationProperties.SetName(WorkProgressBar, status.Label);
        displayedWork = status;
        WorkProgressBar.IsIndeterminate = status.TotalPages == 0;
        if (status.TotalPages == 0)
        {
            WorkStatusLabel.Text = status.Label;
        }
        else
        {
            WorkProgressBar.Maximum = status.TotalPages;
            WorkProgressBar.Value = status.CompletedPages;
            WorkStatusLabel.Text = $"{status.Label}  {status.CompletedPages:N0} / {status.TotalPages:N0}쪽";
        }
        StatusText.Visibility = Visibility.Collapsed;
        WorkStatusLabel.Visibility = Visibility.Visible;
        WorkProgressBar.Visibility = Visibility.Visible;
    }

    private void EndStatusProgress(DocumentWorkProgress operation)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => EndStatusProgress(operation));
            return;
        }
        if (!ReferenceEquals(currentWork, operation)) return;
        currentWork = null;
        workTimer?.Stop();
        displayedWork = null;
        WorkProgressBar.Visibility = Visibility.Collapsed;
        WorkProgressBar.IsIndeterminate = false;
        WorkStatusLabel.Visibility = Visibility.Collapsed;
        StatusText.Visibility = Visibility.Visible;
    }

    private void FinishOpeningProgress()
    {
        openingPaintProgress?.Dispose();
        openingPaintProgress = null;
    }
}
