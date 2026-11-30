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
function Assert-NeutralEdge($root,$edge,$undoBefore,[string]$name,$moves) {
    $before=(Get-FileHash -LiteralPath $temp).Hash
    [TableEdgePointer]::Move($edge.x,$edge.y)
    [TableEdgePointer]::Button($true)
    try {
        foreach ($move in $moves) {
            Start-Sleep -Milliseconds 65
            [TableEdgePointer]::Move(($edge.x+$move.dx),($edge.y+$move.dy))
        }
    } finally { [TableEdgePointer]::Button($false) }
    # Wait for input/interactive work to drain before checking both history and the saved document.
    Start-Sleep -Milliseconds ([int][TableEdgePointer]::GetDoubleClickTime()+75)
    $undo=Find-RhwpId $root 'UndoButton'
    if (!$undo -or $undo.Current.IsEnabled -ne $undoBefore -or $root.Current.Name.Contains('*') -or
        (Get-FileHash -LiteralPath $temp).Hash -cne $before) { throw "Neutral $name gesture changed the file, dirty state, or undo history." }
    $receipt.neutralGestures+=@([ordered]@{gesture=$name;sha256=$before;undo=$undo.Current.IsEnabled;dirty=$false})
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
    $receipt.neutralGestures=@()
    foreach ($column in @($true,$false)) {
        $win=Wait-RhwpState $app 'painted adjacent cell text' {param($w) (Text-Cell $w 0) -and (Text-Cell $w 1) -and (Text-Cell $w 4)}
        $a=(Text-Cell $win 0).Current.BoundingRectangle
        $b=(Text-Cell $win 1).Current.BoundingRectangle
        $c=(Text-Cell $win 4).Current.BoundingRectangle
        $entry=[ordered]@{axis=if($column){'column'}else{'row'};cell0=$a.ToString();cell1=$b.ToString();cell4=$c.ToString()}
        $receipt.physicalDrags+=$entry
        $start=Find-PaintedEdge $a $b $c $column $hwnd $entry
        # Enter from the clear interior so WinUI receives a real pointer transition.
        $inside=@{x=[int]($a.Left+$a.Width/2);y=[int]($a.Top+$a.Height/2)}
        if (-not [RhwpPhysicalProbeWindow]::CanHit($hwnd,$inside.x,$inside.y)) { throw 'The cell text is covered.' }
        if (!(Test-SystemCursor $inside 32513 $entry 'interiorCursor')) { throw 'Editable cell text did not show the system I-beam.' }
        $id=if ($column) {32644} else {32645}
        $entry.cursorVerified=Test-SystemCursor $start $id $entry 'cursor'
        $dx=if($column){14}else{0};$dy=if($column){0}else{8}
        $entry.delta=@($dx,$dy)
        $undo=Find-RhwpId $win 'UndoButton'
        if (!$undo) { throw 'Cannot inspect the real undo command before the drag.' }
        $available=$undo.Current.IsEnabled
        $axis=$entry.axis
        $jitter=if ($column) { @{dx=1;dy=0} } else { @{dx=0;dy=1} }
        $parallel=if ($column) { @{dx=0;dy=9} } else { @{dx=9;dy=0} }
        $outward=if ($column) { @{dx=12;dy=0} } else { @{dx=0;dy=12} }
        Assert-NeutralEdge $win $start $available "$axis click" @()
        Assert-NeutralEdge $win $start $available "$axis subthreshold-jitter" @($jitter)
        Assert-NeutralEdge $win $start $available "$axis parallel-to-edge" @($parallel)
        Assert-NeutralEdge $win $start $available "$axis back-to-start" @($outward,@{dx=0;dy=0})
        [TableEdgePointer]::Move($start.x,$start.y)
        if ($column) {
            $cancel=[ordered]@{}
            Send-TableDrag $start $dx $dy $hwnd $cancel $win $app -Cancel
            $null=Wait-RhwpState $app 'Escape dismissed the drag with no edit' {param($w)
                !(Find-RhwpId $w 'TableResizeMeasurement') -and !$w.Current.Name.Contains('*')}
            if (!(Test-SystemCursor $start $id $entry 'cursorAfterEscape')) { throw 'Escape did not restore edge hover.' }
            $entry.cancelledPreview=$cancel
        }
        Send-TableDrag $start $dx $dy $hwnd $entry $win $app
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
        # Either cell adjoining an inner edge can own its hit. Its live final
        # dimension must match a touched cell saved by this exact single drag.
        $relevant=if ($column) { @($changed[0].width,$changed[1].width) } else { @($changed[0].height,$changed[4].height) }
        if (!(@($relevant | Where-Object { [Math]::Abs($_*25.4/7200-$entry.displayedMillimeters) -le 0.051 }).Count)) {
            throw "The displayed size $($entry.displayedMeasurement) disagrees with the saved cells ($relevant)."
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
    # Cell blocks and whole objects keep their original scope even above nested text.
    $cell=(Text-Cell $win 0).Current.BoundingRectangle
    $inside=@{x=[int]($cell.Left+$cell.Width/2);y=[int]($cell.Top+$cell.Height/2)}
    [RhwpAcceptanceInput]::Click($inside.x,$inside.y,$app.Id)
    $null=Wait-RhwpState $app 'cell input focused' { Test-RhwpFocus $app 'DirectEditorInput' }
    Send-RhwpKeys $app @(0x74)
    Send-RhwpKeys $app @(0x10,0x27)
    $win=Wait-RhwpState $app 'two cells selected before context menu' {param($w)
        (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq '셀 2개 선택됨' }
    $cell=(Text-Cell $win 0).Current.BoundingRectangle
    $inside=@{x=[int]($cell.Left+$cell.Width/2);y=[int]($cell.Top+$cell.Height/2)}
    [RhwpAcceptanceInput]::RightClick($inside.x,$inside.y,$app.Id)
    $win=Wait-RhwpState $app 'two-cell format menu' {param($w)
        (Find-RhwpId $w 'ContextCellAppearance') -and (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq '셀 2개 선택됨' }
    $receipt.rightClickCellBlock=(Find-RhwpId $win 'DocumentStatus').Current.Name
    Send-RhwpKeys $app @(0x1b)
    $null=Wait-RhwpState $app 'cell menu closed' {param($w) !(Find-RhwpId $w 'ContextCellAppearance')}
    [RhwpAcceptanceInput]::Click($inside.x,$inside.y,$app.Id)
    $null=Wait-RhwpState $app 'returned to cell text' { Test-RhwpFocus $app 'DirectEditorInput' }
    [RhwpAcceptanceInput]::RightClick($inside.x,$inside.y,$app.Id)
    $win=Wait-RhwpState $app 'select whole table menu' {param($w) Find-RhwpId $w 'ContextSelectTableObject'}
    (Find-RhwpId $win 'ContextSelectTableObject').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $win=Wait-RhwpState $app 'whole table selected' {param($w) (Find-RhwpId $w 'DocumentStatus').Current.Name -like '표 전체 선택됨*' }
    [RhwpAcceptanceInput]::RightClick($inside.x,$inside.y,$app.Id)
    $win=Wait-RhwpState $app 'retained whole table menu' {param($w)
        (Find-RhwpId $w 'ContextTableObjectProperties') -and
        (Find-RhwpId $w 'DocumentStatus').Current.Name -like '표 전체 선택됨*' -and !(Find-RhwpId $w 'ContextCopy') }
    $receipt.rightClickWholeTable=(Find-RhwpId $win 'DocumentStatus').Current.Name
    Send-RhwpKeys $app @(0x1b)
    $null=Wait-RhwpState $app 'object menu closed' {param($w) !(Find-RhwpId $w 'ContextTableObjectProperties')}
    $status=Find-RhwpId $win 'DocumentStatus'
    $r=$status.Current.BoundingRectangle
    $outside=@{x=[int]($r.Left+$r.Width/2);y=[int]($r.Top+$r.Height/2)}
    if ($r.IsEmpty -or ![RhwpPhysicalProbeWindow]::CanHit($hwnd,$outside.x,$outside.y) -or
        !(Test-SystemCursor $outside 32512 $receipt 'outsideCursor')) { throw 'The window did not restore its arrow outside the document.' }
    $receipt.status='passed'
} catch { $receipt.error=$_.Exception.Message; throw }
finally {
    if($app){$receipt.closedNormally=Stop-RhwpProbe $app}
    if($dpi -ne [IntPtr]::Zero){[void][TableEdgePointer]::SetThreadDpiAwarenessContext($dpi)}
    if(Test-Path -LiteralPath $temp){Remove-Item -LiteralPath $temp}
    Write-RhwpEvidence $Evidence $receipt
}
