[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppPath,
    [Parameter(Mandatory)][string]$Evidence,
    [Parameter(Mandatory)][string]$ProbeTools
)
$ErrorActionPreference = 'Stop'
. (Join-Path $ProbeTools 'NativeGuiProbe.Helpers.ps1')
. (Join-Path $PSScriptRoot 'PhysicalProbeForeground.ps1')
if (-not ('NativeKeyPaintSampler' -as [type])) {
    Add-Type -Path (Join-Path $ProbeTools 'NativeKeyPaintSampler.cs')
}
$result = [ordered]@{status='running'; switches=@(); sampleArea='blank paper in the center of the document viewport'; coverage='fraction of previously white pixels darkened in each physical desktop capture'}
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$result.executableSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash
$coordinates = [NativeKeyPaintSampler]::EnterPhysicalCoordinates()
if ($coordinates -eq [IntPtr]::Zero) { throw 'Per-monitor desktop capture coordinates unavailable.' }
$app = $null
$sampler = $null
$ownerWindow = [IntPtr]::Zero
$desc = [System.Windows.Automation.TreeScope]::Descendants
$ae = [System.Windows.Automation.AutomationElement]
function Read-Tabs($root) {
    $view = Find-RhwpId $root 'DocumentTabs'
    if (-not $view) { return }
    $condition = [System.Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty,'DocumentTab')
    foreach ($item in $view.FindAll($desc,$condition)) {
        if (-not $item.Current.IsOffscreen -and $item.Current.BoundingRectangle.Width -gt 0) { $item }
    }
}
function Find-CurrentWindow {
    foreach ($win in $ae::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,
          [System.Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty,$app.Id))) {
        if ($win.Current.IsOffscreen -or ($ownerWindow -ne [IntPtr]::Zero -and [IntPtr]$win.Current.NativeWindowHandle -ne $ownerWindow)) { continue }
        if (@(Read-Tabs $win).Count -gt 0) { return $win }
    }
}
function Get-SelectedIndex($tabs) {
    for ($i=0; $i -lt $tabs.Count; $i++) {
        $pattern=$null
        if ($tabs[$i].TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern,[ref]$pattern) -and $pattern.Current.IsSelected) { return $i }
    }
    return -1
}
function Wait-Tabs([int]$count,[int]$selected) {
    $deadline=[DateTime]::UtcNow.AddSeconds(45)
    do {
        $app.Refresh()
        if ($app.HasExited) { throw "Editor exited before the tab state changed: $($app.ExitCode)." }
        try {
            $win=Find-CurrentWindow
            if ($win) {
                $items=@(Read-Tabs $win)
                if ($items.Count -eq $count -and ($selected -lt 0 -or (Get-SelectedIndex $items) -eq $selected)) {
                    $v=Find-RhwpId $win 'DocumentViewport'
                    if ($v -and $v.Current.BoundingRectangle.Width -gt 120 -and (Find-RhwpId $win 'DocumentCanvas')) { return $win }
                }
            }
        } catch [System.Windows.Automation.ElementNotAvailableException] {}
        Start-Sleep -Milliseconds 80
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out waiting for $count document tabs and selected index $selected."
}
function Click-And-Sample($target,[bool]$close,[string]$description) {
    $bounds=$target.Current.BoundingRectangle
    $clickX=if ($close) { [int]($bounds.Left + $bounds.Width/2) } else { [int]($bounds.Left+[Math]::Min(35,$bounds.Width/3)) }
    $clickY=[int]($bounds.Top+$bounds.Height/2)
    $baseline=$sampler.ReadPixels($paperX,$paperY)
    $ink=[NativeKeyPaintSampler]::CompareInk($null,$baseline,$paperWidth)
    if ($ink.AddedPixels -gt $paperPixels*0.05) { throw 'The reference area is not painted white document paper.' }
    $clock=[Diagnostics.Stopwatch]::StartNew()
    [RhwpAcceptanceInput]::Click($clickX,$clickY,$app.Id)
    $samples=0; $peak=0; $gap=0.0; $last=0.0; $darkFrames=0
    while ($clock.Elapsed.TotalMilliseconds -le 650) {
        $pixels=$sampler.ReadPixels($paperX,$paperY)
        $now=$clock.Elapsed.TotalMilliseconds
        $gap=[Math]::Max($gap,$now-$last);$last=$now
        $filled=[NativeKeyPaintSampler]::CompareInk($baseline,$pixels,$paperWidth).AddedPixels
        $peak=[Math]::Max($peak,$filled)
        if ($filled -ge $paperPixels*0.85) { $darkFrames++ }
        $samples++
        Start-Sleep -Milliseconds 4
    }
    $result.switches+= [ordered]@{action=$description;samples=$samples;maximumSampleGapMs=[Math]::Round($gap,1);maximumDarkenedPixels=$peak;paperPixels=$paperPixels;blackFrames=$darkFrames}
    if ($samples -lt 8 -or $darkFrames -gt 0) { throw "Insufficient or dark editor frames while testing $description." }
}
try {
    $app=Start-RhwpProbe $exe
    $win=Wait-Tabs 1 0
    $null=Wait-RhwpState $app 'blank document and enabled new-tab command' {
        param($window)
        $page=Find-RhwpId $window 'PagePosition'
        $new=Find-RhwpId $window 'NewDocument'
        $page -and $page.Current.Name -match '^1\s*/\s*1' -and $new -and $new.Current.IsEnabled
    }
    $ownerWindow=[IntPtr]$win.Current.NativeWindowHandle
    Set-RhwpForeground $app $ownerWindow
    Send-RhwpKeys $app @(0x11,0x4e)
    $win=Wait-Tabs 2 1
    $v=(Find-RhwpId $win 'DocumentViewport').Current.BoundingRectangle
    $paperWidth=40; $paperHeight=14; $paperPixels=$paperWidth*$paperHeight
    $paperX=[int]($v.Left+$v.Width/2-$paperWidth/2); $paperY=[int]($v.Top+$v.Height/2-$paperHeight/2)
    $sampler=[NativeKeyPaintSampler]::new($ownerWindow,[uint32]$app.Id,$paperWidth,$paperHeight)
    $deadline=[DateTime]::UtcNow.AddSeconds(8)
    do {
        $seed=$sampler.ReadPixels($paperX,$paperY)
        if ([NativeKeyPaintSampler]::CompareInk($null,$seed,$paperWidth).AddedPixels -le $paperPixels*0.05) { break }
        Start-Sleep -Milliseconds 35
    } while ([DateTime]::UtcNow -lt $deadline)
    foreach ($index in @(0,1,0,1)) {
        $items=@(Read-Tabs $win)
        Click-And-Sample $items[$index] $false "switch to tab $index"
        $win=Wait-Tabs 2 $index
    }
    $items=@(Read-Tabs $win)
    $closeButton=Find-RhwpId $items[1] 'CloseButton'
    if (-not $closeButton) {
        $closeButton=$items[1].FindFirst($desc,[System.Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty,[System.Windows.Automation.ControlType]::Button))
    }
    if (-not $closeButton -or $closeButton.Current.BoundingRectangle.Width -le 0) { throw 'Cannot physically locate the active tab close button.' }
    Click-And-Sample $closeButton $true 'close active tab'
    $win=Wait-Tabs 1 0
    $result.status='passed'
} catch {
    $result.status='failed'; $result.error=$_.Exception.Message
    throw
} finally {
    if ($sampler) { $sampler.Dispose() }
    if ($app) { $result.closedNormally=Stop-RhwpProbe $app }
    [NativeKeyPaintSampler]::RestoreCoordinates($coordinates)
    Write-RhwpEvidence $Evidence $result
}
