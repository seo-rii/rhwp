using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed record LocalAgentPageImage(uint Page, int Width, int Height, byte[] Png)
{
    // Providers can echo the whole tool response on their 1 MiB JSON event stream.
    // A 384px square RGB PNG fits the byte budget even with incompressible pixels.
    private const int MaxPngBytes = 512 * 1024;
    private static readonly uint[] crcTable = MakeCrcTable();

    internal static async Task<object> ReadAsync(NativeWorkerDispatcher worker, PageInfo page,
        LocalAgentContext context, JsonElement arguments, CancellationToken token)
    {
        if (context.Scope != "page" || context.Source != page.Target || context.FontGeneration != page.FontGeneration)
            throw new InvalidOperationException("The captured page is no longer available.");
        var requested = arguments.GetProperty("page");
        if (requested.ValueKind != JsonValueKind.Number || !requested.TryGetUInt32(out uint number) || number == 0 || number > page.PageCount)
            throw new InvalidDataException($"Choose a page from 1 to {page.PageCount}.");

        for (int edge = 1280; ; edge = Math.Max(384, edge * 3 / 4))
        {
            var frame = await worker.RenderAgentPageAsync(page, number - 1, token, edge).ConfigureAwait(false);
            byte[] png = Encode(frame, token);
            if (png.Length <= MaxPngBytes)
                return new LocalAgentPageImage(number, frame.PixelWidth, frame.PixelHeight, png);
            if (edge == 384) throw new InvalidDataException("The rendered image exceeds the tool response limit.");
        }
    }

    private static byte[] Encode(PageFrame frame, CancellationToken token)
    {
        using var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)frame.PixelWidth);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], (uint)frame.PixelHeight);
        header[8] = 8;
        header[9] = 2; // RGB with 8 bits per channel.
        WriteChunk(png, "IHDR"u8, header);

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
            }
        }
        WriteChunk(png, "IDAT"u8, compressed.GetBuffer().AsSpan(0, checked((int)compressed.Length)));
        WriteChunk(png, "IEND"u8, []);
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
