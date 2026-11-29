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
        Console.WriteLine("Document progress stages, concurrent page counts and completion passed.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
