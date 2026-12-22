using System.Runtime.Intrinsics;

namespace Rhwp.WinUI;

internal sealed partial class NativeWorkerDispatcher
{
    internal static void CheckPrintPixels()
    {
        int checkedPixels = 0;
        foreach (int width in new[] { 1, 3, 4, 5, 7, 8, 9, 513, PageViewport.MaxRasterDimension - 2 })
        foreach (int padding in new[] { 0, 3, 16 })
        {
            // Every column sees all alpha values. Odd strides exercise unaligned
            // SIMD reads, and the extra scratch bytes must not become pixels.
            const int height = 256;
            int stride = width * 4 + padding;
            int pixelBytes = width * height * 4;
            byte[] source = new byte[stride * height + 19];
            Array.Fill(source, (byte)0xAD);
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = y * stride + x * 4;
                byte alpha = (byte)((y + 37 * x) & 255);
                source[i] = (byte)((x % 2 == 0) ? alpha : alpha / 3);
                source[i + 1] = (byte)(alpha / 2);
                source[i + 2] = (byte)((x % 3 == 0) ? 0 : alpha / 5);
                source[i + 3] = alpha;
            }

            // Reference the existing preview conversion followed by the
            // original scalar GDI composition, including the opaque fast path.
            byte[] expected = ToBgra((byte[])source.Clone(), width, height, stride);
            for (int i = 0; i < pixelBytes; i += 4)
            {
                int src = i + (i / (width * 4)) * padding;
                if (expected[i] != source[src + 2] || expected[i + 1] != source[src + 1] ||
                    expected[i + 2] != source[src] || expected[i + 3] != source[src + 3])
                    throw new InvalidOperationException("미리보기의 색 순서 또는 알파 값이 바뀌었습니다.");

                int white = 255 - expected[i + 3];
                if (white == 0) continue;
                expected[i] += (byte)white;
                expected[i + 1] += (byte)white;
                expected[i + 2] += (byte)white;
                expected[i + 3] = 255;
            }

            byte[] buffer = (byte[])source.Clone();
            byte[] actual = ToPrintBgra(buffer, width, height, stride);
            if (!actual.AsSpan().SequenceEqual(expected) ||
                (padding == 0 && !ReferenceEquals(actual, buffer)) ||
                !buffer.AsSpan(stride * height).SequenceEqual(source.AsSpan(stride * height)))
                throw new InvalidOperationException($"인쇄 픽셀 변환 불일치 (width={width}, stride={stride})");
            checkedPixels += width * height;
        }
        Console.WriteLine($"Print BGRA matched for {checkedPixels} pixels (Vector128={Vector128.IsHardwareAccelerated}).");
    }
}
