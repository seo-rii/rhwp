namespace Rhwp.WinUI;

// One low-priority callback per pending selection. All timestamps are
// Environment.TickCount64 values from the UI thread.
internal sealed class SelectionFormattingSchedule
{
    private const int QuietPeriodMs = 120;
    private long? lastActivity;
    private long due;
    private bool posted;

    internal bool TryQueue(long now, Func<bool> tryPost)
    {
        if (!posted && !tryPost()) return false;
        posted = true;
        due = lastActivity is long previous && now - previous < QuietPeriodMs
            ? now + QuietPeriodMs : now;
        lastActivity = now;
        return true;
    }

    internal TimeSpan TakeDelay(long now)
    {
        posted = false;
        return TimeSpan.FromMilliseconds(Math.Max(0, due - now));
    }

    // A delayed read starting just before the next key also counts as activity.
    internal void Submitted(long now) => lastActivity = now;
}
