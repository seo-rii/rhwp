using System.Collections.Concurrent;
using System.Diagnostics;
using Vortice.DXGI;

namespace Rhwp.WinUI;

// The native presenter and the queue that signals its fence have one OS owner.
// The UI awaits each paint and keeps the snapshot alive through completion.
internal sealed class D3dTileProducer
{
    private static long nextDevice;
    private readonly BlockingCollection<Job> work = new(1);
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed record Job(D3dTileSnapshot Snapshot, PageViewport Viewport, CancellationToken Token,
        TaskCompletionSource<IDXGISwapChain3?> Result);

    internal ulong Generation { get; } = checked((ulong)Interlocked.Increment(ref nextDevice));

    internal D3dTileProducer()
    {
        new Thread(Run) { IsBackground = true, Name = "Rhwp D3D tile producer" }.Start();
    }

    // Submit and Stop are serialized on the editor's UI thread.
    internal Task<IDXGISwapChain3?> Submit(D3dTileSnapshot snapshot, PageViewport viewport, CancellationToken token)
    {
        var result = new TaskCompletionSource<IDXGISwapChain3?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!work.TryAdd(new Job(snapshot, viewport, token, result)))
            result.SetResult(null);
        return result.Task;
    }

    internal Task Stop()
    {
        work.CompleteAdding();
        return stopped.Task;
    }

    private void Run()
    {
        D3dTileDevice? device = null;
        try
        {
            foreach (Job job in work.GetConsumingEnumerable())
            {
                try
                {
                    if (job.Token.IsCancellationRequested || !D3dTileNative.IsCurrent(job.Snapshot))
                    {
                        job.Result.SetResult(null);
                        continue;
                    }
                    device ??= new D3dTileDevice(Generation);
                    var pixels = job.Viewport.Pixels;
                    job.Result.SetResult(device.Render(job.Snapshot,
                        checked((int)(pixels.Right - pixels.Left)), checked((int)(pixels.Bottom - pixels.Top)),
                        job.Viewport.Scale, -pixels.Left, -pixels.Top));
                }
                catch (D3dTileStaleException)
                {
                    job.Result.SetResult(null);
                }
                catch (Exception error)
                {
                    job.Result.SetException(error);
                }
            }
        }
        finally
        {
            try { device?.Dispose(); }
            catch (Exception error) { Debug.WriteLine(error); }
            work.Dispose();
            stopped.SetResult();
        }
    }
}
