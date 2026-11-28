[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence,
    [ValidateRange(2, 12)][int] $Revisits = 5,
    [ValidateRange(600, 3000)][int] $WaitMs = 780,
    [switch] $RequireWarmBudget
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -Path (Join-Path $PSScriptRoot 'NativeKeyPaintSampler.cs')
Add-Type -TypeDefinition @'
using System;

public static class RhwpScrollMarkers
{
    private static readonly int[,] Colors = { {221,31,36}, {21,158,37}, {35,83,196}, {157,48,165} };
    public static int[] Count(byte[] pixels, int width)
    {
        int stride = width * 4;
        if (pixels.Length % stride != 0) throw new ArgumentException("Invalid capture stride.");
        var counts = new int[Colors.GetLength(0)];
        for (int row = 0; row < pixels.Length / stride; row += 3)
        for (int column = 0; column < width; column += 3)
        {
            int offset = row * stride + column * 4;
            for (int index = 0; index < counts.Length; index++)
            {
                if (Math.Abs(pixels[offset + 2] - Colors[index, 0]) <= 32 &&
                    Math.Abs(pixels[offset + 1] - Colors[index, 1]) <= 32 &&
                    Math.Abs(pixels[offset] - Colors[index, 2]) <= 32)
                {
                    counts[index]++;
                    break;
                }
            }
        }
        return counts;
    }
}
'@

function Read-Markers($sampler, $area) {
    return ,([RhwpScrollMarkers]::Count($sampler.ReadPixels($area.X, $area.Y), $area.Width))
}

function Find-DominantMarker([int[]] $counts) {
    $best = -1
    $bestCount = 59
    for ($index = 0; $index -lt $counts.Length; $index++) {
        if ($counts[$index] -gt $bestCount) {
            $bestCount = $counts[$index]
            $best = $index
        }
    }
    return $best
}

function Set-TargetScroll($scroll, [double] $percent) {
    $scroll.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, $percent)
}

function Read-SettledMarker($sampler, $area, $scroll, [double] $percent) {
    Set-TargetScroll $scroll $percent
    $deadline = [DateTime]::UtcNow.AddSeconds(4)
    Start-Sleep -Milliseconds 300
    do {
        $counts = Read-Markers $sampler $area
        $marker = Find-DominantMarker $counts
        if ($marker -ge 0 -and [Math]::Abs($scroll.Current.VerticalScrollPercent - $percent) -lt 1.5) {
            return $marker
        }
        Start-Sleep -Milliseconds 25
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "The viewport at $percent% did not settle on a fixture marker. Pixel counts $($counts -join ',')."
}

function Measure-Frames($process, $sampler, $area, $timer, [int] $expected, [int[]] $wheel) {
    $samples = [Collections.Generic.List[object]]::new()
    $pulse = 0
    $first = $null
    $pending = $null
    $blankStart = $null
    $longestBlank = 0.0
    $lastSample = $null
    $maxGap = 0.0
    while ($timer.ElapsedMilliseconds -lt $WaitMs) {
        if ($pulse -lt $wheel.Length -and $timer.ElapsedMilliseconds -ge $pulse * 42) {
            [RhwpAcceptanceInput]::Wheel($area.X + [int]($area.Width / 2),
                $area.Y + [int]($area.Height / 2), $process.Id, $wheel[$pulse])
            $pulse++
        }
        $counts = Read-Markers $sampler $area
        $at = [Math]::Round($timer.Elapsed.TotalMilliseconds, 1)
        $marker = Find-DominantMarker $counts
        if ($null -ne $lastSample) { $maxGap = [Math]::Max($maxGap, $at - $lastSample) }
        $lastSample = $at
        $samples.Add([PSCustomObject]@{ ms = $at; colors = $counts })
        if ($marker -lt 0) {
            if ($null -eq $blankStart) { $blankStart = $at }
        } elseif ($null -ne $blankStart) {
            $longestBlank = [Math]::Max($longestBlank, $at - $blankStart)
            $blankStart = $null
        }
        if ($expected -ge 0 -and $marker -eq $expected) {
            if ($null -ne $pending -and $null -eq $first) { $first = $pending }
            $pending = $at
        } else {
            $pending = $null
        }
        Start-Sleep -Milliseconds 15
    }
    if ($null -ne $blankStart) { $longestBlank = [Math]::Max($longestBlank, $lastSample - $blankStart) }
    return [PSCustomObject]@{
        firstCorrectMs = $first; longestBlankMs = [Math]::Round($longestBlank, 1)
        maxSampleGapMs = [Math]::Round($maxGap, 1); wheelPulses = $pulse; samples = $samples
    }
}

function Measure-Zoom($process, $window, [string] $zoom) {
    $viewport = Find-RhwpId $window 'DocumentViewport'
    $rect = $viewport.Current.BoundingRectangle
    if ($rect.Width -lt 320 -or $rect.Height -lt 280) { throw 'The document viewport is too small.' }
    $width = [int][Math]::Min(208, $rect.Width / 3)
    $area = [PSCustomObject]@{
        X = [int][Math]::Round($rect.Left + $rect.Width * 0.42 - $width / 2)
        Y = [int][Math]::Round($rect.Top + 20)
        Width = $width
        Height = [int][Math]::Floor($rect.Height - 40)
    }
    $scroll = $viewport.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
    if (-not $scroll.Current.VerticallyScrollable) { throw 'The fixture is not vertically scrollable.' }
    $coordinates = [NativeKeyPaintSampler]::EnterPhysicalCoordinates()
    $sampler = $null
    try {
        $sampler = [NativeKeyPaintSampler]::new($process.MainWindowHandle, [uint32]$process.Id, $area.Width, $area.Height)
        $points = @(14.0, 43.0)
        $markers = @(
            (Read-SettledMarker $sampler $area $scroll $points[0]),
            (Read-SettledMarker $sampler $area $scroll $points[1])
        )
        if ($markers[0] -eq $markers[1]) { throw "The target viewports do not have distinct markers at $zoom." }
        $null = Read-SettledMarker $sampler $area $scroll $points[0]
        $pulses = @(-120, -120, -120, -120, -120, -120, 120, 120, 120, 120, 120, 120)
        $wheel = Measure-Frames $process $sampler $area ([Diagnostics.Stopwatch]::StartNew()) -1 $pulses
        if ($wheel.wheelPulses -ne $pulses.Length) { throw 'The physical wheel burst did not finish.' }
        $null = Read-SettledMarker $sampler $area $scroll $points[0]
        $visits = @(
            for ($visit = 0; $visit -lt $Revisits; $visit++) {
                $destination = ($visit + 1) % 2
                $timer = [Diagnostics.Stopwatch]::StartNew()
                Set-TargetScroll $scroll $points[$destination]
                $paint = Measure-Frames $process $sampler $area $timer $markers[$destination] @()
                if ($null -eq $paint.firstCorrectMs) {
                    throw "The $zoom revisit to $($points[$destination])% did not display its expected marker."
                }
                if ($RequireWarmBudget -and $paint.firstCorrectMs -gt 180) {
                    throw "The $zoom warm revisit took $($paint.firstCorrectMs) ms, exceeding 180 ms."
                }
                $paint
            }
        )
        $times = @($visits.firstCorrectMs | Sort-Object)
        return [PSCustomObject]@{
            zoom = $zoom; capture = $area; percent = $points; markerIndices = $markers; wheel = $wheel
            revisitP50Ms = $times[[int][Math]::Floor(($times.Length - 1) * 0.5)]
            revisitP95Ms = $times[[int][Math]::Ceiling($times.Length * 0.95) - 1]
            revisitWorstBlankMs = ($visits.longestBlankMs | Measure-Object -Maximum).Maximum; revisits = $visits
        }
    }
    finally {
        if ($sampler) { $sampler.Dispose() }
        [NativeKeyPaintSampler]::RestoreCoordinates($coordinates)
    }
}

$app = $null
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$document = (Resolve-Path -LiteralPath $Fixture).Path
$result = [ordered]@{
    status = 'failed'
    applicationSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    fixtureSha256 = (Get-FileHash -LiteralPath $document -Algorithm SHA256).Hash.ToLowerInvariant()
    sourceRevision = $env:RHWP_APP_SOURCE
    passes = @()
}
try {
    $app = Start-RhwpProbe $exe $document
    $window = Wait-RhwpState $app 'the four-sheet scroll fixture is visible at 100%' {
        param($w)
        $position = Find-RhwpId $w 'PagePosition'
        $zoom = Find-RhwpId $w 'ZoomValue'
        $status = Find-RhwpId $w 'DocumentStatus'
        $app.MainWindowTitle.Contains([IO.Path]::GetFileName($document)) -and
            $position -and $position.Current.Name -match '/\s*4쪽$' -and
            $zoom -and $zoom.Current.Name -eq '100%' -and $status -and $status.Current.Name -eq ''
    } 35
    Set-RhwpForeground $app
    $visual = $null
    if ($window.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern, [ref]$visual) -and
        $visual.Current.CanMaximize) {
        $visual.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
        $window = Wait-RhwpState $app 'the editor is maximized' {
            $visual.Current.WindowVisualState -eq [System.Windows.Automation.WindowVisualState]::Maximized
        } 10
    }
    $result.passes += Measure-Zoom $app $window '100%'
    foreach ($step in 1..3) {
        Send-RhwpKeys $app @(0x11, 0x26)
        Start-Sleep -Milliseconds 140
    }
    $window = Wait-RhwpState $app 'the editor reached 195% zoom' {
        param($w) (Find-RhwpId $w 'ZoomValue').Current.Name -eq '195%'
    } 10
    $result.passes += Measure-Zoom $app $window '195%'
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    if ($window) {
        $result.documentStatus = (Find-RhwpId $window 'DocumentStatus').Current.Name
        $result.pagePosition = (Find-RhwpId $window 'PagePosition').Current.Name
    }
    throw
}
finally {
    try { $result.cleanExit = Stop-RhwpProbe $app }
    finally { Write-RhwpEvidence $Evidence $result }
}
