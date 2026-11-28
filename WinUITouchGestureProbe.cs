using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

public static class WinUITouchGestureProbe
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerInfo
    {
        public uint Type, Id, FrameId, Flags;
        public IntPtr Device, Window;
        public Point PixelLocation, HimetricLocation, PixelLocationRaw, HimetricLocationRaw;
        public uint Time, HistoryCount;
        public int InputData;
        public uint KeyStates;
        public ulong PerformanceCount;
        public uint ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TouchInfo
    {
        public PointerInfo Pointer;
        public uint Flags, Mask;
        public Rect Contact, ContactRaw;
        public uint Orientation, Pressure;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool InitializeTouchInjection(uint count, uint feedback);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool InjectTouchInput(uint count, [In] TouchInfo[] contacts);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    public static void Initialize()
    {
        if (!InitializeTouchInjection(2, 3))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public static void Pinch(int process, int x, int y, int start, int end, int panY)
    {
        const uint down = 0x00010000, update = 0x00020000, up = 0x00040000;
        const int steps = 14;
        int maximum = Math.Max(start, end);
        AssertWindow(process, x - maximum, Math.Min(y, y + panY));
        AssertWindow(process, x + maximum, Math.Max(y, y + panY));
        Send(x, y, start, down | 0x6);
        for (int step = 1; step <= steps; step++)
        {
            Thread.Sleep(16);
            Send(x, y + panY * step / steps, start + (end - start) * step / steps, update | 0x6);
        }
        Thread.Sleep(16);
        Send(x, y + panY, end, up);
    }

    private static void Send(int x, int y, int distance, uint flags)
    {
        var contacts = new[] { Contact(0, x - distance, y, flags), Contact(1, x + distance, y, flags) };
        if (!InjectTouchInput(2, contacts))
        {
            int error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error, string.Format("InjectTouchInput failed for flags 0x{0:X}, error {1}.", flags, error));
        }
    }

    private static TouchInfo Contact(uint id, int x, int y, uint flags)
    {
        return new TouchInfo
        {
            Pointer = new PointerInfo { Type = 2, Id = id, Flags = flags, PixelLocation = new Point { X = x, Y = y } },
            Mask = 0x7,
            Contact = new Rect { Left = x - 3, Top = y - 3, Right = x + 3, Bottom = y + 3 },
            Orientation = 90,
            Pressure = 512,
        };
    }

    private static void AssertWindow(int expected, int x, int y)
    {
        uint observed;
        GetWindowThreadProcessId(WindowFromPoint(new Point { X = x, Y = y }), out observed);
        if (observed != (uint)expected)
            throw new InvalidOperationException("The pinch contact would leave the expected app window.");
    }
}
