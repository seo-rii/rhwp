using Rhwp.WinUI;

internal static class SelectionFormattingScheduleSmoke
{
    internal static void Run()
    {
        var schedule = new SelectionFormattingSchedule();
        int posts = 0;
        bool Post() { posts++; return true; }
        void Change(long now) => Check(schedule.TryQueue(now, Post), "dispatcher rejected a change");
        void Delay(long now, int expected) => Check(schedule.TakeDelay(now) == TimeSpan.FromMilliseconds(expected),
            $"unexpected delay at {now} ms");

        Change(1000);
        Delay(1000, 0);
        schedule.Submitted(1000);

        // Many changes before one low-priority UI turn share one callback.
        for (long now = 1010; now <= 1200; now += 10)
            Change(now);
        Check(posts == 2, "one idle post and one coalesced post expected");
        Delay(1230, 90);

        // Simulate distinct UI turns during key repeat. Each new selection
        // cancels the previous delay. Only the final one reaches the worker.
        int immediate = 0;
        for (long now = 1250; now <= 2000; now += 25)
        {
            Change(now);
            var delay = schedule.TakeDelay(now);
            if (delay == TimeSpan.Zero) immediate++;
            Check(delay == TimeSpan.FromMilliseconds(120), "repeat did not reset the quiet period");
        }
        Check(immediate == 0, "key repeat triggered immediate reads");
        schedule.Submitted(2120);

        // The previous read may have started long after the change that caused it.
        Change(2121);
        Delay(2290, 0);
        schedule.Submitted(2290);
        Change(2300);
        Delay(2310, 110);
        schedule.Submitted(2420);
        Change(2540);
        Delay(2540, 0);

        var stopped = new SelectionFormattingSchedule();
        Check(!stopped.TryQueue(0, () => false), "a rejected dispatcher post was recorded");
        Check(stopped.TryQueue(1, Post), "a rejected post blocked a later one");
        Check(posts == 37, "unexpected dispatcher callback count");
        Check(stopped.TakeDelay(1) == TimeSpan.Zero, "a failed post started a burst");
        Console.WriteLine("Selection formatting: idle delay 0 ms, 20 changes in one post, 31 repeat turns deferred.");
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Selection formatting: " + reason);
    }
}
