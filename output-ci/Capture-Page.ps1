# 앱에서 배율을 바꾸고 스크롤한 뒤 멈춘 화면을 저장한다.
param([Parameter(Mandatory)][string]$App, [Parameter(Mandatory)][string]$Document, [Parameter(Mandatory)][string]$Out)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationTypes, UIAutomationClient, WindowsBase
Add-Type -ReferencedAssemblies System.dll, System.Core.dll, System.Drawing.dll -TypeDefinition @'
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
public static class PageProbe {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DevMode {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public short SpecVersion, DriverVersion, Size, DriverExtra; public int Fields;
        public int PositionX, PositionY, Orientation, FixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public short LogPixels; public int BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency;
        public int ICMMethod, ICMIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettingsW(string device, int mode, ref DevMode value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettingsW(ref DevMode value, int flags);
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, int data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("dwmapi.dll")] public static extern int DwmFlush();
    public static string Largest(int maxWidth) {
        var mode = new DevMode(); mode.Size = (short)Marshal.SizeOf(typeof(DevMode)); var best = mode; var all = "";
        for (int i = 0; EnumDisplaySettingsW(null, i, ref mode); i++) {
            all += mode.PelsWidth + "x" + mode.PelsHeight + " ";
            if (mode.PelsWidth <= maxWidth && mode.PelsWidth * mode.PelsHeight > best.PelsWidth * best.PelsHeight) best = mode;
        }
        best.Fields = 0x180000;
        return best.PelsWidth + "x" + best.PelsHeight + " result " + ChangeDisplaySettingsW(ref best, 0) + " of " + all;
    }
    public static void Key(byte key, bool down) { keybd_event(key, 0, down ? 0u : 2u, UIntPtr.Zero); }
    public static void Wheel(int notches) { mouse_event(0x800, 0, 0, notches * 120, UIntPtr.Zero); }
    public static byte[] Grab(int x, int y, int width, int height, string png) {
        using (var frame = new Bitmap(width, height, PixelFormat.Format32bppArgb)) {
            using (var g = Graphics.FromImage(frame)) g.CopyFromScreen(x, y, 0, 0, frame.Size);
            if (png != null) frame.Save(png, ImageFormat.Png);
            var data = frame.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var bytes = new byte[width * height * 4];
            for (int row = 0; row < height; row++) Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), bytes, row * width * 4, width * 4);
            frame.UnlockBits(data); return bytes;
        }
    }
    public static bool Same(byte[] a, byte[] b) {
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false; return true;
    }
}
'@
[void][PageProbe]::SetThreadDpiAwarenessContext([IntPtr](-4))
Write-Output ("display " + [PageProbe]::Largest(3840))
$null = New-Item -ItemType Directory -Force $Out
$automation = [System.Windows.Automation.AutomationElement]
function Find([string]$id) {
    $window = $automation::FromHandle($process.MainWindowHandle)
    $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::AutomationIdProperty, $id))
}
$process = Start-Process -FilePath $App -ArgumentList ('"' + $Document + '"') -WorkingDirectory (Split-Path $App) -PassThru
$shots = @()
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(90); $ready = $false
    while (!$ready -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 500; $process.Refresh()
        if ($process.HasExited) { throw "The app exited with code $($process.ExitCode)." }
        if ($process.MainWindowHandle -eq [IntPtr]::Zero -or !$process.MainWindowTitle.Contains([IO.Path]::GetFileName($Document))) { continue }
        try { $position = Find 'PagePosition'; $status = Find 'DocumentStatus'
            $ready = $position -and $position.Current.Name -match '^1\s*/' -and (!$status -or !$status.Current.Name) } catch { }
    }
    if (!$ready) { [void][PageProbe]::Grab(0, 0, 1024, 768, (Join-Path $Out 'not-ready.png')); throw "The document did not become ready: $($process.MainWindowTitle)" }
    $handle = $process.MainWindowHandle
    [void][PageProbe]::ShowWindow($handle, 3); [void][PageProbe]::SetForegroundWindow($handle)
    [void][PageProbe]::SetWindowPos($handle, [IntPtr](-1), 0, 0, 0, 0, 0x43); Start-Sleep -Seconds 3
    $box = (Find 'DocumentViewport').Current.BoundingRectangle; $dpi = [PageProbe]::GetDpiForWindow($handle) / 96.0
    Write-Output "viewport $box dpi $dpi foreground $([PageProbe]::GetForegroundWindow() -eq $handle)"
    $x = [int][Math]::Ceiling($box.Left); $y = [int][Math]::Ceiling($box.Top); $w = [int][Math]::Floor($box.Right) - $x; $h = [int][Math]::Floor($box.Bottom) - $y
    [void][PageProbe]::SetCursorPos($x + [int]($w / 2), $y + [int]($h / 3))
    [PageProbe]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero); [PageProbe]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep -Seconds 1
    function Shoot([string]$name) {
        # 타일이 모두 그려지고 두 번 연속 같은 화면일 때만 저장한다. 깜박이는 캐럿은 허용한다.
        [void][PageProbe]::SetCursorPos($x + $w - 60, $y + $h - 12); Start-Sleep -Milliseconds 1500
        $previous = $null
        for ($i = 0; $i -lt 8; $i++) { [void][PageProbe]::DwmFlush(); $pixels = [PageProbe]::Grab($x, $y, $w, $h, $null); if ([PageProbe]::Same($pixels, $previous)) { break }; $previous = $pixels; Start-Sleep -Milliseconds 250 }
        [void][PageProbe]::Grab($x, $y, $w, $h, (Join-Path $Out "$name.png"))
        [IO.File]::WriteAllBytes((Join-Path $Out "$name.raw"), $pixels)
        $percent = [double]((Find 'ZoomValue').Current.Name -replace '[^0-9.]', '')
        $script:shots += [ordered]@{ name = $name; percent = $percent; dpi = $dpi; width = $w; height = $h; raw = "$name.raw" }
        Write-Output "$name $percent%"
    }
    function Zoom-Key([byte]$key) { [PageProbe]::Key(0x11, $true); [PageProbe]::Key($key, $true); [PageProbe]::Key($key, $false); [PageProbe]::Key(0x11, $false); Start-Sleep -Milliseconds 900 }
    function Point-Page { [void][PageProbe]::SetCursorPos($x + [int]($w / 2) + 37, $y + [int]($h / 3)); Start-Sleep -Milliseconds 100 }
    function Zoom-Wheel([int]$notches) { Point-Page; [PageProbe]::Key(0x11, $true); for ($i = 0; $i -lt [Math]::Abs($notches); $i++) { [PageProbe]::Wheel([Math]::Sign($notches)); Start-Sleep -Milliseconds 250 }; [PageProbe]::Key(0x11, $false); Start-Sleep -Milliseconds 900 }
    function Scroll([int]$notches) { Point-Page; for ($i = 0; $i -lt [Math]::Abs($notches); $i++) { [PageProbe]::Wheel([Math]::Sign($notches)); Start-Sleep -Milliseconds 250 }; Start-Sleep -Milliseconds 900 }
    Shoot 'opened'
    Zoom-Key 0x30; Shoot 'key-100'
    Zoom-Key 0x6B; Shoot 'key-125'; Scroll -1; Shoot 'key-125-scrolled'
    Zoom-Key 0x6B; Shoot 'key-156'
    Zoom-Key 0x30
    Zoom-Wheel 1; Shoot 'wheel-1'; Scroll -1; Shoot 'wheel-1-scrolled'
    Zoom-Wheel 1; Shoot 'wheel-2'
    Zoom-Wheel 1; Shoot 'wheel-3'
    Zoom-Key 0x6B; Shoot 'wheel-then-key'; Zoom-Wheel -4; Shoot 'wheel-back'
    Zoom-Key 0x30; Shoot 'key-100-after-wheel'
} finally {
    if ($shots.Count) { [IO.File]::WriteAllText((Join-Path $Out 'shots.json'), (ConvertTo-Json -InputObject @($shots))) }
    if (!$process.HasExited) { [void]$process.CloseMainWindow(); if (!$process.WaitForExit(8000)) { $process.Kill() } }
}
