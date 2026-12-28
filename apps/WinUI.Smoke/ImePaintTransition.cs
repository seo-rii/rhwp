using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

// Built together with the Windows probe's NativeKeyPaintSampler by Measure-KoreanImePaint.ps1.
public sealed class ImePaintTransition
{
    private readonly List<int> offsets = new List<int>();
    private readonly byte[] before;
    private readonly byte[] after;

    public ImePaintTransition(byte[] before, byte[] after, int width, bool movingMarker)
    {
        if (width <= 0 || before.Length != after.Length || before.Length % (width * 4) != 0)
            throw new ArgumentException("The calibration frames must have the same geometry.");
        this.before = before;
        this.after = after;
        var columns = new HashSet<int>();
        var rows = new HashSet<int>();
        for (int i = 0; i < before.Length; i += 4)
        {
            if (Math.Abs(Shade(before, i) - Shade(after, i)) < 64) continue;
            offsets.Add(i);
            columns.Add(i / 4 % width);
            rows.Add(i / 4 / width);
        }
        var added = NativeKeyPaintSampler.CompareInk(before, after, width);
        if (movingMarker)
        {
            var removed = NativeKeyPaintSampler.CompareInk(after, before, width);
            if (removed.AddedPixels < 8 || added.AddedPixels < 8)
                throw new InvalidOperationException("The printed marker must leave and enter pixels when Space commits.");
        }
        if (offsets.Count < 16 || columns.Count < 4 || rows.Count < 3 || added.AdjacentColumns < 4)
            throw new InvalidOperationException("Expected a visible glyph transition wider than a blinking caret.");
    }

    private static int Shade(byte[] frame, int i)
    {
        return (19 * frame[i] + 183 * frame[i + 1] + 54 * frame[i + 2] + 128) >> 8;
    }

    public bool Matches(byte[] frame, bool final)
    {
        if (frame.Length != before.Length) throw new ArgumentException("Frame dimensions changed.");
        var reference = final ? after : before;
        int matched = 0;
        foreach (int i in offsets)
            if (Math.Abs(Shade(frame, i) - Shade(reference, i)) <= 24) matched++;
        return matched >= 0.90 * offsets.Count;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Size = 220)]
    private struct DisplayMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public ushort SpecVersion, DriverVersion, Size, DriverExtra;
        public uint Fields;
        public int X, Y;
        public uint Orientation, FixedOutput;
        public short Color, Duplex, YResolution, TrueTypeOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public ushort LogPixels;
        public uint BitsPerPixel, Width, Height, Flags, Frequency;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string deviceName, int modeNumber, ref DisplayMode mode);

    public static uint DisplayFrequency(string deviceName)
    {
        var mode = new DisplayMode { Size = (ushort)Marshal.SizeOf(typeof(DisplayMode)) };
        if (!EnumDisplaySettings(deviceName, -1, ref mode) || mode.Frequency < 2)
            throw new InvalidOperationException("Could not determine the test window's monitor refresh rate.");
        return mode.Frequency;
    }

    public sealed class Result
    {
        public double FirstMatchingFrameMs;
        public double ConfirmationMs;
        public double MaxCaptureGapMs;
        public int Frames;
    }

    public Result Observe(NativeKeyPaintSampler reader, int x, int y, Stopwatch clock)
    {
        var result = new Result();
        double first = -1, previous = 0;
        while (clock.ElapsedMilliseconds < 4000)
        {
            double start = clock.Elapsed.TotalMilliseconds;
            byte[] pixels = reader.ReadPixels(x, y);
            double end = clock.Elapsed.TotalMilliseconds;
            result.Frames++;
            result.MaxCaptureGapMs = Math.Max(result.MaxCaptureGapMs, start - previous);
            previous = start;
            if (!Matches(pixels, true)) first = -1;
            else if (first < 0) first = end;
            else
            {
                result.FirstMatchingFrameMs = first;
                result.ConfirmationMs = end;
                return result;
            }
            Thread.Sleep(2);
        }
        throw new TimeoutException("The calibrated glyph pixels never appeared in two consecutive desktop captures.");
    }
}
