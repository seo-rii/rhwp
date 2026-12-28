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
    private static readonly TimeSpan OwnerTimeout = TimeSpan.FromSeconds(6);
    private readonly CancellationTokenSource lifetime = new();
    private readonly AppInstance instance;
    private readonly Func<EditorLaunchRequest, CancellationToken, Task<bool>> receive;

    private EditorLaunchRouter(AppInstance instance, Func<EditorLaunchRequest, CancellationToken, Task<bool>> receive)
    {
        this.instance = instance;
        this.receive = receive;
        _ = ListenAsync();
    }

    internal static async Task<(EditorLaunchRouter? Router, bool Redirected)> StartAsync(string? path,
        Func<EditorLaunchRequest, CancellationToken, Task<bool>> receive)
    {
        var instance = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (instance.IsCurrent)
            return (new EditorLaunchRouter(instance, receive), false);
        var request = new EditorLaunchRequest(Guid.NewGuid(), path);
        using var permit = new Semaphore(1, 1, request.PermitName);
        int attempts = 0;
        for (;;)
        {
            bool claimedLocally = false;
            try
            {
                using var timeout = new CancellationTokenSource(OwnerTimeout);
                using var client = new NamedPipeClientStream(".", PipeName(instance.ProcessId),
                    PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
                _ = AllowSetForegroundWindow(instance.ProcessId);
                await request.WriteAsync(client, timeout.Token).ConfigureAwait(false);
                if (await EditorLaunchRequest.AcceptedByOwnerAsync(client, permit, OwnerTimeout, timeout.Token).ConfigureAwait(false))
                    return (null, true);
                claimedLocally = true;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                // A last-window close can race the next Explorer launch. Re-elect a
                // successor if the old endpoint disappeared; a live unresponsive owner
                // should leave the file available in a separate local window.
                Debug.WriteLine(ex);
            }
            AppInstance next;
            try { next = AppInstance.FindOrRegisterForKey(InstanceKey); }
            catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine(ex);
                return (null, !claimedLocally && !EditorLaunchRequest.Claim(permit));
            }
            if (next.ProcessId != instance.ProcessId) attempts = 0;
            else attempts++;
            if (next.IsCurrent || claimedLocally || attempts >= 2)
            {
                if (!claimedLocally && !EditorLaunchRequest.Claim(permit))
                    return (null, true);
                return (next.IsCurrent ? new EditorLaunchRouter(next, receive) : null, false);
            }
            instance = next;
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
                await EditorLaunchRequest.WriteAcknowledgementAsync(pipe, receive(request, incoming.Token), incoming.Token).ConfigureAwait(false);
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
