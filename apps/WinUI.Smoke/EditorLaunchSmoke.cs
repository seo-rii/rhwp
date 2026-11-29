using System.Buffers.Binary;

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
            Console.WriteLine("Window activation: blank/Unicode paths, validation, concurrent retries, lost acknowledgement and fallback ownership.");
            return;
        }
        throw new InvalidOperationException("Unbounded launch payload was accepted.");
    }
}
