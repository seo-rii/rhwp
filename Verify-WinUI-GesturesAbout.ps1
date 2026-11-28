[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$source = (Resolve-Path -LiteralPath $Fixture).Path
$app = $null
$result = [ordered] @{
    status = 'failed'
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    physicalSource = 'Windows SendInput keys and wheel on a hosted desktop'
    touchpadPinch = 'not exercised on this desktop'
}

function Read-CurrentZoom($window) {
    $status = Find-RhwpId $window 'ZoomValue'
    if ($status -and $status.Current.Name -match '(\d+)\s*%') { return [int]$Matches[1] }
    return 0
}

function Click-Visible($process, $node) {
    if (-not $node -or $node.Current.IsOffscreen -or -not $node.Current.IsEnabled) {
        throw 'The expected menu command is not available.'
    }
    Assert-RhwpForeground $process
    $box = $node.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($box.Left + $box.Width / 2), [int]($box.Top + $box.Height / 2), $process.Id)
}

function Find-AboutClose($window) {
    $type = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
    $text = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, '닫기')
    $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
        [System.Windows.Automation.AndCondition]::new($type, $text))
}

try {
    $app = Start-RhwpProbe $exe $source
    $window = Wait-RhwpState $app 'the real HWPX has opened and is visible at 100 percent' {
        param($w)
        $app.MainWindowTitle.Contains([IO.Path]::GetFileName($source)) -and (Read-CurrentZoom $w) -eq 100 -and
            @(Read-RhwpParagraphs $w).Count -gt 0
    }
    Set-RhwpForeground $app
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    $canvas.SetFocus()
    Send-RhwpKeys $app @(0x71)
    $window = Wait-RhwpState $app 'native editor typing focus' { Test-RhwpFocus $app 'DirectEditorInput' }
    $result.initialZoom = Read-CurrentZoom $window
    Send-RhwpKeys $app @(0x11, 0x26) # Ctrl+Up
    $window = Wait-RhwpState $app 'Ctrl+Up increases the document zoom' { param($w) (Read-CurrentZoom $w) -gt 100 } 8
    $result.afterCtrlUp = Read-CurrentZoom $window
    Send-RhwpKeys $app @(0x11, 0x28) # Ctrl+Down
    $window = Wait-RhwpState $app 'Ctrl+Down reverses the keyboard zoom step' { param($w) (Read-CurrentZoom $w) -eq 100 } 8
    $result.afterCtrlDown = Read-CurrentZoom $window

    $point = (Find-RhwpId $window 'DocumentViewport').Current.BoundingRectangle
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::ControlWheel([int]($point.Left + $point.Width / 2), [int]($point.Top + $point.Height / 2), $app.Id, 120)
    $window = Wait-RhwpState $app 'physical Ctrl+Wheel changes document zoom' { param($w) (Read-CurrentZoom $w) -gt 100 } 10
    $result.afterCtrlWheel = Read-CurrentZoom $window
    Send-RhwpKeys $app @(0x11, 0x30) # Ctrl+0
    $window = Wait-RhwpState $app 'Ctrl+0 restores actual size' { param($w) (Read-CurrentZoom $w) -eq 100 } 8
    $result.afterCtrlZero = Read-CurrentZoom $window

    Click-Visible $app (Find-RhwpId $window 'FileMenu')
    $window = Wait-RhwpState $app 'the App Info command is visible' {
        param($w)
        $entry = Find-RhwpId $w 'AboutApp'
        $entry -and -not $entry.Current.IsOffscreen
    } 10
    $entry = Find-RhwpId $window 'AboutApp'
    $entry.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $window = Wait-RhwpState $app 'the app information dialog and link are visible' {
        param($w)
        $dialog = Find-RhwpId $w 'AboutAppDialog'
        $dialog -and -not $dialog.Current.IsOffscreen -and (Find-AboutClose $w)
    } 10
    $result.about = (Find-RhwpId $window 'AboutAppDialog').Current.Name
    Click-Visible $app (Find-AboutClose $window)
    $result.clean = -not $app.MainWindowTitle.Contains(' * ')
    if (-not $result.clean) { throw 'Zooming or opening app info dirtied the document.' }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    try { if ($app) { $result.closed = Stop-RhwpProbe $app } }
    finally { Write-RhwpEvidence $Evidence $result }
}
