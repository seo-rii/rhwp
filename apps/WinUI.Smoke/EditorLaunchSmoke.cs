using System.Buffers.Binary;
using System.Runtime.Versioning;

namespace Rhwp.WinUI;

internal static class EditorLaunchSmoke
{
    internal static async Task RunAsync()
    {
        var request = new EditorLaunchRequest(Guid.NewGuid(), Path.GetFullPath("새 문서 ①.hwpx"));
        var blank = new EditorLaunchRequest(Guid.NewGuid(), null);
        foreach (var launch in new[] { blank, request })
        {
            using var bytes = new MemoryStream();
            await launch.WriteAsync(bytes, default);
            bytes.Position = 0;
            if (await EditorLaunchRequest.ReadAsync(bytes, default) != launch)
                throw new InvalidOperationException("Launch path or receipt was lost.");
        }

        await VerifyAcknowledgementsAsync();
        if (OperatingSystem.IsWindows())
            VerifyNamedPermit(request);

        using var delivered = new Semaphore(1, 1);
        // A dropped acknowledgement can enqueue the same request again while the
        // caller also considers opening a fallback window. Exactly one may open.
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var competing = Enumerable.Range(0, 12).Select(async _ =>
        {
            await start.Task;
            return EditorLaunchRequest.Claim(delivered);
        }).ToArray();
        start.SetResult();
        if ((await Task.WhenAll(competing)).Count(won => won) != 1 || EditorLaunchRequest.Claim(delivered))
            throw new InvalidOperationException("More than one owner received the same launch.");

        using var fallback = new Semaphore(1, 1);
        if (!EditorLaunchRequest.Claim(fallback) || EditorLaunchRequest.Claim(fallback))
            throw new InvalidOperationException("A delayed handoff reopened a locally handled launch.");

        foreach (string path in new[] { "relative.hwpx", Path.GetFullPath("not-a-document.txt") })
        {
            using var bad = new MemoryStream();
            await (request with { Document = path }).WriteAsync(bad, default);
            bad.Position = 0;
            try { await EditorLaunchRequest.ReadAsync(bad, default); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("Invalid redirected path was accepted.");
        }
        var oversized = new byte[20];
        request.Id.TryWriteBytes(oversized);
        BinaryPrimitives.WriteInt32LittleEndian(oversized.AsSpan(16), int.MaxValue);
        try { await EditorLaunchRequest.ReadAsync(new MemoryStream(oversized), default); }
        catch (InvalidDataException)
        {
            Console.WriteLine("Window activation: blank/Unicode paths, UI acceptance, legacy queued launches, concurrent retries and fallback ownership.");
            return;
        }
        throw new InvalidOperationException("Unbounded launch payload was accepted.");
    }

    private static async Task VerifyAcknowledgementsAsync()
    {
        using var claimed = new Semaphore(1, 1);
        using var pipe = new MemoryStream();
        var ui = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task receipt = EditorLaunchRequest.WriteAcknowledgementAsync(pipe, ui.Task, default);
        if (receipt.IsCompleted || pipe.Length != 0)
            throw new InvalidOperationException("A queued but unaccepted launch was acknowledged.");
        if (!EditorLaunchRequest.Claim(claimed)) throw new InvalidOperationException("The UI lost an uncontested request.");
        ui.SetResult(true);
        await receipt.WaitAsync(TimeSpan.FromSeconds(5));
        pipe.Position = 0;
        if (pipe.ReadByte() != 1) throw new InvalidOperationException("An older launcher cannot read the UI receipt.");
        pipe.Position = 0;
        if (!await EditorLaunchRequest.AcceptedByOwnerAsync(pipe, claimed, TimeSpan.Zero, default) ||
            EditorLaunchRequest.Claim(claimed))
            throw new InvalidOperationException("A slow document open after UI acceptance was taken over.");

        using var stalled = new Semaphore(1, 1);
        using var queued = new MemoryStream([1]);
        if (await EditorLaunchRequest.AcceptedByOwnerAsync(queued, stalled, TimeSpan.Zero, default) ||
            EditorLaunchRequest.Claim(stalled))
            throw new InvalidOperationException("A legacy queue receipt lost the fallback or let the delayed UI open twice.");

        using var healthy = new Semaphore(1, 1);
        using var oldReceipt = new MemoryStream([1]);
        if (!EditorLaunchRequest.Claim(healthy) ||
            !await EditorLaunchRequest.AcceptedByOwnerAsync(oldReceipt, healthy, TimeSpan.Zero, default))
            throw new InvalidOperationException("A legacy UI that already accepted the document lost ownership.");

        using var stopped = new CancellationTokenSource();
        using var disconnected = new MemoryStream();
        var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task abandoned = EditorLaunchRequest.WriteAcknowledgementAsync(disconnected, waiting.Task, stopped.Token);
        stopped.Cancel();
        try { await abandoned; throw new InvalidOperationException("The disconnected receiver kept waiting for its UI."); }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
        waiting.SetResult(true);
        if (disconnected.Length != 0)
            throw new InvalidOperationException("A delayed UI wrote to a disconnected launcher.");

        using var rejected = new MemoryStream();
        await EditorLaunchRequest.WriteAcknowledgementAsync(rejected, Task.FromResult(false), default);
        if (!rejected.ToArray().AsSpan().SequenceEqual(new byte[] { 0 }))
            throw new InvalidOperationException("A closing window returned an acceptance receipt.");
        foreach (byte[] invalid in new byte[][] { [], [0], [1, 3] })
        {
            using var reply = new MemoryStream(invalid);
            using var unclaimed = new Semaphore(1, 1);
            try
            {
                await EditorLaunchRequest.AcceptedByOwnerAsync(reply, unclaimed, TimeSpan.Zero, default);
                throw new InvalidOperationException("An invalid or missing response accepted a launch.");
            }
            catch (IOException) { }
            if (!EditorLaunchRequest.Claim(unclaimed))
                throw new InvalidOperationException("A failed exchange precluded a retry or local fallback.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyNamedPermit(EditorLaunchRequest request)
    {
        using (var sender = new Semaphore(1, 1, request.PermitName))
        {
            if (!request.TryClaimForWindow() || request.TryClaimForWindow() || EditorLaunchRequest.Claim(sender))
                throw new InvalidOperationException("Retrying a named request could open the document twice.");
        }
        if (request.TryClaimForWindow())
            throw new InvalidOperationException("The queued UI kept the sender's kernel object alive.");
    }
}
