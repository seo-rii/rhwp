using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Text;

namespace Rhwp.WinUI;

internal sealed record EditorLaunchRequest(Guid Id, string? Document)
{
    private const int HeaderSize = 20;
    private const int MaxPathBytes = 128 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    // A transferred request may arrive twice after a broken acknowledgement. Both
    // queued callbacks and the launcher's fallback compete for this one permit.
    internal static bool Claim(Semaphore permit) => permit.WaitOne(0);
    internal string PermitName => $"Local\\rhwp.winui.launch.{Id:N}";

    [SupportedOSPlatform("windows")]
    internal bool TryClaimForWindow()
    {
        if (!Semaphore.TryOpenExisting(PermitName, out var permit)) return false;
        using (permit) return Claim(permit);
    }

    internal static async Task WriteAcknowledgementAsync(Stream pipe, Task<bool> accepted, CancellationToken cancellation)
    {
        // Old launchers read just the first byte. Wait for the UI to claim the request
        // before sending it, and let newer launchers distinguish this from a queue receipt.
        bool claimed = await accepted.WaitAsync(cancellation).ConfigureAwait(false);
        byte[] reply = claimed ? [1, 2] : [0];
        await pipe.WriteAsync(reply, cancellation).ConfigureAwait(false);
    }

    // A false result means this launcher now owns the legacy request's permit.
    internal static async Task<bool> AcceptedByOwnerAsync(Stream pipe, Semaphore permit, TimeSpan legacyGrace,
        CancellationToken cancellation)
    {
        byte[] reply = new byte[1];
        await pipe.ReadExactlyAsync(reply, cancellation).ConfigureAwait(false);
        if (reply[0] != 1) throw new IOException("문서 창 요청을 전달하지 못했습니다.");
        if (await pipe.ReadAsync(reply, cancellation).ConfigureAwait(false) != 0)
        {
            if (reply[0] != 2) throw new IOException("문서 창 응답을 확인할 수 없습니다.");
            return true;
        }

        // A previous release sent [1] on enqueue and closed the pipe. Its UI still
        // competes for the same permit. The winner opens the document exactly once.
        await Task.Delay(legacyGrace).ConfigureAwait(false);
        return !Claim(permit);
    }

    internal async Task WriteAsync(Stream pipe, CancellationToken cancellation)
    {
        byte[] name = Document is null ? [] : Utf8.GetBytes(Document);
        if (name.Length > MaxPathBytes) throw new InvalidDataException("문서 경로가 너무 깁니다.");
        byte[] header = new byte[HeaderSize];
        Id.TryWriteBytes(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), name.Length);
        await pipe.WriteAsync(header, cancellation).ConfigureAwait(false);
        await pipe.WriteAsync(name, cancellation).ConfigureAwait(false);
    }

    internal static async Task<EditorLaunchRequest> ReadAsync(Stream pipe, CancellationToken cancellation)
    {
        byte[] header = new byte[HeaderSize];
        await pipe.ReadExactlyAsync(header, cancellation).ConfigureAwait(false);
        var id = new Guid(header.AsSpan(0, 16));
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16));
        if (id == Guid.Empty || length < 0 || length > MaxPathBytes) throw new InvalidDataException("잘못된 문서 창 요청입니다.");
        if (length == 0) return new EditorLaunchRequest(id, null);
        byte[] name = new byte[length];
        await pipe.ReadExactlyAsync(name, cancellation).ConfigureAwait(false);
        string document = Utf8.GetString(name);
        if (!Path.IsPathFullyQualified(document) || !FileActivation.IsDocumentPath(document))
            throw new InvalidDataException("문서 경로를 확인할 수 없습니다.");
        return new EditorLaunchRequest(id, document);
    }
}
