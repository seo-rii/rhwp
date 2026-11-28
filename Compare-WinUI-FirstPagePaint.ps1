[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Baseline,
    [Parameter(Mandatory)][string] $Candidate,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence,
    [int] $PageCount = 100
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.Windows.Forms
Add-Type -Path (Join-Path $PSScriptRoot 'NativeKeyPaintSampler.cs')
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class RhwpViewportDpi
{
    [DllImport("user32.dll", ExactSpelling = true)]
    public static extern uint GetDpiForWindow(IntPtr window);
}
'@

$fixturePath = (Resolve-Path -LiteralPath $Fixture).Path
$evidencePath = (Resolve-Path -LiteralPath $Evidence).Path
$oldExtract = $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR
$scratch = Join-Path $env:RUNNER_TEMP ('rhwp-first-sheet-' + [Guid]::NewGuid().ToString('N'))
$result = [ordered]@{
    status = 'failed'
    appRevision = $env:RHWP_APP_SOURCE
    baselineRevision = 'b51def2424c180ce84f509d8cd50a502d9b64ca0'
    pages = $PageCount
    fixtureSha256 = (Get-FileHash -LiteralPath $fixturePath -Algorithm SHA256).Hash.ToLowerInvariant()
    coldDefinition = 'new process with an empty per-build single-file extraction directory; system caches uncontrolled'
    measurement = 'physical foreground ink in a guarded sheet crop, observed for two consecutive samples before verifying exact UI Automation page text'
    trialOrder = @('baseline', 'candidate', 'candidate', 'baseline', 'baseline', 'candidate')
    trials = @()
}
$width = 420
$height = 212
$initialDpi = [NativeKeyPaintSampler]::EnterPhysicalCoordinates()

function Wait-PageInk($sampler, $crop, $timer, [byte[]] $before) {
    $deadline = $timer.Elapsed.TotalMilliseconds + 15000
    $first = $null
    $maximumDark = 0
    $maximumChanged = 0
    while ($timer.Elapsed.TotalMilliseconds -lt $deadline) {
        $frame = $sampler.ReadPixels($crop.x, $crop.y)
        $ink = [NativeKeyPaintSampler]::CompareInk($null, $frame, $width)
        $changed = if ($before) { [NativeKeyPaintSampler]::CompareInk($before, $frame, $width).AddedPixels } else { $ink.AddedPixels }
        $maximumDark = [Math]::Max($maximumDark, $ink.AddedPixels)
        $maximumChanged = [Math]::Max($maximumChanged, $changed)
        if ($ink.AddedPixels -ge 65 -and $ink.AddedPixels -lt $width * $height * 0.14 -and $changed -ge 52) {
            if ($null -ne $first) {
                return [PSCustomObject]@{ elapsedMs = $first; darkSamples = $ink.AddedPixels; newInkPixels = $changed }
            }
            $first = [Math]::Round($timer.Elapsed.TotalMilliseconds, 2)
        }
        else { $first = $null }
        Start-Sleep -Milliseconds 12
    }
    throw "No stable physical text at ($($crop.x),$($crop.y)): max dark $maximumDark and max new ink $maximumChanged."
}

function Test-FirstAndFinalSheet([string] $binary, $trial) {
    $app = $null
    $sampler = $null
    try {
        $openClock = [Diagnostics.Stopwatch]::StartNew()
        $app = Start-RhwpProbe $binary $fixturePath
        $trial.lastCheck = 'wait for the viewport geometry without asking for document text'
        $window = Wait-RhwpState $app $trial.lastCheck {
            param($w)
            $view = Find-RhwpId $w 'DocumentViewport'
            $view -and $view.Current.BoundingRectangle.Width -ge 550 -and $view.Current.BoundingRectangle.Height -ge 300
        } 75
        Set-RhwpForeground $app
        $view = Find-RhwpId $window 'DocumentViewport'
        $viewport = $view.Current.BoundingRectangle
        $scale = [RhwpViewportDpi]::GetDpiForWindow($app.MainWindowHandle) / 96.0
        if ($scale -le 0) { throw 'The host viewport did not expose its physical DPI.' }

        # The fixture has 39600 × 26000 HWP units and uses the original 8504/5668 text margins.
        $paperWidth = 39600.0 / 75 * $scale
        $paperHeight = 26000.0 / 75 * $scale
        $textX = [int]($viewport.Left + ($viewport.Width - $paperWidth) / 2 + 38 * $scale)
        $firstCrop = @{ x = $textX; y = [int]($viewport.Top + 28 * $scale) }
        $lastCrop = @{ x = $textX; y = [int][Math]::Max($viewport.Top + 8, $viewport.Bottom - $paperHeight + 28 * $scale) }
        $trial.viewport = $viewport.ToString()
        $sampler = [NativeKeyPaintSampler]::new($app.MainWindowHandle, [UInt32]$app.Id, $width, $height)
        $trial.viewportAvailableMs = [Math]::Round($openClock.Elapsed.TotalMilliseconds, 2)
        $trial.firstCrop = $firstCrop
        $trial.lastCheck = 'capture physically painted first-sheet text'
        $trial.firstInk = Wait-PageInk $sampler $firstCrop $openClock $null
        $trial.lastCheck = 'verify the distinct first marker and total page count'
        $window = Wait-RhwpState $app $trial.lastCheck {
            param($w)
            $position = (Find-RhwpId $w 'PagePosition').Current.Name
            $position -match ('^1\s*/\s*' + $PageCount + '\D') -and
                @(Read-RhwpParagraphs $w) -ccontains 'FIRST SHEET - RHWP WINDOWS 001'
        } 15
        $trial.firstPage = (Find-RhwpId $window 'PagePosition').Current.Name
        Start-Sleep -Milliseconds 160
        $trial.lastCheck = 'scroll to the final sheet and measure new physical ink'
        $view = Find-RhwpId $window 'DocumentViewport'
        $scroll = $view.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
        $before = $sampler.ReadPixels($lastCrop.x, $lastCrop.y)
        $trial.finalCrop = $lastCrop
        $scrollClock = [Diagnostics.Stopwatch]::StartNew()
        $scroll.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, 100)
        $trial.finalInk = Wait-PageInk $sampler $lastCrop $scrollClock $before
        $finalMarker = 'FINAL SHEET - WINDOWS {0:D3}' -f $PageCount
        $window = Wait-RhwpState $app 'the final marker is the expected distant sheet' {
            param($w)
            $position = (Find-RhwpId $w 'PagePosition').Current.Name
            $position -match ('^' + $PageCount + '\s*/\s*' + $PageCount + '\D') -and
                @(Read-RhwpParagraphs $w) -ccontains $finalMarker
        } 15
        $trial.finalPage = (Find-RhwpId $window 'PagePosition').Current.Name
        $trial.lastCheck = 'verified'
    }
    finally {
        if ($sampler) { $sampler.Dispose() }
        if ($app) { $trial.closed = Stop-RhwpProbe $app }
    }
}

try {
    if ($initialDpi -eq [IntPtr]::Zero) { throw 'The guarded Windows probe could not request physical coordinates.' }
    $binaries = @{ baseline = (Resolve-Path -LiteralPath $Baseline).Path; candidate = (Resolve-Path -LiteralPath $Candidate).Path }
    $seen = @{ baseline = 0; candidate = 0 }
    foreach ($role in $result.trialOrder) {
        $trial = [ordered]@{
            role = $role
            emptyExtractionCache = ($seen[$role] -eq 0)
            executableSha256 = (Get-FileHash -LiteralPath $binaries[$role] -Algorithm SHA256).Hash.ToLowerInvariant()
        }
        $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $scratch $role
        $seen[$role]++
        $result.trials += $trial
        try { Test-FirstAndFinalSheet $binaries[$role] $trial }
        catch { $trial.error = $_.Exception.Message; Write-Warning $trial.error }
    }
    if (@($result.trials | Where-Object { $_.lastCheck -ne 'verified' }).Count -gt 0) {
        throw 'One or more guarded physical-paint comparisons returned incomplete evidence.'
    }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    [NativeKeyPaintSampler]::RestoreCoordinates($initialDpi)
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = $oldExtract
    Write-RhwpEvidence (Join-Path $evidencePath 'first-page-visible-ink.json') $result
    if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue }
}
