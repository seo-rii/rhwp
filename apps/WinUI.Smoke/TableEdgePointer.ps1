# Real desktop pixels and mouse packets for the native table-edge acceptance probe.
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
public static class TableEdgePointer {
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct CursorState { public int Size, Flags; public IntPtr Cursor; public Point Position; }
    [StructLayout(LayoutKind.Sequential)] private struct Mouse { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct Keyboard { public ushort Key, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Explicit)] private struct Packet {
        [FieldOffset(0)] public Mouse Mouse;
        [FieldOffset(0)] public Keyboard Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public Packet Data; }

    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool GetCursorInfo(ref CursorState info);
    [DllImport("user32.dll", EntryPoint="LoadCursorW", ExactSpelling=true)] public static extern IntPtr SystemCursor(IntPtr instance, IntPtr id);
    [DllImport("user32.dll", SetLastError=true)] public static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int w, int h, int frame, IntPtr brush, uint flags);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] public static extern uint GetDoubleClickTime();
    [DllImport("user32.dll", SetLastError=true)] private static extern uint SendInput(uint count, Input[] inputs, int size);

    public static CursorState State() {
        var state = new CursorState { Size = Marshal.SizeOf(typeof(CursorState)) };
        if (!GetCursorInfo(ref state)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return state;
    }
    private static void Send(Input input) {
        if (SendInput(1, new[] { input }, Marshal.SizeOf(typeof(Input))) != 1)
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }
    private static void Send(Mouse mouse) { Send(new Input { Data = new Packet { Mouse = mouse } }); }
    public static void Control(bool down) {
        Send(new Input { Type = 1, Data = new Packet { Keyboard = new Keyboard { Key = 0x11, Flags = down ? 0u : 2u } } });
    }
    public static void Button(bool down) { Send(new Mouse { Flags = down ? 2u : 4u }); }
    public static void Move(int x, int y) {
        int left = GetSystemMetrics(76), top = GetSystemMetrics(77);
        int width = GetSystemMetrics(78), height = GetSystemMetrics(79);
        if (x < left || y < top || x >= left + width || y >= top + height) throw new ArgumentOutOfRangeException();
        Send(new Mouse { X = (int)((2L*(x-left)+1)*32768/width), Y = (int)((2L*(y-top)+1)*32768/height),
            Flags = 0x8000 | 0x4000 | 0x2000 | 1 }); // Absolute, virtual desktop, uncoalesced move.
    }
}
'@

function Get-CursorSignature([IntPtr]$cursor) {
    if ($cursor -eq [IntPtr]::Zero) { return '' }
    $bitmap=[Drawing.Bitmap]::new(64,32)
    $graphics=[Drawing.Graphics]::FromImage($bitmap)
    $stream=[IO.MemoryStream]::new()
    $sha=[Security.Cryptography.SHA256]::Create()
    try {
        $graphics.Clear([Drawing.Color]::White)
        $graphics.FillRectangle([Drawing.Brushes]::Black,0,0,32,32)
        $dc=$graphics.GetHdc()
        try {
            foreach ($x in @(0,32)) {
                if (-not [TableEdgePointer]::DrawIconEx($dc,$x,0,$cursor,32,32,0,[IntPtr]::Zero,3)) {
                    throw 'Could not read the desktop cursor image.'
                }
            }
        } finally { $graphics.ReleaseHdc($dc) }
        $bitmap.Save($stream,[Drawing.Imaging.ImageFormat]::Png)
        return [Convert]::ToBase64String($sha.ComputeHash($stream.ToArray()))
    } finally { $sha.Dispose(); $stream.Dispose(); $graphics.Dispose(); $bitmap.Dispose() }
}

function Test-SystemCursor($at,[int]$id,$entry,[string]$field) {
    $expected=[TableEdgePointer]::SystemCursor([IntPtr]::Zero,[IntPtr]$id)
    $signature=Get-CursorSignature $expected
    if (!$signature) { throw 'The desktop did not supply the expected system cursor.' }
    $handles=@{}
    $deadline=[DateTime]::UtcNow.AddSeconds(2)
    [TableEdgePointer]::Move($at.x,$at.y)
    do {
        Start-Sleep -Milliseconds 40
        $state=[TableEdgePointer]::State()
        $handle=$state.Cursor.ToInt64()
        if (!$handles.ContainsKey($handle)) { $handles[$handle]=Get-CursorSignature $state.Cursor }
        $same=$handle -ne 0 -and ($state.Cursor -eq $expected -or $handles[$handle] -ceq $signature)
        $entry[$field]=[ordered]@{resource=$id;x=$state.Position.X;y=$state.Position.Y;flags=$state.Flags;handle=$handle;
            reference=$expected.ToInt64();image=$handles[$handle];referenceImage=$signature;matched=$same}
        if ($same -and ($state.Flags -band 1) -and $state.Position.X -eq $at.x -and $state.Position.Y -eq $at.y) { return $true }
    } while ([DateTime]::UtcNow -lt $deadline)
    return $false
}

function Read-DesktopPatch([int]$x,[int]$y,[int]$width,[int]$height) {
    $bitmap=[Drawing.Bitmap]::new($width,$height)
    $graphics=[Drawing.Graphics]::FromImage($bitmap)
    try { $graphics.CopyFromScreen($x,$y,0,0,$bitmap.Size); return $bitmap }
    catch { $bitmap.Dispose(); throw }
    finally { $graphics.Dispose() }
}

function Find-PaintedEdge($cell,$nextCol,$nextRow,[bool]$column,$owner,$entry) {
    # UIA paragraph bounds cover glyphs, not cell borders. Locate the continuous
    # ink stroke in the blank space between those glyphs and check both paper flanks.
    $cx=[int]($cell.Left+$cell.Width/2); $cy=[int]($cell.Top+$cell.Height/2)
    $colGap=[int]($nextCol.Left+$nextCol.Width/2)-$cx
    $rowGap=[int]($nextRow.Top+$nextRow.Height/2)-$cy
    if ($colGap -le 12 -or $rowGap -le 6) { throw "Adjacent cell text bounds are too small ($colGap, $rowGap)." }
    if ($column) {
        $lo=[int][Math]::Ceiling($cell.Right)+1; $hi=[int][Math]::Floor($nextCol.Left)-1
        $cross=$cy; $radius=[Math]::Max(2,[Math]::Min(8,[int]($rowGap/4)))
        $left=$lo-3; $top=$cross-$radius; $width=$hi-$lo+7; $height=2*$radius+1
    } else {
        $lo=$cy+1; $hi=$cy+$rowGap-1
        $cross=$cx+[int]($colGap/2); $radius=[Math]::Min(18,[int]($colGap/6))
        $top=$lo-3; $left=$cross-$radius; $height=$hi-$lo+7; $width=2*$radius+1
    }
    if ($lo -gt $hi) { throw 'The adjacent paragraphs do not leave space for an edge.' }
    if (-not [RhwpPhysicalProbeWindow]::CanHit($owner,$left,$top) -or
        -not [RhwpPhysicalProbeWindow]::CanHit($owner,($left+$width-1),($top+$height-1))) { throw 'The cell border is covered by another window.' }
    $deadline=[DateTime]::UtcNow.AddSeconds(5)
    do {
        $bitmap=Read-DesktopPatch $left $top $width $height
        $bestScore=0
        try {
            for ($p=$lo; $p -le $hi; $p++) {
                $score=0; $count=0; $n=0
                for ($d=-$radius; $d -le $radius; $d+=2) {
                    if ($column) { $x=$p-$left; $y=$cross+$d-$top; $dx=3; $dy=0 }
                    else { $x=$cross+$d-$left; $y=$p-$top; $dx=0; $dy=3 }
                    $ink=$bitmap.GetPixel($x,$y).R
                    $paper=[Math]::Min($bitmap.GetPixel($x-$dx,$y-$dy).R,$bitmap.GetPixel($x+$dx,$y+$dy).R)
                    $contrast=$paper-$ink
                    if ($contrast -ge 20) { $score+=$contrast; $count++ }
                    $n++
                }
                if ($count -ge [Math]::Ceiling(0.8*$n) -and $score -gt $bestScore) {
                    $bestScore=$score; $best=$p; $hits=$count
                }
            }
        } finally { $bitmap.Dispose() }
        if ($bestScore) {
            $x=if ($column) {$best} else {$cross}; $y=if ($column) {$cross} else {$best}
            $entry.paintedEdge=[ordered]@{x=$x;y=$y;strokeSamples=$hits;sampleCount=$n;contrastSum=$bestScore}
            return @{x=$x;y=$y}
        }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "No continuous painted table edge between screen $lo and $hi (perpendicular coordinate $cross)."
}

function Read-GuideContrast($before,$during,[bool]$column) {
    # A guide leaves a narrow new line along the edge, with unchanged pixels on
    # either side. A broad cell selection or window redraw must not count.
    $strongest=0
    for ($offset=-3; $offset -le 3; $offset++) {
        $hits=0
        for ($distance=-3; $distance -le 3; $distance++) {
            if ($column) { $x=7+$offset; $y=7+$distance; $dx=3; $dy=0 }
            else { $x=7+$distance; $y=7+$offset; $dx=0; $dy=3 }
            $narrow=$true
            foreach ($side in @(-1,0,1)) {
                $a=$before.GetPixel($x+$side*$dx,$y+$side*$dy); $b=$during.GetPixel($x+$side*$dx,$y+$side*$dy)
                $delta=[Math]::Max([Math]::Abs([int]$a.R-$b.R),[Math]::Max([Math]::Abs([int]$a.G-$b.G),[Math]::Abs([int]$a.B-$b.B)))
                if (($side -eq 0 -and $delta -lt 28) -or ($side -ne 0 -and $delta -gt 16)) { $narrow=$false; break }
            }
            if ($narrow) { $hits++ }
        }
        $strongest=[Math]::Max($strongest,$hits)
    }
    return $strongest
}

function Wait-PhysicalPointer([int]$x,[int]$y) {
    $deadline=[DateTime]::UtcNow.AddSeconds(1)
    do {
        $state=[TableEdgePointer]::State()
        if ($state.Position.X -eq $x -and $state.Position.Y -eq $y) { return $state }
        Start-Sleep -Milliseconds 15
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "The physical pointer stopped at $($state.Position.X),$($state.Position.Y) instead of $x,$y."
}

function Send-TableDrag($at,[int]$dx,[int]$dy,$owner,$entry,$window,$app,[switch]$Cancel) {
    $endX=$at.x+$dx; $endY=$at.y+$dy
    if (-not [RhwpPhysicalProbeWindow]::CanHit($owner,$at.x,$at.y) -or -not [RhwpPhysicalProbeWindow]::CanHit($owner,$endX,$endY)) {
        throw 'The editor no longer owns the physical drag.'
    }
    Assert-RhwpForeground $app
    [TableEdgePointer]::Move($at.x,$at.y)
    $start=Wait-PhysicalPointer $at.x $at.y
    $entry.physicalStart=@($start.Position.X,$start.Position.Y)
    $before=Read-DesktopPatch ($endX-7) ($endY-7) 15 15
    try {
        [TableEdgePointer]::Button($true)
        try {
            for ($i=1; $i -le 8; $i++) {
                Start-Sleep -Milliseconds 35
                [TableEdgePointer]::Move(($at.x+[int]($dx*$i/8)),($at.y+[int]($dy*$i/8)))
            }
            $end=Wait-PhysicalPointer $endX $endY
            $entry.physicalEnd=@($end.Position.X,$end.Position.Y)
            $deadline=[DateTime]::UtcNow.AddSeconds(4)
            $measurement=$null
            do {
                $label=Find-RhwpId $window 'TableResizeMeasurement'
                if ($label -and !$label.Current.IsOffscreen) {
                    $measurement=$label.Current.Name
                    $prefix=if ($dx -ne 0) {'열 너비'} else {'행 높이'}
                    if ($measurement -match ('^'+$prefix+' ([0-9]+[.,][0-9]+) mm$')) {
                        $entry.displayedMillimeters=[double]::Parse(($matches[1] -replace ',','.'),[Globalization.CultureInfo]::InvariantCulture)
                        $entry.displayedMeasurement=$measurement
                    }
                }
                $during=Read-DesktopPatch ($endX-7) ($endY-7) 15 15
                try { $entry.guideSamples=Read-GuideContrast $before $during ($dx -ne 0) }
                finally { $during.Dispose() }
                if ($entry.guideSamples -ge 5 -and $entry.displayedMeasurement) { break }
                Start-Sleep -Milliseconds 50
            } while ([DateTime]::UtcNow -lt $deadline)
            if (!$entry.displayedMeasurement) { throw "No live absolute size for the held table edge ($measurement)." }
            if ($entry.guideSamples -lt 5) { throw 'No continuous guide at the released position.' }
            if ($Cancel) {
                Send-RhwpKeys $app @(0x1b)
                $null=Wait-RhwpState $app 'Escape removed the held drag guide and measurement' {param($w)
                    !(Find-RhwpId $w 'TableResizeMeasurement') -and !$w.Current.Name.Contains(' * ')
                }
            }
        } finally { [TableEdgePointer]::Button($false) }
    } finally { $before.Dispose() }
}
