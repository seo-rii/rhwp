using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

public sealed class NativeKeyPaintSampler : IDisposable
{
    public sealed class InkFrame
    {
        public double StartedMs { get; set; }
        public double CompletedMs { get; set; }
        public int AddedPixels { get; set; }
        public int AdjacentColumns { get; set; }
    }

    public sealed class Observation
    {
        public double? FirstInkMs { get; set; }
        public double? ConfirmedInkMs { get; set; }
        public double? LastWithoutInkMs { get; set; }
        public double MaxSampleGapMs { get; set; }
        public List<InkFrame> Samples { get; private set; }

        public Observation()
        {
            Samples = new List<InkFrame>();
        }
    }

    private readonly IntPtr window;
    private readonly uint owner;
    private readonly int width;
    private readonly int height;
    private readonly byte[] pixels;
    private IntPtr desktop;
    private IntPtr buffer;
    private IntPtr bitmap;
    private IntPtr previous;
    private IntPtr bits;

    public NativeKeyPaintSampler(IntPtr window, uint owner, int width, int height)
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

    private void Capture(int x, int y)
    {
        if (!TargetOwnsFrame(x, y))
            throw new InvalidOperationException("The editor does not own the capture area.");
        const uint SourceCopyWithLayeredWindows = 0x40CC0020;
        if (!BitBlt(buffer, 0, 0, width, height, desktop, x, y, SourceCopyWithLayeredWindows))
            throw GdiFailure("BitBlt");
        GdiFlush();
        if (!TargetOwnsFrame(x, y))
            throw new InvalidOperationException("The editor lost the capture area.");
        Marshal.Copy(bits, pixels, 0, pixels.Length);
    }

    public byte[] ReadPixels(int x, int y)
    {
        Capture(x, y);
        return (byte[])pixels.Clone();
    }

    private static int Luma(byte[] image, int offset)
    {
        return (54 * image[offset + 2] + 183 * image[offset + 1] + 19 * image[offset] + 128) >> 8;
    }

    public static InkFrame CompareInk(byte[] baseline, byte[] frame, int width)
    {
        if (width <= 0 || frame.Length % (width * 4) != 0 ||
            (baseline != null && baseline.Length != frame.Length))
            throw new ArgumentException("The baseline and sample dimensions must match.");

        var metrics = new InkFrame();
        int adjacent = 0;
        for (int x = 0; x < width; x++)
        {
            int columnInk = 0;
            for (int offset = x * 4; offset < frame.Length; offset += width * 4)
            {
                int shade = Luma(frame, offset);
                int prior = baseline == null ? 255 : Luma(baseline, offset);
                if (shade <= 191 && prior - shade >= 36) columnInk++;
            }
            metrics.AddedPixels += columnInk;
            adjacent = columnInk >= 2 ? adjacent + 1 : 0;
            metrics.AdjacentColumns = Math.Max(metrics.AdjacentColumns, adjacent);
        }
        return metrics;
    }

    public Observation ObserveInk(int x, int y, byte[] baseline, Stopwatch clock,
        int intervalMs, int durationMs, int requiredColumns, int requiredPixels)
    {
        var result = new Observation();
        InkFrame previousCandidate = null;
        double previousStart = 0;
        while (clock.Elapsed.TotalMilliseconds <= durationMs)
        {
            double started = clock.Elapsed.TotalMilliseconds;
            Capture(x, y);
            double completed = clock.Elapsed.TotalMilliseconds;
            InkFrame frame = CompareInk(baseline, pixels, width);
            frame.StartedMs = Math.Round(started, 2);
            frame.CompletedMs = Math.Round(completed, 2);
            if (result.Samples.Count != 0)
                result.MaxSampleGapMs = Math.Max(result.MaxSampleGapMs, started - previousStart);
            previousStart = started;
            result.Samples.Add(frame);

            if (frame.AdjacentColumns >= requiredColumns && frame.AddedPixels >= requiredPixels)
            {
                if (previousCandidate != null)
                {
                    result.FirstInkMs = previousCandidate.CompletedMs;
                    result.ConfirmedInkMs = frame.CompletedMs;
                    break;
                }
                previousCandidate = frame;
            }
            else
            {
                previousCandidate = null;
                result.LastWithoutInkMs = frame.CompletedMs;
            }

            double next = started + intervalMs;
            double remaining = next - clock.Elapsed.TotalMilliseconds;
            if (remaining > 3) Thread.Sleep((int)remaining - 1);
            while (clock.Elapsed.TotalMilliseconds < next) Thread.SpinWait(128);
        }
        result.MaxSampleGapMs = Math.Round(result.MaxSampleGapMs, 2);
        return result;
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
