namespace Rhwp.WinUI;

internal sealed partial class NativeWorkerDispatcher
{
    // Exercise the same bounded queue without depending on font enumeration or native DLL load speed.
    internal Task QueueStartupSmokeAction(Action run, CancellationToken cancellation = default,
        bool cancelAfterSuccess = true) => Dispatch(_ =>
    {
        run();
        return true;
    }, cancellation, cancelAfterSuccess);
}

internal static class StartupCapabilitySmoke
{
    internal static async Task RunAsync()
    {
        var timeout = TimeSpan.FromSeconds(15);
        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var worker = new NativeWorkerDispatcher();
        var executed = new List<int>();
        Task Read(int group) => worker.QueueStartupSmokeAction(() =>
        {
            executed.Add(group);
            if (group != 0) return;
            firstRead.SetResult();
            if (!release.Wait(timeout))
                throw new TimeoutException("Cold-start capability check was never released.");
        });

        try
        {
            // The ABI thread is still loading the first of six toolbar and menu groups when
            // startup asks for the document. Starting every group at once fills its four slots.
            var groups = Enumerable.Range(0, 6).Select(group => (Func<Task>)(() => Read(group))).ToArray();
            Task capabilities = worker.LoadStartupCapabilitiesAsync(groups);
            await firstRead.Task.WaitAsync(timeout);
            Task openDocument = worker.QueueStartupSmokeAction(() => executed.Add(-1));
            release.Set();
            await Task.WhenAll(openDocument, capabilities).WaitAsync(timeout);
            if (!executed.SequenceEqual([0, -1, 1, 2, 3, 4, 5]))
                throw new InvalidOperationException("Document opening did not run between startup capability groups.");

            // As with an accepted open, an operation can publish its result
            // before its caller's cancellation is observed by the dispatcher.
            using var lateCancel = new CancellationTokenSource();
            await worker.QueueStartupSmokeAction(lateCancel.Cancel, lateCancel.Token,
                cancelAfterSuccess: false).WaitAsync(timeout);
            await ExpectCancellationAsync(worker.QueueStartupSmokeAction(
                () => throw new InvalidOperationException("A canceled open reached submission."),
                lateCancel.Token, cancelAfterSuccess: false).WaitAsync(timeout));
            await ExpectCancellationAsync(worker.QueueStartupSmokeAction(
                () => throw new OperationCanceledException(), cancelAfterSuccess: false).WaitAsync(timeout));
            using var cancelRead = new CancellationTokenSource();
            await ExpectCancellationAsync(worker.QueueStartupSmokeAction(cancelRead.Cancel, cancelRead.Token)
                .WaitAsync(timeout));
        }
        finally
        {
            release.Set();
            await worker.CloseAsync().WaitAsync(timeout);
        }
        Console.WriteLine("Cold-start capability checks leave the document-opening queue available.");
    }

    private static async Task ExpectCancellationAsync(Task operation)
    {
        try
        {
            await operation;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        throw new InvalidOperationException("Expected the document dispatcher to honor cancellation.");
    }
}
