namespace Rhwp.WinUI;

internal readonly record struct DocumentWorkStatus(string Label, uint CompletedPages = 0, uint TotalPages = 0);

// The native worker and print spooler can report from background threads.
// The status bar samples the latest snapshot on its UI dispatcher.
internal sealed class DocumentWorkProgress(string label, Action<DocumentWorkProgress> finished) : IDisposable
{
    private readonly object gate = new();
    private DocumentWorkStatus status = new(label);
    private bool ended;

    internal DocumentWorkStatus Status
    {
        get { lock (gate) return status; }
    }

    public void SetStage(string label)
    {
        lock (gate)
        {
            if (!ended) status = new(label);
        }
    }

    public void ReportPages(uint completed, uint total)
    {
        lock (gate)
        {
            if (ended || total == 0 || completed > total ||
                (status.TotalPages == total && completed < status.CompletedPages)) return;
            status = new(status.Label, completed, total);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (ended) return;
            ended = true;
        }
        finished(this);
    }
}
