using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace Rhwp.WinUI;

// One pair of system-wide notifications for all windows. Only the UI thread
// changes state, arms the next notification, or disposes this watcher.
internal sealed class PhysicalMemoryWatch : IDisposable
{
    private readonly WaitHandle low;
    private readonly WaitHandle high;
    private readonly Action<Action> post;
    private readonly Action<bool> changed;
    private RegisteredWaitHandle? pending;
    private bool constrained;

    private sealed class Notification(uint kind) : WaitHandle
    {
        internal bool Open()
        {
            SafeWaitHandle = CreateMemoryResourceNotification(kind);
            return !SafeWaitHandle.IsInvalid;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern SafeWaitHandle CreateMemoryResourceNotification(uint notificationType);
    }

    internal static PhysicalMemoryWatch? TryCreate(Action<Action> post, Action<bool> changed)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var low = new Notification(0);
        var high = new Notification(1);
        if (low.Open() && high.Open())
            return new PhysicalMemoryWatch(low, high, post, changed);

        low.Dispose();
        high.Dispose();
        return null;
    }

    internal PhysicalMemoryWatch(WaitHandle low, WaitHandle high, Action<Action> post, Action<bool> changed)
    {
        this.low = low;
        this.high = high;
        this.post = post;
        this.changed = changed;
        Arm();
    }

    // Notifications stay signaled while the condition holds. Wait just once
    // for the opposite condition and keep the smaller budget in between.
    private void Arm() => pending = ThreadPool.RegisterWaitForSingleObject(
        constrained ? high : low, (_, _) => post(OnSignal), null, Timeout.Infinite, executeOnlyOnce: true);

    private void OnSignal()
    {
        if (pending is null) return;
        constrained = !constrained;
        Arm();
        changed(constrained);
    }

    public void Dispose()
    {
        pending?.Unregister(null);
        pending = null;
        low.Dispose();
        high.Dispose();
    }
}
