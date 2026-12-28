[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Helpers,
    [Parameter(Mandatory)][string] $Evidence
)
$ErrorActionPreference = 'Stop'
. $Helpers
. (Join-Path $PSScriptRoot 'PhysicalProbeForeground.ps1')
$exe = (Resolve-Path -LiteralPath $AppPath).ProviderPath
$sample = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-page-rows-' + [guid]::NewGuid().ToString('N') + '.hwpx')
$app = $null
$dpi = [IntPtr]::Zero
$report = [ordered]@{status='failed'; stage='open six-page fixture'; executableSha256=(Get-FileHash -LiteralPath $exe).Hash}

function Set-StatusNumber([string]$kind, [int]$number) {
    $buttonId = if ($kind -eq 'Zoom') { 'ZoomValue' } else { 'PagePosition' }
    $window = Wait-RhwpState $app $buttonId { param($w) (Find-RhwpId $w $buttonId).Current.IsEnabled }
    (Find-RhwpId $window $buttonId).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $inputId = "Status${kind}Input"
    $window = Wait-RhwpState $app $inputId { param($w)
        $edit = Find-RhwpId $w $inputId
        $edit -and !$edit.Current.IsOffscreen
    }
    (Find-RhwpId $window $inputId).GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue([string]$number)
    (Find-RhwpId $window "Status${kind}Submit").GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $namePattern = if ($kind -eq 'Zoom') { "^$number\s*%" } else { "^$number\s*/\s*6(?!\d)" }
    $null = Wait-RhwpState $app "$kind $number" { param($w)
        $edit = Find-RhwpId $w $inputId
        (Find-RhwpId $w $buttonId).Current.Name -match $namePattern -and (!$edit -or $edit.Current.IsOffscreen)
    }
}

function Read-PagePosition([string]$rowProbeText, [double]$rowMinimumScroll=-1) {
    $rowTimer = [Diagnostics.Stopwatch]::StartNew()
    $rowSamples = @{last=$null; since=0; result=$null}
    $null = Wait-RhwpState $app "$rowProbeText physical position" { param($window)
        $canvas = Find-RhwpId $window 'DocumentCanvas'
        if (!$canvas) { return $false }
        $line = Find-RhwpClass $canvas 'DocumentParagraph' | Where-Object {
            $_.Current.Name -ceq $rowProbeText -and !$_.Current.BoundingRectangle.IsEmpty -and $_.Current.BoundingRectangle.Height -gt 0
        } | Select-Object -First 1
        if (!$line) { return $false }
        $box = $line.Current.BoundingRectangle
        $viewport = Find-RhwpId $window 'DocumentViewport'
        $scroll = $viewport.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern).Current.VerticalScrollPercent
        if ($scroll -lt $rowMinimumScroll) { return $false }
        $position = @{x=$box.Left; y=$box.Top; width=$box.Width; height=$box.Height; scroll=$scroll}
        if (!$rowSamples.last -or [Math]::Abs($position.x-$rowSamples.last.x) -gt 0.5 -or
            [Math]::Abs($position.y-$rowSamples.last.y) -gt 0.5 -or [Math]::Abs($scroll-$rowSamples.last.scroll) -gt 0.01) {
            $rowSamples.since = $rowTimer.ElapsedMilliseconds
        }
        $rowSamples.last = $position
        if ($rowTimer.ElapsedMilliseconds - $rowSamples.since -lt 250) { return $false }
        $rowSamples.result = $position
        return $true
    } 30
    return $rowSamples.result
}

try {
    Copy-Item -LiteralPath $Fixture -Destination $sample
    $report.fixtureSha256 = (Get-FileHash -LiteralPath $sample).Hash
    $app = Start-RhwpProbe $exe $sample
    $window = Wait-RhwpState $app 'six-page document' { param($w)
        (Find-RhwpId $w 'PagePosition').Current.Name -match '^1\s*/\s*6(?!\d)'
    }
    $dpi = [RhwpPhysicalProbeWindow]::SetThreadDpiAwarenessContext([IntPtr](-4))
    if ($dpi -eq [IntPtr]::Zero) { throw 'Physical screen coordinates unavailable.' }
    $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).SetWindowVisualState(
        [System.Windows.Automation.WindowVisualState]::Maximized)
    Set-RhwpForeground $app

    $report.stage = 'compare paragraphs on the same row at 50%'
    Set-StatusNumber Zoom 50
    Set-StatusNumber Page 1
    $first = Read-PagePosition 'Page01'
    Set-StatusNumber Page 2
    $second = Read-PagePosition 'Page02'
    $report.facing = @($first,$second)
    $report.facingCapture = Save-RhwpWindowCapture $app $window ([IO.Path]::ChangeExtension($Evidence,'facing.png'))
    if ($second.x-$first.x -lt 150 -or [Math]::Abs($first.y-$second.y) -gt 4 -or
        [Math]::Abs($first.scroll-$second.scroll) -gt 0.1) {
        throw 'Pages 1 and 2 did not appear side by side in the same viewport.'
    }

    $report.stage = 'physically edit the right-hand page while page 1 is active'
    Set-StatusNumber Page 1
    $beforeClick = Read-PagePosition 'Page01'
    if ([Math]::Abs($beforeClick.x-$first.x) -gt 2 -or [Math]::Abs($beforeClick.y-$first.y) -gt 2) {
        throw 'Navigating between pages in the same row moved the viewport.'
    }
    $x = [int]($second.x + [Math]::Min(5,$second.width/2))
    $y = [int]($second.y + $second.height/2)
    Assert-RhwpForeground $app
    if (![RhwpPhysicalProbeWindow]::CanHit($app.MainWindowHandle,$x,$y)) { throw 'The right-page text is covered.' }
    [RhwpAcceptanceInput]::Click($x,$y,$app.Id)
    $null = Wait-RhwpState $app 'right-page caret' { param($w)
        (Find-RhwpId $w 'PagePosition').Current.Name -match '^2\s*/\s*6(?!\d)' -and (Test-RhwpFocus $app 'DirectEditorInput')
    }
    Send-RhwpKeys $app @(0x23)
    Send-RhwpKeys $app @(0x37)
    $report.edited = Read-PagePosition 'Page027'
    Send-RhwpKeys $app @(0x11,0x5A)
    $report.undone = Read-PagePosition 'Page02'

    $report.stage = 'compare successive rows after zooming back in'
    $window = Wait-RhwpState $app 'document viewport' { param($w) Find-RhwpId $w 'DocumentViewport' }
    $viewportWidth = (Find-RhwpId $window 'DocumentViewport').Current.BoundingRectangle.Width
    # Both widths are measured in physical pixels, including the monitor's DPI.
    $highZoom = [int][Math]::Min(400,[Math]::Max(100,[Math]::Ceiling(50*$viewportWidth/($second.x-$first.x))))
    $report.oneColumnZoom = $highZoom
    Set-StatusNumber Zoom $highZoom
    $window = Wait-RhwpState $app 'document viewport' { param($w) Find-RhwpId $w 'DocumentViewport' }
    $scroll = (Find-RhwpId $window 'DocumentViewport').GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
    if ($scroll.Current.HorizontallyScrollable) { $scroll.SetScrollPercent(0,-1) }
    Set-StatusNumber Page 1
    $first = Read-PagePosition 'Page01'
    Set-StatusNumber Page 2
    $second = Read-PagePosition 'Page02' ($first.scroll+1)
    $report.singleColumn = @($first,$second)
    $report.singleColumnCapture = Save-RhwpWindowCapture $app $window ([IO.Path]::ChangeExtension($Evidence,'single.png'))
    if ([Math]::Abs($first.x-$second.x) -gt 4 -or [Math]::Abs($first.y-$second.y) -gt 5) {
        throw 'The separate rows did not align after navigating to the second page.'
    }

    $report.stage = 'document end appears below the last page'
    $scroll.SetScrollPercent(-1,100)
    $null = Wait-RhwpState $app 'document end visible' { param($w)
        $end = Find-RhwpId $w 'DocumentEndMarker'
        $viewport = Find-RhwpId $w 'DocumentViewport'
        if (!$end -or !$viewport -or $end.Current.IsOffscreen) { return $false }
        $endBox = $end.Current.BoundingRectangle
        $viewBox = $viewport.Current.BoundingRectangle
        $position = $viewport.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
        return $endBox.Height -gt 0 -and $endBox.Top -ge $viewBox.Top -and $endBox.Bottom -le $viewBox.Bottom -and
            $viewBox.Bottom - $endBox.Bottom -ge 4 -and $position.Current.VerticalScrollPercent -ge 99.9 -and
            (Find-RhwpId $w 'PagePosition').Current.Name -match '^6\s*/\s*6(?!\d)'
    }
    $report.documentEndVisible = $true
    $report.status = 'passed'
} catch {
    $report.error = $_.Exception.ToString()
    throw
} finally {
    try { if ($app) { $report.closed = Stop-RhwpProbe $app } }
    finally {
        if ($dpi -ne [IntPtr]::Zero) { [void][RhwpPhysicalProbeWindow]::SetThreadDpiAwarenessContext($dpi) }
        Remove-Item -LiteralPath $sample -Force -ErrorAction SilentlyContinue
        Write-RhwpEvidence $Evidence $report
    }
}
