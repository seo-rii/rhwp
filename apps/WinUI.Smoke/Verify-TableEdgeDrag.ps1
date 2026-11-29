[CmdletBinding()]
param([Parameter(Mandatory)][string]$AppPath,[Parameter(Mandatory)][string]$Fixture,
      [Parameter(Mandatory)][string]$Helpers,[Parameter(Mandatory)][string]$Evidence)
$ErrorActionPreference='Stop'
. $Helpers
. (Join-Path $PSScriptRoot 'PhysicalProbeForeground.ps1')
Add-Type -AssemblyName System.IO.Compression.FileSystem
. (Join-Path $PSScriptRoot 'TableEdgePointer.ps1')
$exe=(Resolve-Path -LiteralPath $AppPath).Path
$temp=Join-Path ([IO.Path]::GetTempPath()) ('rhwp-cell-edge-'+[guid]::NewGuid().ToString('N')+'.hwpx')
$receipt=[ordered]@{status='failed'; physicalDrags=@(); executableSha256=(Get-FileHash -LiteralPath $exe).Hash}
$app=$null
$dpi=[TableEdgePointer]::SetThreadDpiAwarenessContext([IntPtr](-4))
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
try {
    if ($dpi -eq [IntPtr]::Zero) {throw 'Physical pointer coordinates are unavailable.'}
    Copy-Item -LiteralPath (Resolve-Path $Fixture).Path -Destination $temp
    $baseline=@(Saved-Grid);$original=$baseline|ConvertTo-Json -Compress
    if ($baseline.Count -ne 12) {throw 'Use the visible 3 by 4 basic-table-01.hwpx fixture.'}
    $app=Start-RhwpProbe $exe $temp
    $win=Wait-RhwpState $app 'visible cell paragraphs' {param($w) (Text-Cell $w 0) -and (Text-Cell $w 1) -and (Text-Cell $w 4)}
    $state=$win.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
    if ($state.Current.CanMaximize) {
        $state.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
        $win=Wait-RhwpState $app 'maximized table document' {param($w)
            $w.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Current.WindowVisualState -eq
                [System.Windows.Automation.WindowVisualState]::Maximized -and (Text-Cell $w 0)
        }
    }
    $hwnd=[IntPtr]$win.Current.NativeWindowHandle
    $receipt.hwnd=$hwnd.ToInt64()
    $receipt.displayBounds=$win.Current.BoundingRectangle.ToString()
    Set-RhwpForeground $app $hwnd
    # Enter a cell before recording coordinates. The contextual toolbar can move
    # the page vertically as it opens, including while a button is held.
    $glyph=(Text-Cell $win 0).Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($glyph.Left+$glyph.Width/2),[int]($glyph.Top+$glyph.Height/2),$app.Id)
    $null=Wait-RhwpState $app 'active cell toolbar' {param($w)
        $bar=Find-RhwpId $w 'TableContextToolbar'
        $bar -and -not $bar.Current.IsOffscreen -and $bar.Current.BoundingRectangle.Height -gt 0
    }
    foreach ($column in @($true,$false)) {
        $win=Wait-RhwpState $app 'painted adjacent cell text' {param($w) (Text-Cell $w 0) -and (Text-Cell $w 1) -and (Text-Cell $w 4)}
        $a=(Text-Cell $win 0).Current.BoundingRectangle
        $b=(Text-Cell $win 1).Current.BoundingRectangle
        $c=(Text-Cell $win 4).Current.BoundingRectangle
        $entry=[ordered]@{axis=if($column){'column'}else{'row'};cell0=$a.ToString();cell1=$b.ToString();cell4=$c.ToString()}
        $receipt.physicalDrags+=$entry
        $start=Find-PaintedEdge $a $b $c $column $hwnd $entry
        # Enter from the clear interior so WinUI receives a real pointer transition.
        $interiorX=[int](($a.Left+$b.Left)/2)
        $interiorY=[int]($a.Top+$a.Height/2)
        if (-not [RhwpPhysicalProbeWindow]::CanHit($hwnd,$interiorX,$interiorY)) { throw 'The cell interior is covered.' }
        [TableEdgePointer]::Move($interiorX,$interiorY)
        Start-Sleep -Milliseconds 150
        $interior=[TableEdgePointer]::State()
        $entry.interiorCursor=[ordered]@{x=$interior.Position.X;y=$interior.Position.Y;flags=$interior.Flags;image=Get-CursorSignature $interior.Cursor}
        $entry.cursorVerified=Test-EdgeCursor $start $column $entry
        if ($entry.interiorCursor.image -ceq $entry.cursor.referenceImage) { throw 'The resize cursor also appeared away from a table edge.' }
        $dx=if($column){14}else{0};$dy=if($column){0}else{8}
        $entry.delta=@($dx,$dy)
        Send-TableDrag $start $dx $dy $hwnd $entry
        $null=Wait-RhwpState $app 'native drag modified the document' {param($w) $w.Current.Name.Contains('*')}
        Send-RhwpKeys $app @(0x11,0x53)
        $changed=@(Read-ActualGrid $original $false)
        $null=Wait-RhwpState $app 'native save acknowledged' {param($w) -not $w.Current.Name.Contains('*')}
        if ($changed.Count -ne $baseline.Count) { throw 'The drag changed the saved table topology.' }
        foreach ($cell in $changed) {
            $old=$baseline[$cell.row*4+$cell.column]
            if($column){
                if ($cell.height -ne $old.height -or ($cell.column -eq 0 -and $cell.width -le $old.width) -or
                    ($cell.column -eq 1 -and $cell.width -ge $old.width) -or ($cell.column -gt 1 -and $cell.width -ne $old.width)) {throw 'The physical column drag changed the wrong grid sizes.'}
            } elseif($cell.width -ne $old.width -or ($cell.row -eq 0 -and $cell.height -le $old.height) -or ($cell.row -ge 2 -and $cell.height -ne $old.height)) {throw 'The physical row drag changed the wrong grid sizes.'}
        }
        $entry.savedCell0=$changed[0]
        $entry.savedDimensions=$changed
        $entry.sha256=(Get-FileHash -LiteralPath $temp).Hash
        Send-RhwpKeys $app @(0x11,0x5a)
        $null=Wait-RhwpState $app 'undo changed the saved document' {param($w) $w.Current.Name.Contains('*')}
        Send-RhwpKeys $app @(0x11,0x53)
        $null=Read-ActualGrid $original $true
        $null=Wait-RhwpState $app 'restored document save acknowledged' {param($w) -not $w.Current.Name.Contains('*')}
        $entry.singleUndoRestoredSavedGrid=$true
    }
    foreach ($drag in $receipt.physicalDrags) {
        if (!$drag.cursorVerified) { throw "The physical $($drag.axis) drag saved and undid correctly but its on-screen resize cursor was not verified." }
        if ($drag.guideSamples -lt 5) { throw "The physical $($drag.axis) drag did not show a continuous guide under the held pointer." }
    }
    $receipt.status='passed'
} catch { $receipt.error=$_.Exception.Message; throw }
finally {
    if($app){$receipt.closedNormally=Stop-RhwpProbe $app}
    if($dpi -ne [IntPtr]::Zero){[void][TableEdgePointer]::SetThreadDpiAwarenessContext($dpi)}
    if(Test-Path -LiteralPath $temp){Remove-Item -LiteralPath $temp}
    Write-RhwpEvidence $Evidence $receipt
}
