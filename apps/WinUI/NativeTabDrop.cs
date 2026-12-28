using System.Runtime.InteropServices;
using Windows.Graphics;

namespace Rhwp.WinUI;

internal static class NativeTabDrop
{
    private const int VirtualLeftButton = 0x01;
    private const int VirtualRightButton = 0x02;
    private const int VirtualEscape = 0x1B;
    private const int SwapButtonMetric = 23;
    private const uint RootAncestor = 2;
    private const uint NextWindow = 2;
    private const uint CloakAttribute = 13;
    private const uint CloakedAttribute = 14;
    private const int CloakedByApp = 1;

    internal static bool TrySetCloak(nint window, bool cloak)
    {
        int value = cloak ? 1 : 0;
        return DwmSetWindowAttribute(window, CloakAttribute, in value, sizeof(int)) >= 0;
    }

    internal static void RevealReservedWindow(nint window)
    {
        if (TrySetCloak(window, false)) return;
        // If desktop composition restarted, our cloak may have disappeared already.
        if (DwmGetWindowAttribute(window, CloakedAttribute, out int state, sizeof(int)) >= 0 && (state & CloakedByApp) == 0)
            return;
        throw new InvalidOperationException("떼어낸 문서 창을 표시할 수 없습니다.");
    }

    internal static bool IsForeground(nint window) => window != 0 && GetForegroundWindow() == window;

    internal static bool PrimaryButtonDown =>
        GetAsyncKeyState(GetSystemMetrics(SwapButtonMetric) == 0 ? VirtualLeftButton : VirtualRightButton) < 0;

    internal static PointInt32? ReleasedPointer() =>
        !PrimaryButtonDown && GetAsyncKeyState(VirtualEscape) >= 0 && GetCursorPos(out var point) ? point : null;

    internal static nint WindowBehindPreview(PointInt32 pointer, nint preview)
    {
        if (preview == 0 || !IsWindowVisible(preview) ||
            GetWindowThreadProcessId(GetForegroundWindow(), out uint foregroundProcess) == 0 ||
            foregroundProcess != Environment.ProcessId || PrimaryButtonDown)
            return 0;
        nint front = GetAncestor(WindowFromPoint(pointer), RootAncestor);
        if (front != preview)
            return front;

        // The dragged preview follows the mouse and can cover its destination. Respect
        // intervening app windows and popups in the native desktop's actual Z order.
        var visited = new HashSet<nint> { preview };
        for (nint hwnd = GetWindow(preview, NextWindow); hwnd != 0 && visited.Add(hwnd); hwnd = GetWindow(hwnd, NextWindow))
        {
            if (IsWindowVisible(hwnd) && !IsIconic(hwnd) && GetWindowRect(hwnd, out var rect) &&
                pointer.X >= rect.Left && pointer.X < rect.Right && pointer.Y >= rect.Top && pointer.Y < rect.Bottom &&
                (DwmGetWindowAttribute(hwnd, CloakedAttribute, out int cloaked, sizeof(int)) != 0 || cloaked == 0))
                return hwnd;
        }
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PointInt32 point);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(PointInt32 pointer);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out NativeRect result);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, uint attribute, in int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, uint attribute, out int value, int size);
}
