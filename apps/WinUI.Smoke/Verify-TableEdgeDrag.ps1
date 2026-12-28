[CmdletBinding()]
param([Parameter(Mandatory)][string]$AppPath,[Parameter(Mandatory)][string]$Fixture,
      [Parameter(Mandatory)][string]$Helpers,[Parameter(Mandatory)][string]$Evidence)
$ErrorActionPreference='Stop'
. $Helpers
. (Join-Path $PSScriptRoot 'PhysicalProbeForeground.ps1')
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
. (Join-Path $PSScriptRoot 'TableEdgePointer.ps1')
$exe=(Resolve-Path -LiteralPath $AppPath).Path
$temp=Join-Path ([IO.Path]::GetTempPath()) ('rhwp-cell-edge-'+[guid]::NewGuid().ToString('N')+'.hwpx')
$receipt=[ordered]@{status='failed';stage='open table fixture';physicalDrags=@();executableSha256=(Get-FileHash -LiteralPath $exe).Hash}
$app=$null
$dpi=[TableEdgePointer]::SetThreadDpiAwarenessContext([IntPtr](-4))
function Saved-Grid {
    # A probe must share DELETE access so its read handle never blocks File.Replace.
    $share=[IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
    $file=[IO.File]::Open($temp,[IO.FileMode]::Open,[IO.FileAccess]::Read,$share)
    try {
        $archive=[IO.Compression.ZipArchive]::new($file,[IO.Compression.ZipArchiveMode]::Read,$true)
        try {
            $stream=$archive.GetEntry('Contents/section0.xml').Open()
            try {$xml=[xml]::new(); $xml.Load($stream)} finally {$stream.Dispose()}
            $table=$xml.SelectSingleNode('//*[local-name()="tbl"]')
            @($table.SelectNodes('./*[local-name()="tr"]/*[local-name()="tc"]') | ForEach-Object {
                $addr=$_.SelectSingleNode('./*[local-name()="cellAddr"]');$size=$_.SelectSingleNode('./*[local-name()="cellSz"]')
                [pscustomobject]@{row=[int]$addr.rowAddr;column=[int]$addr.colAddr;width=[int]$size.width;height=[int]$size.height}
            } | Sort-Object row,column)
        } finally {$archive.Dispose()}
    } finally {$file.Dispose()}
}
function Is-Dirty($window) {
    $window.Current.Name.Contains(' * ')
}
function Editor-Snapshot($window) {
    $undo=Find-RhwpId $window 'UndoButton'
    $save=Find-RhwpId $window 'SaveDocument'
    $status=Find-RhwpId $window 'DocumentStatus'
    $focus=[System.Windows.Automation.AutomationElement]::FocusedElement
    [ordered]@{title=$window.Current.Name;dirty=(Is-Dirty $window);notice=$status.Current.Name;
        saveEnabled=[bool]$save.Current.IsEnabled;undoEnabled=[bool]$undo.Current.IsEnabled;
        focus=$focus.Current.AutomationId;foreground=[RhwpAcceptanceInput]::GetForegroundWindow().ToInt64()}
}
function Invoke-ProbeCommand($window,[string]$id) {
    $button=Find-RhwpId $window $id
    if (!$button -or !$button.Current.IsEnabled -or $button.Current.ProcessId -ne $app.Id) {
        throw "The editor command $id is unavailable."
    }
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Save-ProbeGrid($entry,[string]$name,[string]$expected,[bool]$equal) {
    $receipt.stage="$($entry.axis) $name"
    $ready=Wait-RhwpState $app 'enabled save for edited table' {param($w)
        (Is-Dirty $w) -and (Find-RhwpId $w 'SaveDocument').Current.IsEnabled
    }
    $before=(Get-FileHash -LiteralPath $temp).Hash
    $entry[$name]=[ordered]@{beforeHash=$before;before=(Editor-Snapshot $ready)}
    Invoke-ProbeCommand $ready 'SaveDocument'
    $saved=Wait-RhwpState $app 'editor acknowledged save and cleared the change marker' {param($w)
        !(Is-Dirty $w) -and (Find-RhwpId $w 'DocumentStatus').Current.Name -like '저장했습니다.*'
    } 25
    $got=@(Saved-Grid)
    $after=(Get-FileHash -LiteralPath $temp).Hash
    $entry[$name].after=(Editor-Snapshot $saved)
    $entry[$name].afterHash=$after
    $entry[$name].grid=$got
    if ((($got|ConvertTo-Json -Compress) -ceq $expected) -ne $equal -or $after -ceq $before) {
        throw "The acknowledged $name did not publish the expected grid."
    }
    return $got
}
function Text-Cell($window,[int]$index) {
    $canvas=Find-RhwpId $window 'DocumentCanvas'
    if ($canvas) { Find-RhwpClass $canvas 'DocumentParagraph' | Where-Object {
        $_.Current.AutomationId -match ":t[0-9]+:c${index}:p0$" -and -not $_.Current.IsOffscreen -and $_.Current.Name
    } | Select-Object -First 1 }
}
function Cell-Point($window,[int]$index) {
    $peer=Text-Cell $window $index
    if (!$peer) { throw "The paragraph for cell $index is not on screen." }
    $b=$peer.Current.BoundingRectangle
    @{x=[int]($b.Left+$b.Width/2);y=[int]($b.Top+$b.Height/2)}
}
function Count-ChangedCellPixels($before,$after) {
    $changed=0
    for ($y=0;$y -lt $before.Height;$y++) {
        for ($x=0;$x -lt $before.Width;$x++) {
            $a=$before.GetPixel($x,$y);$b=$after.GetPixel($x,$y)
            if ([Math]::Abs([int]$a.R-$b.R) -ge 20 -or [Math]::Abs([int]$a.G-$b.G) -ge 20 -or
                [Math]::Abs([int]$a.B-$b.B) -ge 20) { $changed++ }
        }
    }
    $changed
}
function Assert-DiagonalCellSelection($owner) {
    $receipt.stage='physical Ctrl+click diagonal cell selection'
    # The top-left 2x2 of the original 3x4 table. Compare each paper patch
    # with its own unselected state, including the two intervening neighbours.
    $indices=@(0,1,4,5)
    $baseline=@{}
    $paperOffset=@{}
    $steps=@(
        @{click=0;selected=@(0)}, @{click=5;selected=@(0,5)},
        @{click=0;selected=@(5)}, @{click=5;selected=@()}
    )
    $receipt.diagonalCellSelection=@()
    $receipt.diagonalPaperPoints=[ordered]@{}
    try {
        $win=Wait-RhwpState $app 'visible two-by-two cell block in the active table' {param($w)
            (Text-Cell $w 0) -and (Text-Cell $w 1) -and (Text-Cell $w 4) -and (Text-Cell $w 5)
        }
        $before=Editor-Snapshot $win
        foreach ($index in $indices) {
            $p=Cell-Point $win $index
            if (![RhwpPhysicalProbeWindow]::CanHit($owner,$p.x,$p.y)) { throw "Cell $index is covered." }
            # Click the glyph, but inspect the paper between its right side and
            # the cell's painted border. The caret moves when the last cell is
            # released and can change the glyph patch even after deselection.
            $glyph=(Text-Cell $win $index).Current.BoundingRectangle
            $right=(Text-Cell $win ($index+1)).Current.BoundingRectangle
            $below=(Text-Cell $win ($index+4)).Current.BoundingRectangle
            $edge=Find-PaintedEdge $glyph $right $below $true $owner @{}
            if ($edge.x-$glyph.Right -lt 14) { throw "No clear paper to the right of cell $index text." }
            $paperOffset[$index]=[int](($glyph.Right+$edge.x)/2)-$p.x
            $receipt.diagonalPaperPoints[[string]$index]=@{x=$p.x+$paperOffset[$index];y=$p.y;border=$edge.x}
            $baseline[$index]=Read-DesktopPatch ($p.x+$paperOffset[$index]-4) ($p.y-3) 9 7
        }
        foreach ($step in $steps) {
            $p=Cell-Point $win $step.click
            $e=[ordered]@{clicked=$step.click;point=$p;selected=$step.selected}
            $receipt.diagonalCellSelection+=$e
            Assert-RhwpForeground $app
            if (![RhwpPhysicalProbeWindow]::CanHit($owner,$p.x,$p.y)) { throw "Cell $($step.click) is covered." }
            [TableEdgePointer]::Control($true)
            try {
                [RhwpAcceptanceInput]::Click($p.x,$p.y,$app.Id)
                # Keep Ctrl held until the editor actually handles PointerPressed.
                $win=Wait-RhwpState $app 'Ctrl+click updated the native cell selection' {param($w)
                    $status=(Find-RhwpId $w 'DocumentStatus').Current.Name
                    if ($step.selected.Count) { return $status -ceq "셀 $($step.selected.Count)개 선택됨" }
                    (Test-RhwpFocus $app 'DirectEditorInput') -and $status -notmatch '^셀 [0-9]+개 선택됨$'
                }
            } finally { [TableEdgePointer]::Control($false) }
            $e.notice=(Find-RhwpId $win 'DocumentStatus').Current.Name
            $win=Wait-RhwpState $app 'only the expected cells have a painted selection' {param($w)
                $paintMatches=$true
                $e.changedPixels=[ordered]@{}
                foreach ($index in $indices) {
                    $p=Cell-Point $w $index
                    $patch=Read-DesktopPatch ($p.x+$paperOffset[$index]-4) ($p.y-3) 9 7
                    try { $count=Count-ChangedCellPixels $baseline[$index] $patch }
                    finally { $patch.Dispose() }
                    $e.changedPixels[[string]$index]=$count
                    if ($index -in $step.selected) { if ($count -lt 40) { $paintMatches=$false } }
                    elseif ($count -ne 0) { $paintMatches=$false }
                }
                $paintMatches
            }
        }
        $after=Editor-Snapshot $win
        if ($after.dirty -or $after.undoEnabled -ne $before.undoEnabled) { throw 'Ctrl+click changed document history.' }
    } finally { foreach ($bitmap in $baseline.Values) { $bitmap.Dispose() } }
}
function Assert-NeutralEdge($edge,[bool]$undoBefore,[string]$name,$moves) {
    $receipt.stage=$name
    $before=(Get-FileHash -LiteralPath $temp).Hash
    [TableEdgePointer]::Move($edge.x,$edge.y)
    [TableEdgePointer]::Button($true)
    try {
        foreach ($move in $moves) {
            Start-Sleep -Milliseconds 90
            [TableEdgePointer]::Move(($edge.x+$move.dx),($edge.y+$move.dy))
        }
        if ($moves.Count) { Start-Sleep -Milliseconds 100 }
    } finally { [TableEdgePointer]::Button($false) }
    # Separate consecutive presses so they cannot be routed as a double click.
    Start-Sleep -Milliseconds ([int][TableEdgePointer]::GetDoubleClickTime()+75)
    $root=Wait-RhwpState $app 'idle after a neutral table gesture' {param($w)
        (Find-RhwpId $w 'SaveDocument').Current.IsEnabled -and !(Find-RhwpId $w 'TableResizeMeasurement')
    }
    $actual=Editor-Snapshot $root
    $after=(Get-FileHash -LiteralPath $temp).Hash
    $receipt.neutralGestures+=@([ordered]@{gesture=$name;beforeHash=$before;afterHash=$after;editor=$actual})
    if ($actual.undoEnabled -ne $undoBefore -or $actual.dirty -or $after -cne $before) {
        throw "Neutral $name gesture changed the file, dirty state, or undo history."
    }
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
    $receipt.originalGrid=$baseline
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
    Assert-DiagonalCellSelection $hwnd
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
        if (!(Test-SystemCursor $start $id $entry 'cursor')) { throw 'The painted edge did not show its resize cursor.' }
        $entry.cursorVerified=$true
        $dx=if($column){14}else{0};$dy=if($column){0}else{8}
        $entry.delta=@($dx,$dy)
        $undo=Find-RhwpId $win 'UndoButton'
        if (!$undo) { throw 'Cannot inspect the real undo command before the drag.' }
        $available=$undo.Current.IsEnabled
        $axis=$entry.axis
        $jitter=if ($column) { @{dx=1;dy=0} } else { @{dx=0;dy=1} }
        $parallel=if ($column) { @{dx=0;dy=9} } else { @{dx=9;dy=0} }
        $outward=if ($column) { @{dx=12;dy=0} } else { @{dx=0;dy=12} }
        Assert-NeutralEdge $start $available "$axis click" @()
        Assert-NeutralEdge $start $available "$axis subthreshold-jitter" @($jitter)
        Assert-NeutralEdge $start $available "$axis parallel-to-edge" @($parallel)
        Assert-NeutralEdge $start $available "$axis back-to-start" @($outward,@{dx=0;dy=0})
        [TableEdgePointer]::Move($start.x,$start.y)
        if ($column) {
            $receipt.stage='Escape with a live resize'
            $cancel=[ordered]@{beforeHash=(Get-FileHash -LiteralPath $temp).Hash}
            $entry.cancelledPreview=$cancel
            Send-TableDrag $start $dx $dy $hwnd $cancel $win $app -Cancel
            $null=Wait-RhwpState $app 'Escape dismissed the drag with no edit' {param($w)
                !(Find-RhwpId $w 'TableResizeMeasurement') -and !$w.Current.Name.Contains('*')}
            if (!(Test-SystemCursor $start $id $entry 'cursorAfterEscape')) { throw 'Escape did not restore edge hover.' }
            $cancel.afterHash=(Get-FileHash -LiteralPath $temp).Hash
            $cancel.editor=Editor-Snapshot ([System.Windows.Automation.AutomationElement]::FromHandle($hwnd))
            if ($cancel.afterHash -cne $cancel.beforeHash -or $cancel.editor.undoEnabled -ne $available) {
                throw 'Escape changed the document or undo history.'
            }
        }
        $receipt.stage="$axis physical resize"
        Send-TableDrag $start $dx $dy $hwnd $entry $win $app
        $entry.released=Editor-Snapshot (Wait-RhwpState $app 'native drag modified the document with the correct dimension' {param($w)
            (Is-Dirty $w) -and (Find-RhwpId $w 'UndoButton').Current.IsEnabled -and
            (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq $(if($column){'열 너비를 조절했습니다.'}else{'행 높이를 조절했습니다.'})
        })
        $changed=@(Save-ProbeGrid $entry 'save resized table' $original $false)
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
        $receipt.stage="$axis undo"
        $ready=Wait-RhwpState $app 'saved drag has one available undo' {param($w)
            !(Is-Dirty $w) -and (Find-RhwpId $w 'UndoButton').Current.IsEnabled
        }
        Invoke-ProbeCommand $ready 'UndoButton'
        $null=Save-ProbeGrid $entry 'save after one undo' $original $true
        $entry.singleUndoRestoredSavedGrid=$true
    }
    foreach ($drag in $receipt.physicalDrags) {
        if (!$drag.cursorVerified) { throw "The physical $($drag.axis) drag saved and undid correctly but its on-screen resize cursor was not verified." }
        if ($drag.guideSamples -lt 5) { throw "The physical $($drag.axis) drag did not show a continuous guide under the held pointer." }
    }
    $receipt.stage='cell block right-click'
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
    $receipt.stage='whole-table right-click'
    [RhwpAcceptanceInput]::RightClick($inside.x,$inside.y,$app.Id)
    $win=Wait-RhwpState $app 'select whole table menu' {param($w) Find-RhwpId $w 'ContextSelectTableObject'}
    (Find-RhwpId $win 'ContextSelectTableObject').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $win=Wait-RhwpState $app 'whole table selected' {param($w) (Find-RhwpId $w 'DocumentStatus').Current.Name -like '표 전체 선택됨*' }
    $selection=(Find-RhwpId $win 'DocumentStatus').Current.Name
    [RhwpAcceptanceInput]::RightClick($inside.x,$inside.y,$app.Id)
    $win=Wait-RhwpState $app 'retained whole table menu' {param($w)
        (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq $selection -and
        (Find-RhwpId $w 'ContextTableObjectProperties').Current.IsEnabled -and
        (Find-RhwpId $w 'ContextCut').Current.IsEnabled -and (Find-RhwpId $w 'ContextCopy').Current.IsEnabled -and
        !(Find-RhwpId $w 'ContextSelectAll') }
    $receipt.rightClickWholeTable=(Find-RhwpId $win 'DocumentStatus').Current.Name
    $receipt.stage='open whole-table properties from the context menu'
    Invoke-ProbeCommand $win 'ContextTableObjectProperties'
    $win=Wait-RhwpState $app 'table properties opened from the selection' {param($w)
        (Find-RhwpId $w 'TableObjectRepeatHeader') -and (Find-RhwpId $w 'PropertyClose').Current.IsEnabled }
    $receipt.wholeTablePropertiesField=(Find-RhwpId $win 'TableObjectRepeatHeader').Current.AutomationId
    Invoke-ProbeCommand $win 'PropertyClose'
    $win=Wait-RhwpState $app 'table properties closed without editing' {param($w)
        !(Find-RhwpId $w 'TableObjectRepeatHeader') -and !(Is-Dirty $w) }
    $status=Find-RhwpId $win 'DocumentStatus'
    $r=$status.Current.BoundingRectangle
    $outside=@{x=[int]($r.Left+$r.Width/2);y=[int]($r.Top+$r.Height/2)}
    if ($r.IsEmpty -or ![RhwpPhysicalProbeWindow]::CanHit($hwnd,$outside.x,$outside.y) -or
        !(Test-SystemCursor $outside 32512 $receipt 'outsideCursor')) { throw 'The window did not restore its arrow outside the document.' }
    $receipt.status='passed'
} catch {
    $receipt.error=$_.Exception.Message
    if ($app -and $hwnd) {
        try {
            $receipt.failedEditor=Editor-Snapshot ([System.Windows.Automation.AutomationElement]::FromHandle($hwnd))
            $receipt.failedSavedGrid=@(Saved-Grid)
        } catch { $receipt.diagnosticError=$_.Exception.Message }
    }
    throw
}
finally {
    if($app){$receipt.closedNormally=Stop-RhwpProbe $app}
    if($dpi -ne [IntPtr]::Zero){[void][TableEdgePointer]::SetThreadDpiAwarenessContext($dpi)}
    if(Test-Path -LiteralPath $temp){Remove-Item -LiteralPath $temp}
    Write-RhwpEvidence $Evidence $receipt
}
