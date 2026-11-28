using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

public sealed class NativeClickPaintSampler : IDisposable
{
    public sealed class Frame
    {
        public double MillisecondsAfterClick { get; set; }
        public int DarkPixels { get; set; }
        public int LightPixels { get; set; }
        public int ToneRange { get; set; }
        public int InkSum { get; set; }
    }

    private readonly IntPtr window;
    private readonly uint owner;
    private readonly int width;
    private readonly int height;
    private readonly byte[] pixels;
    private readonly int[] histogram = new int[256];
    private IntPtr desktop;
    private IntPtr buffer;
    private IntPtr bitmap;
    private IntPtr previous;
    private IntPtr bits;

    public NativeClickPaintSampler(IntPtr window, uint owner, int width, int height)
    {
        this.window = window;
        this.owner = owner;
        this.width = width;
        this.height = height;
        pixels = new byte[width * height * 4];

        try
        {
            desktop = GetDC(IntPtr.Zero);
            if (desktop == IntPtr.Zero) throw GdiFailure("GetDC");
            buffer = CreateCompatibleDC(desktop);
            if (buffer == IntPtr.Zero) throw GdiFailure("CreateCompatibleDC");

            var format = new BitmapInfo
            {
                Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32
            };
            bitmap = CreateDIBSection(desktop, ref format, 0, out bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero || bits == IntPtr.Zero) throw GdiFailure("CreateDIBSection");

            previous = SelectObject(buffer, bitmap);
            if (previous == IntPtr.Zero || previous == new IntPtr(-1)) throw GdiFailure("SelectObject");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static IntPtr EnterPhysicalCoordinates()
    {
        return SetThreadDpiAwarenessContext(new IntPtr(-4)); // Per-monitor V2
    }

    public static void RestoreCoordinates(IntPtr previous)
    {
        if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous);
    }

    public bool TargetOwns(int x, int y)
    {
        uint process;
        GetWindowThreadProcessId(WindowFromPoint(new Point { X = x, Y = y }), out process);
        return process == owner && GetForegroundWindow() == window;
    }

    private bool TargetOwnsFrame(int x, int y)
    {
        int right = x + width - 1;
        int bottom = y + height - 1;
        return TargetOwns(x, y) && TargetOwns(right, y) &&
            TargetOwns(x, bottom) && TargetOwns(right, bottom) &&
            TargetOwns(x + width / 2, y + height / 2);
    }

    public Frame Capture(int x, int y)
    {
        if (!TargetOwnsFrame(x, y)) return null;
        const uint SourceCopyWithLayeredWindows = 0x40CC0020;
        if (!BitBlt(buffer, 0, 0, width, height, desktop, x, y, SourceCopyWithLayeredWindows))
            throw GdiFailure("BitBlt");
        GdiFlush();
        if (!TargetOwnsFrame(x, y)) return null;

        Marshal.Copy(bits, pixels, 0, pixels.Length);
        return Measure(pixels, histogram);
    }

    internal static Frame Measure(byte[] image, int[] tones)
    {
        var frame = new Frame();
        Array.Clear(tones, 0, tones.Length);
        for (int offset = 0; offset < image.Length; offset += 4)
        {
            int luminance = (54 * image[offset + 2] + 183 * image[offset + 1] + 19 * image[offset] + 128) >> 8;
            tones[luminance]++;
            if (luminance <= 155) frame.DarkPixels++;
            if (luminance >= 220) frame.LightPixels++;
            if (luminance < 220) frame.InkSum += 220 - luminance;
        }

        int count = image.Length / 4;
        frame.ToneRange = Percentile(tones, count * 99 / 100) - Percentile(tones, Math.Max(1, count / 100));
        return frame;
    }

    private static int Percentile(int[] tones, int rank)
    {
        for (int tone = 0; tone < tones.Length; tone++)
        {
            rank -= tones[tone];
            if (rank <= 0) return tone;
        }
        return 255;
    }

    public Frame[] AfterClick(int x, int y, int intervalMs, int durationMs)
    {
        var frames = new List<Frame>();
        var timer = Stopwatch.StartNew();
        double nextTime = 0;
        do
        {
            double start = timer.Elapsed.TotalMilliseconds;
            Frame frame = Capture(x, y);
            if (frame == null) throw new InvalidOperationException("The document lost the guarded capture area.");
            frame.MillisecondsAfterClick = Math.Round(start, 2);
            frames.Add(frame);
            nextTime = start + intervalMs;

            if (nextTime >= durationMs) break;
            double remaining = nextTime - timer.Elapsed.TotalMilliseconds;
            if (remaining > 3) Thread.Sleep((int)remaining - 1);
            while (timer.Elapsed.TotalMilliseconds < nextTime) Thread.SpinWait(128);
        }
        while (timer.Elapsed.TotalMilliseconds <= durationMs + intervalMs);
        return frames.ToArray();
    }

    public void Dispose()
    {
        if (previous != IntPtr.Zero && previous != new IntPtr(-1)) SelectObject(buffer, previous);
        if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
        if (buffer != IntPtr.Zero) DeleteDC(buffer);
        if (desktop != IntPtr.Zero) ReleaseDC(IntPtr.Zero, desktop);
        previous = bitmap = buffer = desktop = IntPtr.Zero;
    }

    private static Win32Exception GdiFailure(string operation)
    {
        return new Win32Exception(Marshal.GetLastWin32Error(), operation + " did not capture the document surface.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, ImageSize;
        public int XPixelsPerMeter, YPixelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
        public uint FirstColor;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr dc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo format, uint usage, out IntPtr bits,
        IntPtr fileMapping, uint offset);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr thing);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(IntPtr target, int x, int y, int w, int h, IntPtr source, int sx, int sy, uint mode);

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr thing);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);
}
