namespace Rhwp.WinUI;

internal enum DocumentWorkUnit { Pages, Bytes }

internal readonly record struct DocumentWorkStatus(string Label, uint Completed = 0, uint Total = 0,
    DocumentWorkUnit Unit = DocumentWorkUnit.Pages);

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

    public void ReportPages(uint completed, uint total) => Report(completed, total, DocumentWorkUnit.Pages);

    public void ReportBytes(uint completed, uint total) => Report(completed, total, DocumentWorkUnit.Bytes);

    private void Report(uint completed, uint total, DocumentWorkUnit unit)
    {
        lock (gate)
        {
            if (ended || total == 0 || completed > total ||
                (status.Unit == unit && status.Total == total && completed < status.Completed)) return;
            status = new(status.Label, completed, total, unit);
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
