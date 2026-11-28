[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $BlankHwpx,
    [string] $TableFixture,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

public static class RhwpDragMouse
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] input, int size);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr window, out WindowRect bounds);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool MoveWindow(IntPtr window, int x, int y, int width, int height, bool repaint);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public UIntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    public static void Move(int x, int y)
    {
        if (!SetCursorPos(x, y)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public static void Begin() { SendButton(2); }
    public static void End() { SendButton(4); }

    public static void ReduceWindowHeight(IntPtr window, int amount)
    {
        WindowRect bounds;
        if (!GetWindowRect(window, out bounds) || !MoveWindow(window, bounds.Left, bounds.Top,
            bounds.Right - bounds.Left, bounds.Bottom - bounds.Top - amount, true))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public static string State()
    {
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf(typeof(GuiThreadInfo)) };
        bool available = GetGUIThreadInfo(0, ref info);
        return String.Format("pressed={0}; captured={1}; focus={2}", GetAsyncKeyState(1) < 0,
            available ? info.Capture.ToInt64() : -1, available ? info.Focus.ToInt64() : -1);
    }

    private static void SendButton(uint flags)
    {
        var packet = new Input { Mouse = new MouseInput { Flags = flags } };
        if (SendInput(1, new[] { packet }, Marshal.SizeOf(typeof(Input))) != 1)
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
'@

function New-DragFixture([string] $source, [string] $destination, [scriptblock] $editSection) {
    Copy-Item -LiteralPath $source -Destination $destination
    $archive = [IO.Compression.ZipFile]::Open($destination, [IO.Compression.ZipArchiveMode]::Update)
    try {
        $entry = $archive.GetEntry('Contents/section0.xml')
        $reader = [IO.StreamReader]::new($entry.Open())
        try { [xml] $section = $reader.ReadToEnd() }
        finally { $reader.Dispose() }
        & $editSection $section
        $entry.Delete()
        $stream = $archive.CreateEntry('Contents/section0.xml').Open()
        try { $section.Save($stream) }
        finally { $stream.Dispose() }
    }
    finally { $archive.Dispose() }
}

function Read-DragViewport($window) {
    $element = Find-RhwpId $window 'DocumentViewport'
    $scroll = $null
    if (-not $element -or -not $element.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern,
            [ref] $scroll)) { return }
    $state = $scroll.Current
    $rect = $element.Current.BoundingRectangle
    if (-not $state.VerticallyScrollable -or $state.VerticalViewSize -le 0 -or $rect.Height -le 0) { return }
    $top = $rect.Height * ($state.VerticalScrollPercent / 100) * (100 / $state.VerticalViewSize - 1)
    [PSCustomObject] @{ top = [Math]::Round($top, 2); rect = $rect; range = $rect.Height * (100 / $state.VerticalViewSize - 1) }
}

function Read-Markers($window, [string] $namePattern) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    $viewport = Read-DragViewport $window
    if (-not $canvas -or -not $viewport) { return }
    foreach ($paragraph in Find-RhwpClass $canvas 'DocumentParagraph') {
        if ($paragraph.Current.IsOffscreen -or $paragraph.Current.Name -notmatch $namePattern) { continue }
        $id = [int] $Matches[1]
        $rect = [System.Windows.Rect]::Intersect($viewport.rect, $paragraph.Current.BoundingRectangle)
        # A single-digit table paragraph can occupy fewer than eight physical pixels.
        if ($rect.IsEmpty -or $rect.Width -lt 2 -or $rect.Height -lt 4) { continue }
        [PSCustomObject] @{ id = $id; x = [int] ($rect.Left + $rect.Width / 2); y = [int] ($rect.Top + $rect.Height / 2) }
    }
}

function Get-EditorWindow {
    return [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
}

function Invoke-HeldDrag($start, [ValidateSet('down','up')][string] $direction, [double] $distance) {
    Set-RhwpForeground $app
    $initial = Read-DragViewport (Get-EditorWindow)
    $sign = if ($direction -eq 'down') { 1 } else { -1 }
    $screen = [Windows.Forms.SystemInformation]::VirtualScreen
    $outsideY = if ($sign -gt 0) { [Math]::Min($initial.rect.Bottom + 75, $screen.Bottom - 5) }
        else { [Math]::Max($initial.rect.Top - 75, $screen.Top + 5) }
    if (($sign -gt 0 -and $outsideY -le $initial.rect.Bottom) -or
        ($sign -lt 0 -and $outsideY -ge $initial.rect.Top)) { throw 'The viewport has no reachable exterior edge.' }

    $trace = [ordered] @{
        direction = $direction; initial = $initial.top; range = $initial.range; requestedDistance = $distance;
        startX = $start.x; startY = $start.y; outsideY = $outsideY; windowHandle = $app.MainWindowHandle.ToInt64();
        viewportTop = $initial.rect.Top; viewportBottom = $initial.rect.Bottom; observedTop = $initial.top
    }
    $proof.pointerTrace.Add($trace)

    # The preliminary click verifies the pointer coordinates belong to the app.
    # Move away from that click so a double click does not select a whole word.
    [RhwpAcceptanceInput]::Click($start.x, $start.y, $app.Id)
    Start-Sleep -Milliseconds 550
    [RhwpDragMouse]::Move($start.x, $start.y)
    [RhwpDragMouse]::Begin()
    try {
        Start-Sleep -Milliseconds 150
        $trace.started = [RhwpDragMouse]::State()
        $insideY = [int] [Math]::Max($initial.rect.Top + 8, [Math]::Min($initial.rect.Bottom - 8, $start.y + $sign * 25))
        [RhwpDragMouse]::Move($start.x, $insideY)
        Start-Sleep -Milliseconds 140
        $trace.inside = [RhwpDragMouse]::State()
        [RhwpDragMouse]::Move($start.x, [int] $outsideY)
        Start-Sleep -Milliseconds 150
        $trace.outside = [RhwpDragMouse]::State()
        $null = Wait-RhwpState $app "stationary held mouse autoscrolls $direction" {
            param($w)
            Assert-RhwpForeground $app
            $view = Read-DragViewport $w
            if ($view) { $trace.observedTop = $view.top }
            $view -and ($view.top - $initial.top) * $sign -ge $distance
        } 10
        $whileHeld = Read-DragViewport (Get-EditorWindow)
    }
    finally { [RhwpDragMouse]::End() }

    Start-Sleep -Milliseconds 275
    $after = Read-DragViewport (Get-EditorWindow)
    Start-Sleep -Milliseconds 500
    $settled = Read-DragViewport (Get-EditorWindow)
    if ([Math]::Abs($settled.top - $after.top) -gt 2) { throw "The viewport still moved after the $direction mouse release." }
    return [PSCustomObject] @{ before = $initial.top; held = $whileHeld.top; released = $settled.top; stopped = $true }
}

function Read-CopiedMarkers {
    [Windows.Forms.Clipboard]::Clear()
    Send-RhwpKeys $app @(0x11, 0x43)
    $deadline = [DateTime]::UtcNow.AddSeconds(6)
    do {
        $text = [Windows.Forms.Clipboard]::GetText()
        if ($text) {
            return @([regex]::Matches($text, 'DRAG-([0-9]+)') | ForEach-Object { [int] $_.Groups[1].Value })
        }
        Start-Sleep -Milliseconds 125
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'Ctrl+C did not copy the held-drag document selection.'
}

$proof = [ordered] @{ status = 'failed'; source = $env:RHWP_APP_SOURCE; pointerTrace = [Collections.Generic.List[object]]::new() }
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$proof.sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash
$app = $null
$scratch = $null
$clipboard = $null
$clipboardRead = $false
try {
    $clipboard = [Windows.Forms.Clipboard]::GetDataObject()
    $clipboardRead = $true
    $scratch = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-drag-scroll-' + [guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $scratch
    $textFixture = Join-Path $scratch 'drag-text.hwpx'
    New-DragFixture (Resolve-Path -LiteralPath $BlankHwpx).Path $textFixture {
        param($section)
        $root = $section.DocumentElement
        $first = $root.FirstChild
        $namespace = $first.NamespaceURI
        $first.SelectSingleNode("*[local-name()='run']/*[local-name()='t']").InnerText = 'DRAG-001'
        [void] $first.RemoveChild($first.SelectSingleNode("*[local-name()='linesegarray']"))
        for ($id = 2; $id -le 90; $id++) {
            $paragraph = $first.CloneNode($false)
            $paragraph.SetAttribute('id', (3121190097 + $id).ToString())
            $run = $section.CreateElement('hp', 'run', $namespace)
            $run.SetAttribute('charPrIDRef', '0')
            $text = $section.CreateElement('hp', 't', $namespace)
            $text.InnerText = ('DRAG-{0:000}' -f $id)
            [void] $run.AppendChild($text)
            [void] $paragraph.AppendChild($run)
            [void] $root.AppendChild($paragraph)
        }
    }
    $app = Start-RhwpProbe $exe $textFixture
    $window = Wait-RhwpState $app 'text fixture has several visible markers' {
        param($w) @(Read-Markers $w '^DRAG-(\d+)$').Count -ge 5
    } 45
    $markers = @(Read-Markers $window '^DRAG-(\d+)$' | Sort-Object id)
    $first = $markers[0]
    $lastBefore = $markers[-1].id
    $proof.down = Invoke-HeldDrag $first 'down' 590
    $proof.downCopiedRows = @(Read-CopiedMarkers)
    if (-not ($proof.downCopiedRows | Where-Object { $_ -gt $lastBefore })) {
        throw 'The downward selection never reached a row that started outside the viewport.'
    }

    $window = Wait-RhwpState $app 'scrolled fixture exposes visible text for upward selection' {
        param($w) @(Read-Markers $w '^DRAG-(\d+)$').Count -ge 3
    } 15
    $markers = @(Read-Markers $window '^DRAG-(\d+)$' | Sort-Object id)
    $firstBefore = $markers[0].id
    $proof.up = Invoke-HeldDrag $markers[-1] 'up' 240
    $proof.upCopiedRows = @(Read-CopiedMarkers)
    if (-not ($proof.upCopiedRows | Where-Object { $_ -lt $firstBefore })) {
        throw 'The upward selection never reached a row that started outside the viewport.'
    }

    if ($TableFixture) {
        if (-not (Stop-RhwpProbe $app)) { throw 'The text editor did not close cleanly.' }
        $app = $null
        $table = Join-Path $scratch 'drag-table.hwpx'
        Copy-Item -LiteralPath (Resolve-Path -LiteralPath $TableFixture).Path -Destination $table
        $app = Start-RhwpProbe $exe $table
        $window = Wait-RhwpState $app 'the original table fixture renders its first, second, and third rows' {
            param($w)
            @(Read-Markers $w '^(1|5|9)$').Count -eq 3
        } 45
        $rows = @(Read-Markers $window '^(1|5|9)$' | Sort-Object id)
        $uncropped = Read-DragViewport $window
        $bottomBetweenRows = [int] (($rows[1].y + $rows[2].y) / 2)
        $proof.tableGeometry = [ordered] @{
            rowCenters = @($rows | ForEach-Object y); originalViewportBottom = $uncropped.rect.Bottom;
            requestedBottom = $bottomBetweenRows
        }
        [RhwpDragMouse]::ReduceWindowHeight($app.MainWindowHandle, [int] ($uncropped.rect.Bottom - $bottomBetweenRows))
        $window = Wait-RhwpState $app 'the resized viewport cuts the table between its second and third rows' {
            param($w)
            $view = Read-DragViewport $w
            $view -and [Math]::Abs($view.rect.Bottom - $bottomBetweenRows) -le 8 -and
                @(Read-Markers $w '^(1)$').Count -eq 1
        } 12
        $proof.tableGeometry.actualBottom = (Read-DragViewport $window).rect.Bottom
        $start = Read-Markers $window '^(1)$'
        $proof.tableDown = Invoke-HeldDrag $start 'down' 200
        $window = Wait-RhwpState $app 'held table drag selects several cells' {
            param($w)
            $status = Find-RhwpId $w 'DocumentStatus'
            $status -and $status.Current.Name -match '셀 ([2-9]|[1-9][0-9]+)개 선택됨'
        } 12
        $proof.tableSelection = (Find-RhwpId $window 'DocumentStatus').Current.Name
    }
    $proof.status = 'passed'
}
catch {
    $proof.error = $_.Exception.Message
    throw
}
finally {
    Write-RhwpEvidence $Evidence $proof
    if ($app) { $null = Stop-RhwpProbe $app }
    if ($scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
    if ($clipboardRead) {
        if ($clipboard) { [Windows.Forms.Clipboard]::SetDataObject($clipboard, $true) }
        else { [Windows.Forms.Clipboard]::Clear() }
    }
}
