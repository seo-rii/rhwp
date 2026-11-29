using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Windows.AppLifecycle;

namespace Rhwp.WinUI;

// WinUI TabView moves live UI elements and their document workers within one process.
// AppInstance elects the UI owner. The secondary resolves its own relative arguments
// before forwarding one launch, including a plain EXE launch requesting a new window.
internal sealed class EditorLaunchRouter : IDisposable
{
    private const string InstanceKey = "rhwp.winui.editor.v1";
    private const int MaxPathBytes = 128 * 1024;
    private readonly CancellationTokenSource lifetime = new();
    private readonly AppInstance instance;
    private readonly Func<string?, bool> receive;

    private EditorLaunchRouter(AppInstance instance, Func<string?, bool> receive)
    {
        this.instance = instance;
        this.receive = receive;
        _ = ListenAsync();
    }

    internal static async Task<EditorLaunchRouter?> StartAsync(string? path, Func<string?, bool> receive)
    {
        var instance = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (instance.IsCurrent)
            return new EditorLaunchRouter(instance, receive);
        for (;;)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                using var client = new NamedPipeClientStream(".", PipeName(instance.ProcessId),
                    PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
                _ = AllowSetForegroundWindow(instance.ProcessId);
                byte[] pathBytes = path is null ? [] : Encoding.UTF8.GetBytes(path);
                byte[] length = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(length, pathBytes.Length);
                await client.WriteAsync(length, timeout.Token).ConfigureAwait(false);
                await client.WriteAsync(pathBytes, timeout.Token).ConfigureAwait(false);
                await client.ReadExactlyAsync(length.AsMemory(0, 1), timeout.Token).ConfigureAwait(false);
                if (length[0] != 1) throw new IOException("문서 창 요청을 전달하지 못했습니다.");
                return null;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                // A last-window close can race the next Explorer launch. Re-elect a
                // successor if the old endpoint disappeared; a live unresponsive owner
                // should leave the file available in a separate local window.
                Debug.WriteLine(ex);
                var next = AppInstance.FindOrRegisterForKey(InstanceKey);
                if (next.IsCurrent) return new EditorLaunchRouter(next, receive);
                if (next.ProcessId == instance.ProcessId) throw;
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
                byte[] header = new byte[4];
                await pipe.ReadExactlyAsync(header, incoming.Token).ConfigureAwait(false);
                int length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length < 0 || length > MaxPathBytes) continue;
                byte[] utf8 = new byte[length];
                await pipe.ReadExactlyAsync(utf8, incoming.Token).ConfigureAwait(false);
                string? path = length == 0 ? null : Encoding.UTF8.GetString(utf8);
                if (path is not null && (!Path.IsPathFullyQualified(path) || !FileActivation.IsDocumentPath(path))) continue;
                byte acknowledged = receive(path) ? (byte)1 : (byte)0;
                await pipe.WriteAsync(new byte[] { acknowledged }, incoming.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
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
