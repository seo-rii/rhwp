[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppPath,
    [Parameter(Mandatory)][string]$Fixture,
    [Parameter(Mandatory)][string]$Anchor,
    [Parameter(Mandatory)][string]$Evidence,
    [Parameter(Mandatory)][string]$ProbeTools,
    [Parameter(Mandatory)][string]$SmokeRoot
)
$ErrorActionPreference='Stop'
. (Join-Path $ProbeTools 'NativeGuiProbe.Helpers.ps1')
. (Join-Path $SmokeRoot 'PhysicalProbeForeground.ps1')
Add-Type -Path (Join-Path $ProbeTools 'NativeKeyPaintSampler.cs')
$ae=[System.Windows.Automation.AutomationElement]
$desc=[System.Windows.Automation.TreeScope]::Descendants
$clock=[Diagnostics.Stopwatch]::StartNew()
$exe=(Resolve-Path -LiteralPath $AppPath).Path
$fixturePath=(Resolve-Path -LiteralPath $Fixture).Path
$anchorPath=(Resolve-Path -LiteralPath $Anchor).Path
$name=[IO.Path]::GetFileName($fixturePath)
$anchorName=[IO.Path]::GetFileName($anchorPath)
$anchorText='안녕 Hello 123'
$reportText='HIV 노출 전 예방요법(PrEP) 수요자 타당도 검증 및 질병부담 연구'
$result=[ordered]@{
    status='failed'; executableSha256=(Get-FileHash -LiteralPath $exe).Hash
    fixture=$name; fixtureSha256=(Get-FileHash -LiteralPath $fixturePath).Hash
    anchor=$anchorName; editsPerReport=8; idleAfterCloseMs=2000; cycles=@()
}
$temp=Join-Path ([IO.Path]::GetTempPath()) ('rhwp-report-memory-'+[guid]::NewGuid().ToString('N'))
$report=Join-Path $temp $name
$app=$null
$dpi=[IntPtr]::Zero

function Find-Visible($root,$property,$value) {
    if (-not $root) { return }
    $condition=[System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($property,$value),
        [System.Windows.Automation.PropertyCondition]::new($ae::IsOffscreenProperty,$false))
    return $root.FindFirst($desc,$condition)
}

function Find-Text($win,[string]$text) {
    $canvas=Find-Visible $win ($ae::AutomationIdProperty) 'DocumentCanvas'
    return Find-Visible $canvas ($ae::NameProperty) $text
}

function Wait-Anchor([switch]$AfterUndo) {
    return Wait-RhwpState $app 'only the intact companion tab is active' {
        param($win)
        $title=$app.MainWindowTitle
        if (-not $title.StartsWith($anchorName+' —') -and
            -not ($AfterUndo -and $title.StartsWith($anchorName+' * —'))) { return $false }
        $tabs=Find-Visible $win ($ae::AutomationIdProperty) 'DocumentTabs'
        if (-not $tabs) { return $false }
        $items=$tabs.FindAll($desc,[System.Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty,'DocumentTab'))
        $items.Count -eq 1 -and (Find-Text $win $anchorText)
    } 45
}

function Measure-Editor {
    $app.Refresh()
    if ($app.HasExited -or $app.WorkingSet64 -le 0 -or $app.PrivateMemorySize64 -le 0) {
        throw 'Cannot read the live editor process memory counters.'
    }
    return [ordered]@{elapsedMs=$clock.ElapsedMilliseconds; workingSetBytes=$app.WorkingSet64
        privateBytes=$app.PrivateMemorySize64; peakWorkingSetBytes=$app.PeakWorkingSet64}
}

function Measure-PaintedText($paragraph) {
    $box=$paragraph.Current.BoundingRectangle
    $width=[int][Math]::Min(340,[Math]::Floor($box.Width)-2)
    $height=[int][Math]::Min(48,[Math]::Floor($box.Height)-2)
    if ($width -lt 8 -or $height -lt 4) { throw 'The report heading has no visible text bounds.' }
    $sampler=[NativeKeyPaintSampler]::new($app.MainWindowHandle,[uint32]$app.Id,$width,$height)
    try {
        $end=[DateTime]::UtcNow.AddSeconds(8)
        do {
            $pixels=$sampler.ReadPixels([int][Math]::Ceiling($box.Left),[int][Math]::Ceiling($box.Top))
            $ink=[NativeKeyPaintSampler]::CompareInk($null,$pixels,$width)
            if ($ink.AddedPixels -ge 20 -and $ink.AdjacentColumns -ge 3) { return $ink.AddedPixels }
            Start-Sleep -Milliseconds 60
        } while ([DateTime]::UtcNow -lt $end)
        throw 'The first-page heading had accessibility bounds but no visible text ink.'
    } finally { $sampler.Dispose() }
}

function Paragraph-Address([string]$automationId) {
    if ($automationId -cmatch '^paragraph:r[0-9]+:(s[0-9]+:p[0-9]+)$') { return $Matches[1] }
    throw "Unexpected automation identity for a body paragraph: $automationId"
}

function Edit-Paragraph($win,[string]$text,[string]$digits,$record) {
    $paragraph=Find-Text $win $text
    if (-not $paragraph) { throw 'The expected editable paragraph is not visible.' }
    $id=$paragraph.Current.AutomationId
    $address=Paragraph-Address $id
    $box=$paragraph.Current.BoundingRectangle
    $x=[int]($box.Left+[Math]::Min(8,$box.Width/2))
    $y=[int]($box.Top+[Math]::Min(10,$box.Height/2))
    $record.edit=[ordered]@{address=$address; originalId=$id; click=@($x,$y); confirmed=''; finalId=$null}
    [RhwpAcceptanceInput]::Click($x,$y,$app.Id)
    $null=Wait-RhwpState $app 'physical keyboard focus in the document' { Test-RhwpFocus $app 'DirectEditorInput' }
    Send-RhwpKeys $app @(0x24)  # Home puts the caret at the beginning of the first visual line.
    $prefix=''
    foreach ($digit in $digits.ToCharArray()) {
        $prefix+=$digit
        Send-RhwpKeys $app @([uint16]$digit)
        $expected=$prefix+$text
        $null=Wait-RhwpState $app "typed prefix '$prefix' in body paragraph $address" {
            param($w)
            $node=Find-Text $w $expected
            if (-not $node -or (Paragraph-Address $node.Current.AutomationId) -cne $address) { return $false }
            # Each edit creates a new revision and a new automation node for this same paragraph.
            $record.edit.finalId=$node.Current.AutomationId
            $record.edit.confirmed=$prefix
            return $true
        }
    }
}

function Find-ReportClose($win) {
    $tabs=Find-Visible $win ($ae::AutomationIdProperty) 'DocumentTabs'
    if (-not $tabs) { return }
    $condition=[System.Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty,'DocumentTab')
    foreach ($tab in $tabs.FindAll($desc,$condition)) {
        if ($tab.Current.Name -cne ($name+' *')) { continue }
        $button=Find-RhwpId $tab 'CloseButton'
        if ($button) { return $button }
        return Find-Visible $tab ($ae::ControlTypeProperty) ([System.Windows.Automation.ControlType]::Button)
    }
}

function Invoke-ReportCycle([int]$cycle) {
    $row=[ordered]@{cycle=$cycle}
    $result.cycles+= $row
    $sender=Start-RhwpProbe $exe $report
    try {
        $win=Wait-RhwpState $app 'the first of 140 pages and its report heading' {
            param($w)
            if (-not $app.MainWindowTitle.StartsWith($name+' —')) { return $false }
            $position=Find-Visible $w ($ae::AutomationIdProperty) 'PagePosition'
            $position.Current.Name -match '^1\s*/\s*140\s*쪽?$' -and
                -not (Find-Visible $w ($ae::AutomationIdProperty) 'DocumentWorkProgress') -and (Find-Text $w $reportText)
        } 90
        if (-not $sender.WaitForExit(8000) -or $sender.ExitCode -ne 0) { throw 'The shell activation did not return to the original editor.' }
    } finally {
        if (-not $sender.HasExited) { $sender.Kill(); $null=$sender.WaitForExit(5000) }
        $sender.Dispose()
    }
    Set-RhwpForeground $app
    $row.headingInkPixels=Measure-PaintedText (Find-Text $win $reportText)
    $row.opened=Measure-Editor
    Edit-Paragraph $win $reportText '37281465' $row
    $row.edited=Measure-Editor

    $win=Wait-RhwpState $app 'changed report tab close button' { param($w) Find-ReportClose $w }
    $close=Find-ReportClose $win
    $close.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $dialog=Wait-RhwpState $app 'unsaved report confirmation' { param($w) Find-Visible $w ($ae::NameProperty) '저장 안함' }
    $discard=Find-Visible $dialog ($ae::NameProperty) '저장 안함'
    $discard.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $null=Wait-Anchor
    # Release the test client's UI Automation references to the removed tab.
    # Both calls run in PowerShell; the editor keeps its normal allocator and GC.
    $win=$close=$dialog=$discard=$null
    [GC]::Collect()
    [GC]::WaitForPendingFinalizers()
    $row.closed=Measure-Editor
    Start-Sleep -Milliseconds $result.idleAfterCloseMs
    $row.idle=Measure-Editor
}

try {
    $null=[IO.Directory]::CreateDirectory($temp)
    Copy-Item -LiteralPath $fixturePath -Destination $report
    $companion=Join-Path $temp $anchorName
    Copy-Item -LiteralPath $anchorPath -Destination $companion
    $dpi=[NativeKeyPaintSampler]::EnterPhysicalCoordinates()
    if ($dpi -eq [IntPtr]::Zero) { throw 'Unable to use physical screen coordinates.' }
    $app=Start-RhwpProbe $exe $companion
    $result.processId=$app.Id
    $win=Wait-Anchor
    $windowPattern=$win.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
    if ($windowPattern.Current.CanMaximize) { $windowPattern.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized) }
    Set-RhwpForeground $app
    $null=Wait-Anchor
    $module=$app.Modules | Where-Object ModuleName -eq 'rhwp_native_ffi.dll' | Select-Object -First 1
    if (-not $module) { throw 'The editor did not load its native DLL.' }
    $result.nativeSha256=(Get-FileHash -LiteralPath $module.FileName).Hash
    $result.beforeReports=Measure-Editor
    for ($i=1; $i -le 5; $i++) { Invoke-ReportCycle $i }
    $last=$result.cycles[-1].idle
    $result.retainedBytes=[ordered]@{workingSet=$last.workingSetBytes-$result.beforeReports.workingSetBytes
        private=$last.privateBytes-$result.beforeReports.privateBytes}
    $win=Wait-Anchor
    Set-RhwpForeground $app
    $result.companionEdit=[ordered]@{}
    Edit-Paragraph $win $anchorText '9' $result.companionEdit
    Send-RhwpKeys $app @(0x11,0x5a)
    $null=Wait-Anchor -AfterUndo
    if ((Get-FileHash -LiteralPath $report).Hash -ne $result.fixtureSha256) { throw 'A discarded report edit reached disk.' }
    $observer=[Diagnostics.Process]::GetProcessById($app.Id)
    try {
        $null=$observer.Handle
        $closed=Stop-RhwpProbe $app
        $app=$null
        if (-not $closed -or -not $observer.WaitForExit(5000) -or $observer.ExitCode -ne 0) { throw 'The editor did not exit normally.' }
        $result.exitCode=$observer.ExitCode
    } finally { $observer.Dispose() }
    $result.status='passed'
} catch {
    $result.error=$_.Exception.Message
    throw
} finally {
    if ($app) { $null=Stop-RhwpProbe $app }
    if ($dpi -ne [IntPtr]::Zero) { [void][NativeKeyPaintSampler]::RestoreCoordinates($dpi) }
    if ([IO.Directory]::Exists($temp)) { Remove-Item -LiteralPath $temp -Recurse -Force }
    Write-RhwpEvidence $Evidence $result
}
