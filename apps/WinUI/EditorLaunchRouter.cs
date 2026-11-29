using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Windows.AppLifecycle;

namespace Rhwp.WinUI;

// WinUI TabView moves live UI elements and their document workers within one process.
// AppInstance elects the UI owner. The secondary resolves its own relative arguments
// before forwarding one launch, including a plain EXE launch requesting a new window.
internal sealed class EditorLaunchRouter : IDisposable
{
    private const string InstanceKey = "rhwp.winui.editor.v1";
    private readonly CancellationTokenSource lifetime = new();
    private readonly AppInstance instance;
    private readonly Func<string?, Semaphore, bool> receive;

    private EditorLaunchRouter(AppInstance instance, Func<string?, Semaphore, bool> receive)
    {
        this.instance = instance;
        this.receive = receive;
        _ = ListenAsync();
    }

    internal static async Task<EditorLaunchRouter?> StartAsync(string? path, Func<string?, Semaphore, bool> receive)
    {
        var instance = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (instance.IsCurrent)
            return new EditorLaunchRouter(instance, receive);
        var request = new EditorLaunchRequest(Guid.NewGuid(), path);
        using var permit = new Semaphore(1, 1, request.PermitName);
        int attempts = 0;
        for (;;)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                using var client = new NamedPipeClientStream(".", PipeName(instance.ProcessId),
                    PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
                _ = AllowSetForegroundWindow(instance.ProcessId);
                await request.WriteAsync(client, timeout.Token).ConfigureAwait(false);
                byte[] acknowledgement = new byte[1];
                await client.ReadExactlyAsync(acknowledgement, timeout.Token).ConfigureAwait(false);
                if (acknowledgement[0] != 1) throw new IOException("문서 창 요청을 전달하지 못했습니다.");
                return null;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                // A last-window close can race the next Explorer launch. Re-elect a
                // successor if the old endpoint disappeared; a live unresponsive owner
                // should leave the file available in a separate local window.
                Debug.WriteLine(ex);
                var next = AppInstance.FindOrRegisterForKey(InstanceKey);
                if (next.IsCurrent)
                {
                    // An old owner may still have this request queued as it unregisters.
                    if (!EditorLaunchRequest.Claim(permit)) return null;
                    return new EditorLaunchRouter(next, receive);
                }
                if (next.ProcessId != instance.ProcessId) attempts = 0;
                else if (++attempts >= 2)
                {
                    if (!EditorLaunchRequest.Claim(permit)) return null;
                    throw;
                }
                instance = next;
            }
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    private static string PipeName(uint processId) => $"rhwp.winui.launch.{processId}";

    private async Task ListenAsync()
    {
        CancellationToken stop = lifetime.Token;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(PipeName(instance.ProcessId), PipeDirection.InOut,
                    1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                using var incoming = CancellationTokenSource.CreateLinkedTokenSource(stop);
                incoming.CancelAfter(TimeSpan.FromSeconds(5));
                var request = await EditorLaunchRequest.ReadAsync(pipe, incoming.Token).ConfigureAwait(false);
                // The queued UI callback holds the kernel object after the sender exits.
                Semaphore permit = Semaphore.OpenExisting(request.PermitName);
                bool enqueued = false;
                try { enqueued = receive(request.Document, permit); }
                finally { if (!enqueued) permit.Dispose(); }
                byte acknowledged = enqueued ? (byte)1 : (byte)0;
                await pipe.WriteAsync(new byte[] { acknowledged }, incoming.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
                WaitHandleCannotBeOpenedException or OperationCanceledException or UnauthorizedAccessException)
            {
                Debug.WriteLine(ex);
                if (!stop.IsCancellationRequested) await Task.Delay(50).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        instance.UnregisterKey();
    }
}
