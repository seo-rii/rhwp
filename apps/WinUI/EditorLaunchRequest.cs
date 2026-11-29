using System.Buffers.Binary;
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
