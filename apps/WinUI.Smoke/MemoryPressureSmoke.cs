using System.Collections.Concurrent;
using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed partial class NativeWorkerDispatcher
{
    internal bool RetainingExtraRasterMemory => expandViewportCache;
    internal bool ClearRequested => Volatile.Read(ref clearRequested) != 0;

    internal static void CheckClearCapability()
    {
        foreach (string wire in new[] { "{}", """{"workerClearCaches":false}""", """{"workerClearCaches":"true"}""" })
        {
            using var reply = JsonDocument.Parse(wire);
            if (HasCapability(reply.RootElement, "workerClearCaches"))
                throw new InvalidOperationException("A legacy worker received an unsupported command.");
        }
        using var enabled = JsonDocument.Parse("""{"workerClearCaches":true}""");
        if (!HasCapability(enabled.RootElement, "workerClearCaches"))
            throw new InvalidOperationException("The worker did not advertise its cache command.");
    }
}

internal static class MemoryPressureSmoke
{
    internal static async Task RunAsync()
    {
        NativeWorkerDispatcher.CheckClearCapability();
        var timeout = TimeSpan.FromSeconds(15);
        using var queue = new BlockingCollection<Action>();
        var low = new ManualResetEvent(false);
        var high = new ManualResetEvent(false);
        var transitions = new List<bool>();
        using var watcher = new PhysicalMemoryWatch(low, high, queue.Add, transitions.Add);
        Action NextSignal() => queue.TryTake(out var signal, timeout)
            ? signal : throw new TimeoutException("Missing memory notification.");
        low.Set();
        NextSignal()();
        low.Reset();
        high.Set();
        NextSignal()();
        high.Reset();
        low.Set();
        var late = NextSignal();
        watcher.Dispose();
        late();
        if (!transitions.SequenceEqual([true, false]))
            throw new InvalidOperationException("Stale or repeated memory pressure notification.");

        var dispatcher = new NativeWorkerDispatcher();
        using var release = new ManualResetEventSlim();
        try
        {
            // A full queue still performs a single trim on the owner thread.
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task active = dispatcher.QueueStartupSmokeAction(() =>
            {
                started.SetResult();
                if (!release.Wait(timeout)) throw new TimeoutException();
            });
            await started.Task.WaitAsync(timeout);
            dispatcher.SetViewportCacheExpanded(true);
            var order = new List<int>();
            Task[] queued = Enumerable.Range(0, 4).Select(i => dispatcher.QueueStartupSmokeAction(() =>
            {
                if (dispatcher.RetainingExtraRasterMemory || dispatcher.ClearRequested)
                    throw new InvalidOperationException("An owner trim was skipped before the next edit.");
                order.Add(i);
            })).ToArray();
            dispatcher.TrimForMemoryPressure();
            dispatcher.TrimForMemoryPressure();
            if (!dispatcher.ClearRequested || dispatcher.RetainingExtraRasterMemory)
                throw new InvalidOperationException("A full queue lost the memory request.");
            release.Set();
            await Task.WhenAll(queued.Append(active)).WaitAsync(timeout);
            if (!order.SequenceEqual([0, 1, 2, 3]))
                throw new InvalidOperationException("Cache maintenance changed admission order.");

            dispatcher.SetViewportCacheExpanded(true);
            dispatcher.TrimForMemoryPressure();
            await dispatcher.QueueStartupSmokeAction(() =>
            {
                if (dispatcher.ClearRequested || dispatcher.RetainingExtraRasterMemory)
                    throw new InvalidOperationException("An idle owner was not woken.");
            }).WaitAsync(timeout);
        }
        finally
        {
            release.Set();
            await dispatcher.CloseAsync().WaitAsync(timeout);
        }
        dispatcher.TrimForMemoryPressure();
        Console.WriteLine("Memory transitions, legacy worker and queue admission PASS");
    }
}
