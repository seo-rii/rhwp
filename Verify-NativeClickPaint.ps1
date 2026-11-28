[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $AppPath,

    [Parameter(Mandatory)]
    [string] $CellFixture,

    [Parameter(Mandatory)]
    [string] $Evidence,

    [ValidateRange(3, 12)]
    [int] $ClickCount = 6
)

$ErrorActionPreference = 'Stop'

$result = [ordered] @{
    status = 'in-progress'
    sourceRevision = $env:RHWP_APP_SOURCE
    lastCheck = 'load Windows probe helpers'
    sampleIntervalMs = 15
    durationAfterClickMs = 420
    trials = @()
}
$app = $null
$sampler = $null
$originalDpi = [IntPtr]::Zero
$copyPath = $null
$tileWidth = 144
$tileHeight = 80
$tilePixels = $tileWidth * $tileHeight
$clickClearance = 55

function Get-VisibleText($window, $bounds) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    foreach ($element in (Find-RhwpClass $canvas 'DocumentParagraph')) {
        $props = $element.Current
        if ($props.IsOffscreen -or $props.Name -eq '빈 문단' -or $props.Name.Trim().Length -lt 2) { continue }
        $rect = [System.Windows.Rect]::Intersect($props.BoundingRectangle, $bounds)
        if (-not $rect.IsEmpty -and $rect.Width -ge 12 -and $rect.Height -ge 9) {
            [PSCustomObject]@{
                rect = $rect
                X = [int]($rect.Left + [Math]::Min(5, $rect.Width / 4))
                Y = [int]($rect.Top + $rect.Height / 2)
            }
        }
    }
}

function Test-Separated($tile, $point) {
    return $point.X -lt $tile.X - $clickClearance -or
        $point.X -gt $tile.X + $tileWidth + $clickClearance -or
        $point.Y -lt $tile.Y - $clickClearance -or
        $point.Y -gt $tile.Y + $tileHeight + $clickClearance
}

function Find-Sentinel($bounds, $text) {
    $best = $null
    foreach ($line in $text) {
        foreach ($horizontalBias in @(0.25, 0.65)) {
            $x = [int][Math]::Floor([Math]::Max($bounds.Left + 9,
                [Math]::Min($bounds.Right - $tileWidth - 9, $line.rect.Left + $line.rect.Width * $horizontalBias - $tileWidth / 2)))
            $y = [int][Math]::Floor([Math]::Max($bounds.Top + 9,
                [Math]::Min($bounds.Bottom - $tileHeight - 9, $line.Y - $tileHeight / 2)))
            $tile = [PSCustomObject]@{ X = $x; Y = $y }
            $clicks = @($text | Where-Object {
                (Test-Separated $tile $_) -and $sampler.TargetOwns($_.X, $_.Y)
            })
            if ($clicks.Count -eq 0) { continue }

            $frame = $sampler.Capture($x, $y)
            if ($null -eq $frame -or $frame.DarkPixels -lt 155 -or $frame.ToneRange -lt 105 -or
                $frame.LightPixels -lt $tilePixels * 0.65 -or $frame.DarkPixels -gt $tilePixels * 0.24) { continue }
            if ($null -eq $best -or $frame.DarkPixels -gt $best.inkPixels) {
                $best = [PSCustomObject]@{ X = $x; Y = $y; inkPixels = $frame.DarkPixels; clicks = $clicks }
            }
        }
    }
    return $best
}

try {
    . (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
    Add-Type -AssemblyName 'WindowsBase'
    Add-Type -AssemblyName 'System.Windows.Forms'
    Add-Type -Path (Join-Path $PSScriptRoot 'NativeClickPaintSampler.cs')

    $originalDpi = [NativeClickPaintSampler]::EnterPhysicalCoordinates()
    if ($originalDpi -eq [IntPtr]::Zero) { throw 'Physical desktop coordinates are unavailable.' }

    $exe = (Resolve-Path -LiteralPath $AppPath).Path
    $fixture = (Resolve-Path -LiteralPath $CellFixture).Path
    $result.executableSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash
    $result.hwpxFixtureSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $fixture).Hash
    $copyPath = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-click-paint-' + [guid]::NewGuid().ToString('N') + '.hwpx')
    Copy-Item -LiteralPath $fixture -Destination $copyPath

    $result.lastCheck = 'HWPX page render complete and native document visible'
    $app = Start-RhwpProbe $exe $copyPath
    $window = Wait-RhwpState $app $result.lastCheck {
        param($window)
        $status = Find-RhwpId $window 'DocumentStatus'
        if ($status -and -not [string]::IsNullOrWhiteSpace($status.Current.Name)) { return $false }
        $viewport = Find-RhwpId $window 'DocumentViewport'
        $canvas = Find-RhwpId $window 'DocumentCanvas'
        return $app.MainWindowTitle.Contains([IO.Path]::GetFileName($copyPath)) -and $viewport -and $canvas -and
            @(Find-RhwpClass $canvas 'DocumentParagraph').Count -gt 0
    } 60
    Set-RhwpForeground $app
    Start-Sleep -Milliseconds 350

    $viewport = Find-RhwpId $window 'DocumentViewport'
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    $client = [System.Windows.Rect]::Intersect($viewport.Current.BoundingRectangle, $canvas.Current.BoundingRectangle)
    $desktopBounds = [System.Windows.Forms.SystemInformation]::VirtualScreen
    $desktop = [System.Windows.Rect]::new($desktopBounds.Left, $desktopBounds.Top, $desktopBounds.Width, $desktopBounds.Height)
    $bounds = [System.Windows.Rect]::Intersect($client, $desktop)
    $result.lastCheck = 'select guarded text-rich sentinel with a separate clickable paragraph'
    if ($bounds.IsEmpty -or $bounds.Width -lt $tileWidth + 22 -or $bounds.Height -lt $tileHeight + 22) {
        throw 'The document viewport is too small for the guarded sentinel.'
    }

    $sampler = [NativeClickPaintSampler]::new($app.MainWindowHandle, [UInt32]$app.Id, $tileWidth, $tileHeight)
    $text = @(Get-VisibleText $window $bounds)
    if ($text.Count -lt 2) { throw 'The rendered document has insufficient visible paragraphs.' }
    $sentinel = Find-Sentinel $bounds $text
    if (-not $sentinel) { throw 'No independently hittable text-rich capture region survived the ownership guard.' }

    $result.sentinel = [ordered]@{
        x = $sentinel.X
        y = $sentinel.Y
        width = $tileWidth
        height = $tileHeight
        clickClearancePx = $clickClearance
        viewport = [string]$bounds
    }

    $result.lastCheck = 'capture stable pre-click reference'
    $baseline = @(
        for ($i = 0; $i -lt 6; $i++) {
            $frame = $sampler.Capture($sentinel.X, $sentinel.Y)
            if ($null -eq $frame) { throw 'The document lost the guarded baseline region.' }
            $frame
            Start-Sleep -Milliseconds 30
        }
    )
    $result.baseline = $baseline
    $baselineDark = $baseline | Measure-Object -Property DarkPixels -Minimum -Maximum
    $baselineInk = $baseline | Measure-Object -Property InkSum -Minimum -Maximum
    $baselineContrast = $baseline | Measure-Object -Property ToneRange -Minimum
    if ($baselineDark.Minimum -lt 155 -or $baselineDark.Minimum -lt $baselineDark.Maximum * 0.92 -or
        $baselineInk.Minimum -lt $baselineInk.Maximum * 0.92 -or $baselineContrast.Minimum -lt 105) {
        throw 'The reference tile was not steadily text-rich before clicks.'
    }

    $thresholds = [ordered]@{
        maxDarkPixels = [int][Math]::Floor($baselineDark.Minimum * 0.08)
        maxInkSum = [int][Math]::Floor($baselineInk.Minimum * 0.12)
        maxToneRange = 24
        minLightPixels = [int][Math]::Ceiling($tilePixels * 0.96)
    }
    $result.blankThresholds = $thresholds
    $result.lastCheck = 'click native document and sample unchanged distant text'
    $clearBlank = $false
    for ($trial = 0; $trial -lt $ClickCount; $trial++) {
        Assert-RhwpForeground $app
        $point = $sentinel.clicks[$trial % $sentinel.clicks.Count]
        $before = $sampler.Capture($sentinel.X, $sentinel.Y)
        if ($null -eq $before -or $before.DarkPixels -lt $baselineDark.Minimum * 0.92 -or
            $before.InkSum -lt $baselineInk.Minimum * 0.92 -or -not $sampler.TargetOwns($point.X, $point.Y)) {
            throw 'The paint reference or ownership changed before a click.'
        }

        $clickDispatch = [Diagnostics.Stopwatch]::StartNew()
        [RhwpAcceptanceInput]::Click($point.X, $point.Y, $app.Id)
        $dispatchMs = $clickDispatch.Elapsed.TotalMilliseconds
        $frames = $sampler.AfterClick($sentinel.X, $sentinel.Y, $result.sampleIntervalMs, $result.durationAfterClickMs)
        $blankFrames = @($frames | Where-Object {
            $_.DarkPixels -le $thresholds.maxDarkPixels -and $_.InkSum -le $thresholds.maxInkSum -and
                $_.ToneRange -le $thresholds.maxToneRange -and $_.LightPixels -ge $thresholds.minLightPixels
        })
        $result.trials += [ordered]@{
            click = ($trial + 1)
            x = $point.X
            y = $point.Y
            clickDispatchMs = [Math]::Round($dispatchMs, 2)
            before = $before
            samples = $frames
            blankSamples = $blankFrames
        }
        $result.requiredFocus = Test-RhwpFocus $app 'DirectEditorInput'
        if (-not $result.requiredFocus) {
            $null = Wait-RhwpState $app 'click landed in native document editor' { Test-RhwpFocus $app 'DirectEditorInput' } 3
            $result.requiredFocus = $true
        }
        if ($blankFrames.Count -gt 0) {
            $clearBlank = $true
            break
        }
        Start-Sleep -Milliseconds 410
    }

    $result.status = if ($clearBlank) { 'failed' } else { 'passed' }
    if ($clearBlank) {
        $result.error = 'Click sampling observed a near-uniform light tile where a stable text-rich document had been painted.'
    }
    else {
        Write-Output 'No clear blank paint sample was observed during the guarded document clicks.'
    }
}
catch {
    $result.status = 'unavailable'
    $result.error = $_.Exception.Message
    Write-Warning $result.error
}
finally {
    try {
        if ($sampler) { $sampler.Dispose() }
        if ($app) { $result.closedCleanly = Stop-RhwpProbe $app }
        if ($copyPath -and (Test-Path -LiteralPath $copyPath)) { Remove-Item -LiteralPath $copyPath }
        if ($fixture) {
            $result.originalFixtureUnchanged = (Get-FileHash -Algorithm SHA256 -LiteralPath $fixture).Hash -eq $result.hwpxFixtureSha256
        }
        if ($result.status -eq 'passed' -and ($result.closedCleanly -ne $true -or $result.originalFixtureUnchanged -ne $true)) {
            $result.status = 'unavailable'
            $result.error = 'The guarded run did not complete its fixture or window cleanup checks.'
        }
    }
    catch {
        if ($result.status -ne 'failed') { $result.status = 'unavailable' }
        $result.cleanupError = $_.Exception.Message
    }
    finally {
        if ($originalDpi -ne [IntPtr]::Zero) { [NativeClickPaintSampler]::RestoreCoordinates($originalDpi) }
        $destination = [IO.Path]::GetFullPath($Evidence)
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
        [IO.File]::WriteAllText($destination, ($result | ConvertTo-Json -Depth 9), [Text.UTF8Encoding]::new($false))
    }
}
if ($result.status -eq 'failed') { exit 1 }
if ($result.status -ne 'passed') { exit 2 }
