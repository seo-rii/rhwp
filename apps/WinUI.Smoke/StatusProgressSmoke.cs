using Rhwp.WinUI;

internal static class StatusProgressSmoke
{
    internal static void Run()
    {
        int ended = 0;
        var work = new DocumentWorkProgress("열기", _ => Interlocked.Increment(ref ended));
        Check(work.Status == new DocumentWorkStatus("열기"), "opening starts with an unknown total");
        Parallel.For(0, 13, completed => work.ReportPages((uint)completed, 12));
        work.ReportPages(15, 12);
        work.ReportPages(0, 0);
        Check(work.Status == new DocumentWorkStatus("열기", 12, 12), "out-of-order and invalid reports cannot move the bar backwards");
        work.SetStage("저장");
        Check(work.Status == new DocumentWorkStatus("저장"), "writing the final file has its own indeterminate phase");
        work.ReportPages(2, 3);
        Parallel.Invoke(work.Dispose, work.Dispose);
        work.ReportPages(3, 3);
        work.SetStage("종료 후 보고");
        Check(ended == 1 && work.Status == new DocumentWorkStatus("저장", 2, 3), "late reports cannot redraw a completed operation");
        CheckFileReads();
        Console.WriteLine("Document progress stages, concurrent page counts, file byte progress and cancellation passed.");
    }

    private sealed class ChunkedRead(byte[] bytes, Action beforeRead) : MemoryStream(bytes)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            beforeRead();
            return base.Read(buffer, offset, Math.Min(53, count));
        }
    }

    private static void CheckFileReads()
    {
        byte[] expected = Enumerable.Range(0, 320).Select(i => (byte)i).ToArray();
        using var progress = new DocumentWorkProgress("읽기", _ => { });
        var samples = new List<uint>();
        using var input = new ChunkedRead(expected, () => samples.Add(progress.Status.Completed));
        byte[] result = NativeWorkerDispatcher.ReadDocumentBytes(input, progress, CancellationToken.None);
        Check(result.SequenceEqual(expected) && samples.SequenceEqual(new uint[] { 0, 53, 106, 159, 212, 265, 318 }) &&
            progress.Status == new DocumentWorkStatus("읽기", 320, 320, DocumentWorkUnit.Bytes),
            "partial file reads report actual intermediate bytes and preserve the input");
        using var cancel = new CancellationTokenSource();
        progress.SetStage("취소");
        using var interrupted = new ChunkedRead(expected, cancel.Cancel);
        try
        {
            NativeWorkerDispatcher.ReadDocumentBytes(interrupted, progress, cancel.Token);
            throw new InvalidOperationException("cancelled file read returned data");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Check(progress.Status == new DocumentWorkStatus("취소", 53, 320, DocumentWorkUnit.Bytes),
                "interrupted reads retain the last byte count");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
