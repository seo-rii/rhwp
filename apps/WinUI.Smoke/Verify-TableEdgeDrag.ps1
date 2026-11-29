[CmdletBinding()]
param([Parameter(Mandatory)][string]$AppPath,[Parameter(Mandatory)][string]$Fixture,
      [Parameter(Mandatory)][string]$Helpers,[Parameter(Mandatory)][string]$Evidence)
$ErrorActionPreference='Stop'
. $Helpers
. (Join-Path $PSScriptRoot 'PhysicalProbeForeground.ps1')
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class TableDragCursor {
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X,Y; }
    [StructLayout(LayoutKind.Sequential)] private struct CursorInfo { public int Size,Flags; public IntPtr Cursor; public Point Position; }
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll",EntryPoint="LoadCursorW")] private static extern IntPtr LoadCursor(IntPtr instance, IntPtr id);
    public static bool Resizing(bool column) {
        var info=new CursorInfo {Size=Marshal.SizeOf(typeof(CursorInfo))};
        return GetCursorInfo(ref info) && (info.Flags&1)!=0 && info.Cursor==LoadCursor(IntPtr.Zero,new IntPtr(column?32644:32645));
    }
}
'@
$exe=(Resolve-Path -LiteralPath $AppPath).Path
$temp=Join-Path ([IO.Path]::GetTempPath()) ('rhwp-cell-edge-'+[guid]::NewGuid().ToString('N')+'.hwpx')
$receipt=[ordered]@{status='failed'; physicalDrags=@(); executableSha256=(Get-FileHash -LiteralPath $exe).Hash}
$app=$null
$dpi=[TableDragCursor]::SetThreadDpiAwarenessContext([IntPtr](-4))
function Saved-Grid {
    $archive=[IO.Compression.ZipFile]::OpenRead($temp)
    try {
        $stream=$archive.GetEntry('Contents/section0.xml').Open()
        try {$xml=[xml]::new(); $xml.Load($stream)} finally {$stream.Dispose()}
        $table=$xml.SelectSingleNode('//*[local-name()="tbl"]')
        @($table.SelectNodes('./*[local-name()="tr"]/*[local-name()="tc"]') | ForEach-Object {
            $addr=$_.SelectSingleNode('./*[local-name()="cellAddr"]');$size=$_.SelectSingleNode('./*[local-name()="cellSz"]')
            [pscustomobject]@{row=[int]$addr.rowAddr;column=[int]$addr.colAddr;width=[int]$size.width;height=[int]$size.height}
        })
    } finally {$archive.Dispose()}
}
function Read-ActualGrid($expected,[bool]$equal) {
    $deadline=[DateTime]::UtcNow.AddSeconds(15)
    do {
        try {$got=@(Saved-Grid);if ((($got|ConvertTo-Json -Compress) -ceq $expected) -eq $equal) {return $got}} catch [IO.IOException] {}
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'The HWPX saved by the running editor did not contain the expected grid.'
}
function Text-Cell($window,[int]$index) {
    $canvas=Find-RhwpId $window 'DocumentCanvas'
    if ($canvas) { Find-RhwpClass $canvas 'DocumentParagraph' | Where-Object {
        $_.Current.AutomationId -match ":t[0-9]+:c${index}:p0$" -and -not $_.Current.IsOffscreen -and $_.Current.Name
    } | Select-Object -First 1 }
}
function Find-ResizeCursor($a,$b,[bool]$column) {
    $x=[int]($a.Left+$a.Width/2); $y=[int]($a.Top+$a.Height/2)
    $start=if($column){$x}else{$y}
    $end=if($column){[int]($b.Left+$b.Width/2)}else{[int]($b.Top+$b.Height/2)}
    for($coord=$start;$coord -lt $end;$coord+=3) {
        if($column){$x=$coord}else{$y=$coord}
        if (-not [RhwpPhysicalProbeWindow]::CanHit($hwnd,$x,$y)) {continue}
        if (-not [TableDragCursor]::SetCursorPos($x,$y)) {throw 'Cannot position the physical pointer.'}
        Start-Sleep -Milliseconds 65
        if ([TableDragCursor]::Resizing($column)) {
            Start-Sleep -Milliseconds 90
            if ([TableDragCursor]::Resizing($column)) {return @{x=$x;y=$y}}
        }
    }
    throw "No native resize cursor between the document cell centers ($start, $end)."
}
try {
    if ($dpi -eq [IntPtr]::Zero) {throw 'Physical pointer coordinates are unavailable.'}
    Copy-Item -LiteralPath (Resolve-Path $Fixture).Path -Destination $temp
    $baseline=@(Saved-Grid);$original=$baseline|ConvertTo-Json -Compress
    if ($baseline.Count -ne 12) {throw 'Use the visible 3 by 4 basic-table-01.hwpx fixture.'}
    $app=Start-RhwpProbe $exe $temp
    $win=Wait-RhwpState $app 'visible cell paragraphs' {param($w) (Text-Cell $w 0) -and (Text-Cell $w 1) -and (Text-Cell $w 4)}
    $hwnd=[IntPtr]$win.Current.NativeWindowHandle
    Set-RhwpForeground $app $hwnd
    foreach ($column in @($true,$false)) {
        $neighbor=if($column){1}else{4}
        $win=Wait-RhwpState $app 'painted adjacent cell text' {param($w) (Text-Cell $w 0) -and (Text-Cell $w $neighbor)}
        $start=Find-ResizeCursor (Text-Cell $win 0).Current.BoundingRectangle (Text-Cell $win $neighbor).Current.BoundingRectangle $column
        $dx=if($column){14}else{0};$dy=if($column){0}else{8}
        [RhwpAcceptanceInput]::Drag($start.x,$start.y,$app.Id,$dx,$dy)
        $null=Wait-RhwpState $app 'native drag modified the document' {param($w) $w.Current.Name.Contains('*')}
        Send-RhwpKeys $app @(0x11,0x53)
        $changed=@(Read-ActualGrid $original $false)
        $null=Wait-RhwpState $app 'native save acknowledged' {param($w) -not $w.Current.Name.Contains('*')}
        foreach ($cell in $changed) {
            $old=$baseline[$cell.row*4+$cell.column]
            if($column){
                if ($cell.height -ne $old.height -or ($cell.column -eq 0 -and $cell.width -le $old.width) -or
                    ($cell.column -eq 1 -and $cell.width -ge $old.width) -or ($cell.column -gt 1 -and $cell.width -ne $old.width)) {throw 'The physical column drag changed the wrong grid sizes.'}
            } elseif($cell.width -ne $old.width -or ($cell.row -eq 0 -and $cell.height -le $old.height) -or ($cell.row -ge 2 -and $cell.height -ne $old.height)) {throw 'The physical row drag changed the wrong grid sizes.'}
        }
        $entry=[ordered]@{axis=if($column){'column'}else{'row'};pointer=$start;delta=@($dx,$dy);savedCell0=$changed[0];sha256=(Get-FileHash -LiteralPath $temp).Hash}
        $receipt.physicalDrags+=$entry
        Send-RhwpKeys $app @(0x11,0x5a)
        $null=Wait-RhwpState $app 'undo changed the saved document' {param($w) $w.Current.Name.Contains('*')}
        Send-RhwpKeys $app @(0x11,0x53)
        $null=Read-ActualGrid $original $true
        $null=Wait-RhwpState $app 'restored document save acknowledged' {param($w) -not $w.Current.Name.Contains('*')}
        $entry.singleUndoRestoredSavedGrid=$true
    }
    $receipt.status='passed'
} catch { $receipt.error=$_.Exception.Message; throw }
finally {
    if($app){$receipt.closedNormally=Stop-RhwpProbe $app}
    if($dpi -ne [IntPtr]::Zero){[void][TableDragCursor]::SetThreadDpiAwarenessContext($dpi)}
    if(Test-Path -LiteralPath $temp){Remove-Item -LiteralPath $temp}
    Write-RhwpEvidence $Evidence $receipt
}
