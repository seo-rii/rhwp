# 앱에서 배율을 바꾸고 스크롤한 뒤 멈춘 화면을 저장한다.
param([Parameter(Mandatory)][string]$App, [Parameter(Mandatory)][string]$Document, [Parameter(Mandatory)][string]$Out,
    # 화면보다 큰 창은 넓은 모니터처럼 타일 수를 정한다. 화면에 걸친 부분만 잰다.
    [ValidateSet('screen', 'large', 'row')][string]$Window = 'screen', [int]$Scale = 100)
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
    [StructLayout(LayoutKind.Sequential)] struct Id { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)] struct Header { public int Type, Size; public Id Adapter; public uint Source; }
    [StructLayout(LayoutKind.Sequential)] struct ScaleRange { public Header Header; public int Min, Current, Max; }
    [StructLayout(LayoutKind.Sequential)] struct ScaleValue { public Header Header; public int Relative; }
    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint paths, byte[] pathData, ref uint modes, byte[] modeData, IntPtr topology);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref ScaleRange value);
    [DllImport("user32.dll")] static extern int DisplayConfigSetDeviceInfo(ref ScaleValue value);
    public static string DisplayScale(int percent) {
        // 설정 앱의 "배율"과 같은 값이다. 권장 배율과의 단계 차이로 주고받는다.
        int[] steps = { 100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500 };
        uint paths, modes; int error = GetDisplayConfigBufferSizes(2, out paths, out modes);
        var path = new byte[paths * 72]; var mode = new byte[modes * 64];
        if (error == 0) error = QueryDisplayConfig(2, ref paths, path, ref modes, mode, IntPtr.Zero);
        if (error != 0 || paths == 0) return "query " + error;
        var id = new Id { Low = BitConverter.ToUInt32(path, 0), High = BitConverter.ToInt32(path, 4) };
        uint source = BitConverter.ToUInt32(path, 8);
        var range = new ScaleRange { Header = new Header { Type = -3, Size = Marshal.SizeOf(typeof(ScaleRange)), Adapter = id, Source = source } };
        error = DisplayConfigGetDeviceInfo(ref range); if (error != 0) return "get " + error;
        int relative = Array.IndexOf(steps, percent) + range.Min;
        var value = new ScaleValue { Header = new Header { Type = -4, Size = Marshal.SizeOf(typeof(ScaleValue)), Adapter = id, Source = source }, Relative = relative };
        error = DisplayConfigSetDeviceInfo(ref value);
        return "range " + range.Min + ".." + range.Max + " was " + range.Current + " set " + relative + " result " + error;
    }
    public static void Key(byte key, bool down) { keybd_event(key, 0, down ? 0u : 2u, UIntPtr.Zero); }
    public static void Wheel(int notches) { mouse_event(0x800, 0, 0, notches * 120, UIntPtr.Zero); }
    public static byte[] Grab(int x, int y, int width, int height, string png) {
        using (var frame = new Bitmap(width, height, PixelFormat.Format32bppArgb)) {
            using (var g = Graphics.FromImage(frame)) g.CopyFromScreen(x, y, 0, 0, frame.Size);
            if (!String.IsNullOrEmpty(png)) frame.Save(png, ImageFormat.Png);
            var data = frame.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var bytes = new byte[width * height * 4];
            for (int row = 0; row < height; row++) Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), bytes, row * width * 4, width * 4);
            frame.UnlockBits(data); return bytes;
        }
    }
    // 마지막으로 화면이 바뀐 때까지의 시간. 깜박이는 캐럿처럼 작은 변화는 세지 않는다.
    public static System.Diagnostics.Stopwatch Clock;
    public static void Start() { Clock = System.Diagnostics.Stopwatch.StartNew(); }
    // 먹: 어두운 화소 수. 이미 그린 쪽이 지워졌다 다시 그려지면 도중의 최솟값이 처음과 끝보다 작다.
    static int Ink(byte[] pixels) { int dark = 0; for (int i = 1; i < pixels.Length; i += 4) if (pixels[i] < 160) dark++; return dark; }
    public static string Settle(int x, int y, int width, int height, int quiet, int limit) {
        var clock = Clock; long last = 0; int changes = 0; byte[] previous = Grab(x, y, width, height, null); int shots = 1;
        long started = clock.ElapsedMilliseconds; var inks = new System.Text.StringBuilder(Ink(previous) + "@" + started);
        while (clock.ElapsedMilliseconds - last < quiet && clock.ElapsedMilliseconds < limit) {
            long at = clock.ElapsedMilliseconds; var pixels = Grab(x, y, width, height, null); shots++; int different = 0;
            for (int i = 0; i < pixels.Length; i += 4) if (pixels[i + 1] != previous[i + 1]) different++;
            if (different > 400) { last = at; changes++; previous = pixels; inks.Append(" " + Ink(pixels) + "@" + at); }
        }
        return last + " ms, " + changes + " changes in " + shots + " captures, ink " + inks;
    }
    public static bool Same(byte[] a, byte[] b) {
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false; return true;
    }
}
'@
[void][PageProbe]::SetThreadDpiAwarenessContext([IntPtr](-4))
Write-Output ("display " + [PageProbe]::Largest(3840))
Write-Output ("scale $Scale " + [PageProbe]::DisplayScale($Scale)); Start-Sleep -Seconds 2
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
    [void][PageProbe]::ShowWindow($handle, $(if ($Window -eq 'screen') { 3 } else { 9 })); [void][PageProbe]::SetForegroundWindow($handle)
    [void][PageProbe]::SetWindowPos($handle, [IntPtr](-1), 0, 0, 0, 0, 0x43)
    # 3840x2100은 작업 표시줄을 뺀 4K 화면이다.
    if ($Window -ne 'screen') { [void][PageProbe]::SetWindowPos($handle, [IntPtr]::Zero, $(if ($Window -eq 'row') { 0 } else { -960 }), -300, 3840, 2100, 0x454) }
    Start-Sleep -Seconds 3
    $box = (Find 'DocumentViewport').Current.BoundingRectangle; $dpi = [PageProbe]::GetDpiForWindow($handle) / 96.0
    Write-Output "viewport $box dpi $dpi foreground $([PageProbe]::GetForegroundWindow() -eq $handle)"
    $x = [Math]::Max(0, [int][Math]::Ceiling($box.Left)); $y = [Math]::Max(0, [int][Math]::Ceiling($box.Top))
    $w = [Math]::Min(1920, [int][Math]::Floor($box.Right)) - $x; $h = [Math]::Min(1080, [int][Math]::Floor($box.Bottom)) - $y
    # 여러 쪽이 나란하면 첫 쪽이 있는 왼쪽만 잰다.
    $page = if ($Window -eq 'row') { [Math]::Min($w, 1240) } else { $w }
    [void][PageProbe]::SetCursorPos($x + [int]($w / 2), $y + [int]($h / 3))
    [PageProbe]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero); [PageProbe]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep -Seconds 1
    function Shoot([string]$name) {
        # 타일이 모두 그려지고 두 번 연속 같은 화면일 때만 저장한다. 깜박이는 캐럿은 허용한다.
        [void][PageProbe]::SetCursorPos($x + $w - 60, $y + $h - 12); Start-Sleep -Milliseconds 1500
        $previous = $null
        for ($i = 0; $i -lt 8; $i++) { [void][PageProbe]::DwmFlush(); $pixels = [PageProbe]::Grab($x, $y, $page, $h, $null); if ([PageProbe]::Same($pixels, $previous)) { break }; $previous = $pixels; Start-Sleep -Milliseconds 250 }
        [void][PageProbe]::Grab($x, $y, $page, $h, (Join-Path $Out "$name.png"))
        [IO.File]::WriteAllBytes((Join-Path $Out "$name.raw"), $pixels)
        $percent = [double]((Find 'ZoomValue').Current.Name -replace '[^0-9.]', '')
        $script:shots += [ordered]@{ name = $name; percent = $percent; dpi = $dpi; width = $page; height = $h; raw = "$name.raw" }
        Write-Output "$name $percent%"
    }
    function Zoom-Key([byte]$key) { [PageProbe]::Start(); [PageProbe]::Key(0x11, $true); [PageProbe]::Key($key, $true); [PageProbe]::Key($key, $false); [PageProbe]::Key(0x11, $false); Settle "key $key" }
    function Settle([string]$what) { Write-Output "settle $what $([PageProbe]::Settle($x, $y, $w, $h, 2500, 20000))" }
    function Point-Page { [void][PageProbe]::SetCursorPos($x + [int]($w / 2) + 37, $y + [int]($h / 3)); Start-Sleep -Milliseconds 100 }
    function Zoom-Wheel([int]$notches) { Point-Page; [PageProbe]::Start(); [PageProbe]::Key(0x11, $true); for ($i = 0; $i -lt [Math]::Abs($notches); $i++) { [PageProbe]::Wheel([Math]::Sign($notches)); Start-Sleep -Milliseconds 250 }; [PageProbe]::Key(0x11, $false); Settle "wheel $notches" }
    function Scroll([int]$notches) { Point-Page; [PageProbe]::Start(); for ($i = 0; $i -lt [Math]::Abs($notches); $i++) { [PageProbe]::Wheel([Math]::Sign($notches)); Start-Sleep -Milliseconds 250 }; Settle "scroll $notches" }
    function Scroll-Percent([double]$percent) {
        $pattern = (Find 'DocumentViewport').GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
        $pattern.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, $percent); Start-Sleep -Milliseconds 900
    }
    if ($Window -eq 'row') {
        Zoom-Key 0x30; Shoot 'row-100'; Zoom-Key 0x6D; Shoot 'row-80'; Zoom-Key 0x30
        Zoom-Wheel 1; Shoot 'row-wheel-1'; Zoom-Wheel 1; Shoot 'row-wheel-2'; Zoom-Wheel 1; Shoot 'row-wheel-3'
        Zoom-Key 0x6B; Zoom-Key 0x6B; Zoom-Key 0x6B; Shoot 'row-in'; Zoom-Key 0x30; Shoot 'row-100-back'
        return
    }
    if ($Window -eq 'large') {
        Zoom-Key 0x30; Shoot 'large-100'
        for ($i = 0; $i -lt 4; $i++) { Zoom-Key 0x6B }; Shoot 'large-key-4'
        Zoom-Key 0x6B; Shoot 'large-key-5'; Zoom-Key 0x6B; Shoot 'large-key-6'
        Zoom-Wheel -1; Shoot 'large-wheel'; Scroll -1; Shoot 'large-wheel-scrolled'
        Zoom-Key 0x30; Shoot 'large-100-back'
        return
    }
    Shoot 'opened'
    Zoom-Key 0x30; Shoot 'key-100'
    Zoom-Key 0x6B; Shoot 'key-125'; Scroll -1; Shoot 'key-125-scrolled'
    Zoom-Key 0x6B; Shoot 'key-156'
    try { Scroll-Percent 23.4567; Shoot 'key-156-percent' } catch { Write-Output "percent scroll: $_" }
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
