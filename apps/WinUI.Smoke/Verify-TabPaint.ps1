[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppPath,
    [Parameter(Mandatory)][string]$Evidence,
    [Parameter(Mandatory)][string]$ProbeTools,
    [ValidateSet('Paint','Transfer')][string]$Scenario='Paint'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $ProbeTools 'NativeGuiProbe.Helpers.ps1')
. (Join-Path $PSScriptRoot 'PhysicalProbeForeground.ps1')
if ($Scenario -eq 'Paint') {
    . (Join-Path $PSScriptRoot 'TabFrameSampler.ps1')
    $pixelReader=[RhwpTabCapture.NativeKeyPaintSampler]
} else {
    if (-not ('NativeKeyPaintSampler' -as [type])) { Add-Type -Path (Join-Path $ProbeTools 'NativeKeyPaintSampler.cs') }
    $pixelReader=[NativeKeyPaintSampler]
}
$result = [ordered]@{status='running'; switches=@(); scenario=$Scenario; sampleArea='blank paper in the center of the document viewport'; coverage='fraction of previously white pixels darkened in each physical desktop capture'}
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$result.executableSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash
$coordinates = $pixelReader::EnterPhysicalCoordinates()
if ($coordinates -eq [IntPtr]::Zero) { throw 'Per-monitor desktop capture coordinates unavailable.' }
$app = $null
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
function Get-NewTabCommandState([IntPtr]$hwnd) {
    $state = [ordered]@{ window = $hwnd.ToInt64(); foreground = [RhwpAcceptanceInput]::GetForegroundWindow().ToInt64() }
    try {
        $focus = $ae::FocusedElement
        if ($focus) {
            $state.focusProcess = $focus.Current.ProcessId
            if ($state.focusProcess -eq $app.Id) {
                $state.focusId = $focus.Current.AutomationId
                $state.focusType = $focus.Current.ControlType.ProgrammaticName
            }
        }
        $window = $ae::FromHandle($hwnd)
        $tabs = @(Read-Tabs $window)
        $state.selectedIndex = Get-SelectedIndex $tabs
        $state.tabs = @($tabs | ForEach-Object { $_.GetRuntimeId() -join '.' })
        foreach ($id in 'PagePosition', 'DocumentStatus') {
            $element = Find-RhwpId $window $id
            if ($element) { $state[$id] = $element.Current.Name }
        }
    } catch { $state.readError = $_.Exception.Message }
    return $state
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
function Wait-DocumentWindows([string]$description,[scriptblock]$condition) {
    $deadline=[DateTime]::UtcNow.AddSeconds(25)
    $history=@()
    do {
        $app.Refresh()
        if ($app.HasExited) { throw "The editor exited ($($app.ExitCode)) during $description." }
        try {
            $windows=@(foreach ($window in $ae::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,
                [System.Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty,$app.Id))) {
                $hwnd=[IntPtr]$window.Current.NativeWindowHandle
                if ($hwnd -ne [IntPtr]::Zero -and -not $window.Current.IsOffscreen -and
                    [RhwpPhysicalProbeWindow]::Cloak($hwnd) -eq 0 -and @(Read-Tabs $window).Count -gt 0) { $window }
            })
            $history=@($windows | ForEach-Object { @{hwnd=$_.Current.NativeWindowHandle;tabs=@(Read-Tabs $_).Count} })
            if (& $condition $windows) { return $windows }
        } catch [System.Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    $result.visibleDocuments=$history
    throw "Timed out waiting for $description."
}
function Move-EditorWindow($window,[int]$x,[int]$y,[int]$width,[int]$height) {
    $hwnd=[IntPtr]$window.Current.NativeWindowHandle
    $pattern=$null
    if ($window.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern,[ref]$pattern) -and
        $pattern.Current.WindowVisualState -ne [System.Windows.Automation.WindowVisualState]::Normal) {
        $pattern.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Normal)
    }
    if (-not [RhwpPhysicalProbeWindow]::Position($hwnd,$x,$y,$width,$height)) { throw "Could not position HWND $hwnd." }
    Start-Sleep -Milliseconds 250
}
function Drag-VisibleTab($tab,[IntPtr]$from,[int]$toX,[int]$toY,[IntPtr]$to=[IntPtr]::Zero) {
    $r=$tab.Current.BoundingRectangle
    $x=[int]($r.Left+[Math]::Min(35,$r.Width/3)); $y=[int]($r.Top+$r.Height/2)
    if (-not [RhwpPhysicalProbeWindow]::CanHit($from,$x,$y)) { throw "The source tab on HWND $from is covered." }
    if ($to -ne [IntPtr]::Zero -and -not [RhwpPhysicalProbeWindow]::CanHit($to,$toX,$toY)) { throw "The destination tab on HWND $to is covered." }
    $result.drags+=@{source=$from.ToInt64();target=$to.ToInt64();start=@($x,$y);release=@($toX,$toY)}
    [RhwpAcceptanceInput]::Drag($x,$y,$app.Id,$toX-$x,$toY-$y)
}
function Focus-EditorCanvas($window) {
    $expectedHandle=[IntPtr]$window.Current.NativeWindowHandle
    Set-RhwpForeground $app $expectedHandle
    if (Test-RhwpFocus $app 'DirectEditorInput') { return }
    $paper=(Find-RhwpId $window 'DocumentCanvas').Current.BoundingRectangle
    $view=(Find-RhwpId $window 'DocumentViewport').Current.BoundingRectangle
    $bounds=[System.Windows.Rect]::Intersect($paper,$view)
    if ($bounds.IsEmpty) { throw "No visible document on HWND $expectedHandle." }
    $x=[int]($bounds.Left+[Math]::Min(80,$bounds.Width/2)); $y=[int]($bounds.Top+[Math]::Min(110,$bounds.Height/2))
    if (-not [RhwpPhysicalProbeWindow]::CanHit($expectedHandle,$x,$y)) { throw "The document on HWND $expectedHandle is covered." }
    [RhwpAcceptanceInput]::Click($x,$y,$app.Id)
    $null=Wait-DocumentWindows 'native editor input focus' {
        [RhwpAcceptanceInput]::GetForegroundWindow() -eq $expectedHandle -and (Test-RhwpFocus $app 'DirectEditorInput')
    }
}
function Test-TabTransfer($source) {
    Add-Type -AssemblyName System.Windows.Forms
    $area=[System.Windows.Forms.Screen]::FromHandle($ownerWindow).WorkingArea
    $width=[int][Math]::Min(810,$area.Width*0.66); $height=[int][Math]::Min(760,$area.Height*0.74)
    $result.drags=@()
    Move-EditorWindow $source ($area.Left+12) ($area.Top+25) $width $height
    Focus-EditorCanvas $source
    Send-RhwpKeys $app @(0x32)
    $source=@(Wait-DocumentWindows 'unsaved marker in the second tab' { param($w)
        $w.Count -eq 1 -and @(Read-Tabs $w[0]).Count -eq 2 -and (Read-RhwpParagraphs $w[0]) -contains '2'
    })[0]
    $result.stage='tear out'
    Drag-VisibleTab @(Read-Tabs $source)[1] $ownerWindow ($area.Right-40) ($area.Top+$height*0.75)
    $windows=@(Wait-DocumentWindows 'two uncloaked windows, each with one live document' { param($w)
        if ($w.Count -ne 2) { return $false }
        $other=@($w | Where-Object { [IntPtr]$_.Current.NativeWindowHandle -ne $ownerWindow })
        $other.Count -eq 1 -and @($w | Where-Object { @(Read-Tabs $_).Count -eq 1 }).Count -eq 2 -and
            (Read-RhwpParagraphs $other[0]) -contains '2'
    })
    $moved=@($windows | Where-Object { [IntPtr]$_.Current.NativeWindowHandle -ne $ownerWindow })[0]
    $source=@($windows | Where-Object { [IntPtr]$_.Current.NativeWindowHandle -eq $ownerWindow })[0]
    $movedHandle=[IntPtr]$moved.Current.NativeWindowHandle
    $result.tornOutHwnd=$movedHandle.ToInt64()
    $result.detachedWithContent=$true
    $result.stage='merge'
    Move-EditorWindow $moved ($area.Left+$area.Width*0.36) ($area.Top+$area.Height*0.36) $width $height
    Set-RhwpForeground $app $movedHandle
    $dest=@(Read-Tabs $source)[0].Current.BoundingRectangle
    Drag-VisibleTab @(Read-Tabs $moved)[0] $movedHandle ($dest.Left+$dest.Width*0.60) ($dest.Top+$dest.Height/2) $ownerWindow
    $source=@(Wait-DocumentWindows 'both tabs back in the original HWND' { param($w)
        $w.Count -eq 1 -and [IntPtr]$w[0].Current.NativeWindowHandle -eq $ownerWindow -and @(Read-Tabs $w[0]).Count -eq 2
    })[0]
    Set-RhwpForeground $app $ownerWindow
    $dirty=@(Read-Tabs $source | Where-Object { $_.Current.Name.Contains('*') })
    if ($dirty.Count -ne 1) { throw 'The merged tabs did not retain exactly one modified document.' }
    $dirty[0].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $null=Wait-DocumentWindows 'transferred content in the merged window' {param($w) (Read-RhwpParagraphs $w[0]) -contains '2'}
    Focus-EditorCanvas $source
    Send-RhwpKeys $app @(0x11,0x5a)
    $null=Wait-DocumentWindows 'undo history survived the round trip' {param($w)
        (Read-RhwpParagraphs $w[0]) -notcontains '2' -and @(Read-Tabs $w[0] | Where-Object {$_.Current.Name.Contains('*')}).Count -eq 0
    }
    $result.mergedWithUndo=$true
    $result.stage='finished'
}

function Wait-WhiteBaseline($recorder,[switch]$pump) {
    $watch=[Diagnostics.Stopwatch]::StartNew()
    do {
        if ($pump) { [System.Windows.Forms.Application]::DoEvents() }
        if ($recorder.IsReady(25)) { return }
    } while ($watch.ElapsedMilliseconds -lt 6000)
    throw 'Could not observe a stable white baseline for 350 ms with the correct five screen owners.'
}
function Set-InitialPaintForeground([IntPtr]$target) {
    if ([RhwpPhysicalProbeWindow]::Owner($target) -ne $app.Id) { throw 'Initial editor HWND does not match the launched process.' }
    if ([RhwpAcceptanceInput]::GetForegroundWindow() -eq $target) { return }
    # The worker may start the PowerShell probe behind another window. Receive a real click on
    # the probe's own HWND so Windows lets the foreground process hand activation to the editor.
    Add-Type -AssemblyName System.Windows.Forms, System.Drawing
    $probe=[System.Windows.Forms.Form]::new()
    $clicked=$false; $requested=$false
    try {
        $probe.FormBorderStyle=[System.Windows.Forms.FormBorderStyle]::None
        $probe.StartPosition=[System.Windows.Forms.FormStartPosition]::Manual
        $probe.ShowInTaskbar=$false; $probe.TopMost=$true
        $screen=[System.Windows.Forms.Screen]::FromHandle($target).WorkingArea
        $x=[int]($screen.Left+$screen.Width/2); $y=[int]($screen.Top+$screen.Height/2)
        $probe.Bounds=[Drawing.Rectangle]::new($x-20,$y-20,40,40)
        $probe.Show()
        $watch=[Diagnostics.Stopwatch]::StartNew()
        do {
            [System.Windows.Forms.Application]::DoEvents()
            $actual=[RhwpAcceptanceInput]::GetForegroundWindow()
            if ($actual -eq $target) { break }
            if (!$clicked -and [RhwpPhysicalProbeWindow]::CanHit($probe.Handle,$x,$y)) {
                [RhwpAcceptanceInput]::Click($x,$y,$PID)
                $clicked=$true
            } elseif ($clicked -and !$requested -and $actual -eq $probe.Handle) {
                $requested=$true
                [void][RhwpAcceptanceInput]::SetForegroundWindow($target)
            }
            Start-Sleep -Milliseconds 25
        } while ($watch.ElapsedMilliseconds -lt 2000)
    } finally { $probe.Close(); $probe.Dispose() }
    $actual=[RhwpAcceptanceInput]::GetForegroundWindow()
    $result.initialActivation=@{target=$target.ToInt64();foreground=$actual.ToInt64();clicked=$clicked;requested=$requested}
    if ($actual -ne $target) {
        throw "Could not activate editor HWND $target (PID $($app.Id)) before sampling; foreground HWND $actual (PID $([RhwpPhysicalProbeWindow]::Owner($actual)))."
    }
}
function Test-PhysicalColourControl {
    Add-Type -AssemblyName System.Windows.Forms, System.Drawing
    $form=[System.Windows.Forms.Form]::new()
    $recorder=$null
    try {
        $form.FormBorderStyle=[System.Windows.Forms.FormBorderStyle]::None
        $form.StartPosition=[System.Windows.Forms.FormStartPosition]::Manual
        $form.ShowInTaskbar=$false; $form.TopMost=$true
        $form.BackColor=[Drawing.Color]::White
        $form.Bounds=[Drawing.Rectangle]::new($paperX-12,$paperY-12,$paperWidth+24,$paperHeight+24)
        $form.Show()
        $form.Refresh()
        $recorder=[RhwpTabCapture.Recorder]::new([uint32]$PID,$paperX,$paperY,$paperWidth,$paperHeight)
        Wait-WhiteBaseline $recorder -pump
        $recorder.MarkInput()
        $form.BackColor=[Drawing.Color]::Black
        $form.Refresh()
        $recorder.InputReturned()
        $pulse=[Diagnostics.Stopwatch]::StartNew()
        while ($pulse.ElapsedMilliseconds -lt 180) {
            [System.Windows.Forms.Application]::DoEvents()
            Start-Sleep -Milliseconds 6
        }
        $form.BackColor=[Drawing.Color]::White
        $form.Refresh()
        while ($pulse.ElapsedMilliseconds -lt [RhwpTabCapture.Recorder]::Duration+20) {
            [System.Windows.Forms.Application]::DoEvents()
            Start-Sleep -Milliseconds 15
        }
        $recorder.Finish()
        $result.colourControl=Measure-TabFrames $recorder $paperPixels
        $result.colourControl.finalWhite=$recorder.Frames[-1].Dark -le $paperPixels*0.05
        if ($result.colourControl.blackFrames -eq 0 -or -not $result.colourControl.finalWhite) {
            throw 'The physical desktop recorder failed to detect the black pulse and return to white on the probe window.'
        }
    } finally {
        if ($recorder) { $recorder.Dispose() }
        $form.Close(); $form.Dispose()
    }
}
function Click-And-Sample($target,[bool]$close,[string]$description,[int]$attempt) {
    $bounds=$target.Current.BoundingRectangle
    $clickX=if ($close) {[int]($bounds.Left+$bounds.Width/2)} else {[int]($bounds.Left+[Math]::Min(35,$bounds.Width/3))}
    $clickY=[int]($bounds.Top+$bounds.Height/2)
    $recorder=[RhwpTabCapture.Recorder]::new([uint32]$app.Id,$paperX,$paperY,$paperWidth,$paperHeight)
    try {
        Wait-WhiteBaseline $recorder
        if ([RhwpAcceptanceInput]::GetForegroundWindow() -ne $ownerWindow) { throw 'The editor lost foreground before the measured tab click.' }
        $recorder.MarkInput()
        [RhwpAcceptanceInput]::Click($clickX,$clickY,$app.Id)
        $recorder.InputReturned()
        $recorder.Finish()
        $rec=Measure-TabFrames $recorder $paperPixels
        $rec.action=$description; $rec.attempt=$attempt
        $result.switches+=$rec
        if ($rec.blackFrames -gt 0) { throw "Observed a black paper frame during $description." }
        return $rec
    } finally { $recorder.Dispose() }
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
    if ($Scenario -eq 'Paint') { Set-InitialPaintForeground $ownerWindow }
    Set-RhwpForeground $app $ownerWindow
    $result.originHwnd=$ownerWindow.ToInt64()
    $result.newTabCommand = [ordered]@{ before = Get-NewTabCommandState $ownerWindow }
    try {
        Send-RhwpKeys $app @(0x11,0x4e)
        $win=Wait-Tabs 2 1
    } finally {
        $result.newTabCommand.after = Get-NewTabCommandState $ownerWindow
    }
    if ($Scenario -eq 'Transfer') {
        Test-TabTransfer $win
        $result.status='passed'
        return
    }
    $v=(Find-RhwpId $win 'DocumentViewport').Current.BoundingRectangle
    $paperWidth=40; $paperHeight=14; $paperPixels=$paperWidth*$paperHeight
    $paperX=[int]($v.Left+$v.Width/2-$paperWidth/2); $paperY=[int]($v.Top+$v.Height/2-$paperHeight/2)
    $result.paper=@{x=$paperX;y=$paperY;width=$paperWidth;height=$paperHeight}
    Test-PhysicalColourControl
    Set-RhwpForeground $app $ownerWindow
    $undersampled=@()
    foreach ($index in @(0,1,0,1)) {
        for ($attempt=1; $attempt -le 2; $attempt++) {
            $items=@(Read-Tabs $win)
            if ($attempt -gt 1) {
                $items[1-$index].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
                $win=Wait-Tabs 2 (1-$index)
                $items=@(Read-Tabs $win)
            }
            $rec=Click-And-Sample $items[$index] $false "switch to tab $index" $attempt
            $win=Wait-Tabs 2 $index
            if ($rec.validCoverage) { break }
            if ($attempt -eq 2) { $undersampled+=$rec.action }
        }
    }
    for ($attempt=1; $attempt -le 2; $attempt++) {
        if ($attempt -gt 1) {
            Set-RhwpForeground $app $ownerWindow
            Send-RhwpKeys $app @(0x11,0x4e)
            $win=Wait-Tabs 2 1
        }
        $items=@(Read-Tabs $win)
        $closeButton=Find-RhwpId $items[1] 'CloseButton'
        if (-not $closeButton) {
            $closeButton=$items[1].FindFirst($desc,[System.Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty,[System.Windows.Automation.ControlType]::Button))
        }
        if (-not $closeButton -or $closeButton.Current.BoundingRectangle.Width -le 0) { throw 'Cannot physically locate the active tab close button.' }
        $rec=Click-And-Sample $closeButton $true 'close active tab' $attempt
        $win=Wait-Tabs 1 0
        if ($rec.validCoverage) { break }
        if ($attempt -eq 2) { $undersampled+=$rec.action }
    }
    if ($undersampled.Count) { throw ('Insufficient physical sampling on both attempts for '+($undersampled -join ', ')+'.') }
    $result.status='passed'
} catch {
    $result.status='failed'; $result.error=$_.Exception.Message
    throw
} finally {
    if ($app) { $result.closedNormally=Stop-RhwpProbe $app }
    $pixelReader::RestoreCoordinates($coordinates)
    $badExit=$result.status -eq 'passed' -and -not $result.closedNormally
    if ($badExit) { $result.status='failed'; $result.error='The editor did not exit after closing its document window.' }
    Write-RhwpEvidence $Evidence $result
    if ($badExit) { throw $result.error }
}
