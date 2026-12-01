# Used after the probe's existing UI Automation and PID-scoped SendInput helpers have loaded.
if (-not ('RhwpPhysicalProbeWindow' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class RhwpPhysicalProbeWindow
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Point { public int X, Y; }
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("dwmapi.dll")] public static extern int DwmFlush();
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out int value, int size);
    public static IntPtr Hit(int x, int y) { return WindowFromPoint(new Point { X = x, Y = y }); }
    public static IntPtr Root(IntPtr window) { return GetAncestor(window, 2); }
    public static int Cloak(IntPtr window) {
        int value;
        return DwmGetWindowAttribute(window,14,out value,4) >= 0 ? value : -1;
    }
    public static bool Position(IntPtr window, int x, int y, int width, int height) {
        return SetWindowPos(window,IntPtr.Zero,x,y,width,height,0x14);
    }
    public static uint Owner(IntPtr window) {
        uint pid;
        return GetWindowThreadProcessId(window, out pid) == 0 ? 0 : pid;
    }
    public static bool CanHit(IntPtr window, int x, int y) {
        return GetAncestor(WindowFromPoint(new Point { X = x, Y = y }), 2) == window;
    }
    public static bool IsTopmost(IntPtr window) { return (GetWindowLong(window, -20) & 8) != 0; }
    public static bool SetTopmost(IntPtr window, bool value) {
        // Preserve bounds and activation. A physical click may activate this window.
        return SetWindowPos(window, new IntPtr(value ? -1 : -2), 0, 0, 0, 0, 0x13);
    }
}
'@
}

function Set-RhwpForeground($app, [IntPtr]$windowHandle=[IntPtr]::Zero) {
    $app.Refresh()
    if ($windowHandle -eq [IntPtr]::Zero) { $windowHandle=$app.MainWindowHandle }
    if ($app.HasExited -or $windowHandle -eq [IntPtr]::Zero -or [RhwpPhysicalProbeWindow]::Owner($windowHandle) -ne $app.Id) {
        throw 'The physical probe has no editor-owned top-level HWND.'
    }
    if ([RhwpAcceptanceInput]::GetForegroundWindow() -eq $windowHandle) { return }
    [void][RhwpAcceptanceInput]::SetForegroundWindow($windowHandle)
    Start-Sleep -Milliseconds 100
    if ([RhwpAcceptanceInput]::GetForegroundWindow() -eq $windowHandle) { return }

    $window=[System.Windows.Automation.AutomationElement]::FromHandle($windowHandle)
    $windowPattern=$null
    if ($window.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern,[ref]$windowPattern) -and
        $windowPattern.Current.WindowVisualState -eq [System.Windows.Automation.WindowVisualState]::Minimized) {
        $windowPattern.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Normal)
    }
    $raised=$false
    try {
        # Windows may forbid a background test process from transferring the foreground.
        # Expose only the editor for one real activation click, then restore its Z-band before sampling.
        if (-not [RhwpPhysicalProbeWindow]::IsTopmost($windowHandle)) {
            $raised=[RhwpPhysicalProbeWindow]::SetTopmost($windowHandle,$true)
        }
        $deadline=[DateTime]::UtcNow.AddSeconds(4)
        do {
            if ([RhwpAcceptanceInput]::GetForegroundWindow() -eq $windowHandle) { break }
            foreach ($id in @('TitleBarTabDragRegion','TitleBarMenuDragRegion','DocumentViewport')) {
                $location=Find-RhwpId $window $id
                if (-not $location -or $location.Current.IsOffscreen) { continue }
                $bounds=$location.Current.BoundingRectangle
                if ($bounds.IsEmpty -or $bounds.Width -lt 8 -or $bounds.Height -lt 8) { continue }
                $x=[int]($bounds.Left+$bounds.Width/2); $y=[int]($bounds.Top+$bounds.Height/2)
                if (-not [RhwpPhysicalProbeWindow]::CanHit($windowHandle,$x,$y)) { continue }
                # The sender verifies WindowFromPoint's process again immediately before sending.
                [RhwpAcceptanceInput]::Click($x,$y,$app.Id)
                Start-Sleep -Milliseconds 180
                if ([RhwpAcceptanceInput]::GetForegroundWindow() -eq $windowHandle) { break }
            }
            if ([RhwpAcceptanceInput]::GetForegroundWindow() -ne $windowHandle) { Start-Sleep -Milliseconds 100 }
        } while ([DateTime]::UtcNow -lt $deadline)
    } finally {
        if ($raised -and -not [RhwpPhysicalProbeWindow]::SetTopmost($windowHandle,$false)) { throw 'Could not restore the original editor window Z-band.' }
    }
    Start-Sleep -Milliseconds 160
    $actual=[RhwpAcceptanceInput]::GetForegroundWindow()
    if ($actual -ne $windowHandle) { throw "Target HWND $windowHandle (PID $($app.Id)) is not foreground; observed HWND $actual (PID $([RhwpPhysicalProbeWindow]::Owner($actual)))." }
    Assert-RhwpForeground $app
}

function Save-RhwpWindowCapture($app, $window, [string]$path) {
    Assert-RhwpForeground $app
    Add-Type -AssemblyName System.Drawing,System.Windows.Forms
    $r=$window.Current.BoundingRectangle
    $bounds=[Drawing.Rectangle]::FromLTRB([int][Math]::Ceiling($r.Left),[int][Math]::Ceiling($r.Top),
        [int][Math]::Floor($r.Right),[int][Math]::Floor($r.Bottom))
    $area=[Drawing.Rectangle]::Intersect($bounds,[Windows.Forms.Screen]::FromHandle($app.MainWindowHandle).WorkingArea)
    $image=[Drawing.Bitmap]::new($area.Width,$area.Height)
    try {
        $graphics=[Drawing.Graphics]::FromImage($image)
        try { $graphics.CopyFromScreen($area.Location,[Drawing.Point]::Empty,$area.Size) }
        finally { $graphics.Dispose() }
        $image.Save($path,[Drawing.Imaging.ImageFormat]::Png)
    } finally { $image.Dispose() }
    return [IO.Path]::GetFileName($path)
}
