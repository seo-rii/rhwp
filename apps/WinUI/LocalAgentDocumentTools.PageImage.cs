using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed record LocalAgentPageImage(uint Page, int Width, int Height, byte[] Png)
{
    // Claude echoes the base64 image twice in a single 1 MiB stream-json event.
    // Two copies of a 360 KiB PNG leave 64 KiB for the rest of that event.
    private const int MaxPngBytes = 360 * 1024;
    private const int PngOverhead = 8 + 3 * 12 + 13; // Signature, three chunks and IHDR data.
    private const int MinimumEdge = 320; // Even an incompressible square fits at this size.
    private static readonly uint[] crcTable = MakeCrcTable();

    internal static async Task<object> ReadAsync(NativeWorkerDispatcher worker, PageInfo page,
        LocalAgentContext context, JsonElement arguments, CancellationToken token)
    {
        if (context.Scope != "page" || context.Source != page.Target || context.FontGeneration != page.FontGeneration)
            throw new InvalidOperationException("The captured page is no longer available.");
        var requested = arguments.GetProperty("page");
        if (requested.ValueKind != JsonValueKind.Number || !requested.TryGetUInt32(out uint number) || number == 0 || number > page.PageCount)
            throw new InvalidDataException($"Choose a page from 1 to {page.PageCount}.");

        for (int edge = 1280; ; edge = Math.Max(MinimumEdge, edge * 3 / 4))
        {
            token.ThrowIfCancellationRequested();
            var frame = await worker.RenderAgentPageAsync(page, number - 1, token, edge).ConfigureAwait(false);
            if (EncodeIfFits(frame, token) is { } png)
                return new LocalAgentPageImage(number, frame.PixelWidth, frame.PixelHeight, png);
            if (edge == MinimumEdge) throw new InvalidDataException("The rendered image exceeds the tool response limit.");
        }
    }

    internal static byte[]? EncodeIfFits(PageFrame frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            byte[] row = new byte[1 + frame.PixelWidth * 3]; // PNG filter 0.
            int offset = 0;
            for (int y = 0; y < frame.PixelHeight; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 1; x < row.Length; x += 3, offset += 4)
                {
                    // Composite premultiplied BGRA on white document paper.
                    int white = 255 - frame.Bgra[offset + 3];
                    row[x] = (byte)(frame.Bgra[offset + 2] + white);
                    row[x + 1] = (byte)(frame.Bgra[offset + 1] + white);
                    row[x + 2] = (byte)(frame.Bgra[offset] + white);
                }
                zlib.Write(row);
                if (compressed.Length > MaxPngBytes - PngOverhead) return null;
            }
        }
        token.ThrowIfCancellationRequested();
        if (compressed.Length > MaxPngBytes - PngOverhead) return null;
        using var png = new MemoryStream(PngOverhead + (int)compressed.Length);
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)frame.PixelWidth);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], (uint)frame.PixelHeight);
        header[8] = 8;
        header[9] = 2; // RGB with 8 bits per channel.
        WriteChunk(png, "IHDR"u8, header);
        WriteChunk(png, "IDAT"u8, compressed.GetBuffer().AsSpan(0, checked((int)compressed.Length)));
        WriteChunk(png, "IEND"u8, []);
        token.ThrowIfCancellationRequested();
        return png.ToArray();
    }

    private static void WriteChunk(Stream png, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(word, (uint)data.Length);
        png.Write(word);
        png.Write(type);
        png.Write(data);
        uint crc = uint.MaxValue;
        foreach (byte b in type) crc = crcTable[(byte)(crc ^ b)] ^ (crc >> 8);
        foreach (byte b in data) crc = crcTable[(byte)(crc ^ b)] ^ (crc >> 8);
        BinaryPrimitives.WriteUInt32BigEndian(word, ~crc);
        png.Write(word);
    }

    private static uint[] MakeCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xedb88320;
            table[i] = crc;
        }
        return table;
    }
}
