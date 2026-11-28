[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $AppPath,

    [Parameter(Mandatory)]
    [string] $Evidence,

    [ValidateRange(1, 15)]
    [int] $Trials = 5,

    [switch] $DiagnoseCrop
)

$ErrorActionPreference = 'Stop'
$result = [ordered]@{
    status = 'in-progress'
    sourceRevision = $env:RHWP_APP_SOURCE
    observation = 'physical digit SendInput to first two sustained dark-ink samples of the visible document line'
    proof = 'guarded GDI capture of the desktop viewport; includes sampling and capture latency'
    cropAnchor = 'physically positioned DirectEditorInput native caret'
    sampleIntervalRequestedMs = 8
    captureDeadlineMs = 2400
    darkenedPixel = [ordered]@{ maximumLuminance = 191; minimumDifference = 36 }
    trials = @()
}
$app = $null
$sampler = $null
$initialDpi = [IntPtr]::Zero
$prefix = '731'
$expected = $prefix + '8'

function Find-Paragraph($window, [string] $text) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if (-not $canvas) { return }
    foreach ($element in (Find-RhwpClass $canvas 'DocumentParagraph')) {
        if ($element.Current.Name -ceq $text) { return $element }
    }
}

function Select-BodyCrop($window, $paragraph) {
    $viewport = Find-RhwpId $window 'DocumentViewport'
    $inputControl = Find-RhwpId $window 'DirectEditorInput'
    if (-not $viewport -or -not $inputControl) {
        throw 'The document viewport or actual native caret is unavailable.'
    }
    $bounds = $viewport.Current.BoundingRectangle
    $text = $paragraph.Current.BoundingRectangle
    $caret = $inputControl.Current.BoundingRectangle
    if ($text.IsEmpty -or $text.Width -lt 9 -or $text.Width -gt 130 -or $text.Height -lt 8 -or $text.Height -gt 70 -or
        $caret.IsEmpty -or $caret.Height -lt 8 -or $caret.Height -gt 70) {
        throw 'The prefix or native caret does not have a one-line visible rectangle.'
    }

    # The TextBox is physically placed on the current Native caret. UIA paragraph
    # width is useful, but its absolute origin can differ from the composited page.
    $left = [int][Math]::Floor($caret.Left - $text.Width - 2)
    $lineRight = [int][Math]::Ceiling($caret.Left + 2)
    $top = [int][Math]::Max($bounds.Top + 2, [Math]::Floor($caret.Top) - 3)
    $bottom = [int][Math]::Min($bounds.Bottom - 2, [Math]::Ceiling($caret.Bottom) + 3)
    $leftOfDigit = [int][Math]::Floor($caret.Left - 4)
    $endOfCrop = [int][Math]::Min($bounds.Right - 12, $leftOfDigit + 64)
    if ($left -lt $bounds.Left + 2 -or $endOfCrop - $leftOfDigit -lt 26 -or $bottom - $top -lt 12) {
        throw 'The glyph rectangle has no guarded space for the appended digit.'
    }
    return [PSCustomObject]@{
        X = $leftOfDigit
        Y = $top
        Width = $endOfCrop - $leftOfDigit
        Height = $bottom - $top
        PrefixX = $left
        PrefixWidth = $lineRight - $left
        MinColumns = [int][Math]::Max(4, [Math]::Ceiling($text.Height * 0.20))
    }
}

function Wait-PrefixPaint($app, $crop) {
    $prefixSampler = [NativeKeyPaintSampler]::new($app.MainWindowHandle, [UInt32]$app.Id, $crop.PrefixWidth, $crop.Height)
    try {
        $deadline = [DateTime]::UtcNow.AddSeconds(8)
        do {
            Assert-RhwpForeground $app
            $seed = $prefixSampler.ReadPixels($crop.PrefixX, $crop.Y)
            $prefixInk = [NativeKeyPaintSampler]::CompareInk($null, $seed, $crop.PrefixWidth)
            if ($prefixInk.AdjacentColumns -ge $crop.MinColumns -and $prefixInk.AddedPixels -ge 20) { return }
            Start-Sleep -Milliseconds 45
        } while ([DateTime]::UtcNow -lt $deadline)
        throw ('The known prefix never appeared as visible ink in the guarded document. Pixels {0}, adjacent columns {1}.' -f `
            $prefixInk.AddedPixels, $prefixInk.AdjacentColumns)
    }
    finally { $prefixSampler.Dispose() }
}

function Save-CropDiagnostic($process, $window, $paragraph, $crop, [string] $path) {
    Assert-RhwpForeground $process
    Add-Type -AssemblyName System.Drawing
    $viewport = (Find-RhwpId $window 'DocumentViewport').Current.BoundingRectangle
    $inputBounds = (Find-RhwpId $window 'DirectEditorInput').Current.BoundingRectangle
    $textBounds = $paragraph.Current.BoundingRectangle
    $windowBounds = $window.Current.BoundingRectangle
    $left = [int][Math]::Max(0, [Math]::Ceiling($windowBounds.Left) + 10)
    $top = [int][Math]::Max(0, [Math]::Ceiling($windowBounds.Top) + 10)
    $width = [int]([Math]::Floor($windowBounds.Right) - 10 - $left)
    $height = [int]([Math]::Floor($windowBounds.Bottom) - 10 - $top)
    if ($width -le 30 -or $height -le 30) { throw 'The owned window is too small to diagnose the crop.' }
    $owned = [NativeKeyPaintSampler]::new($process.MainWindowHandle, [uint32]$process.Id, $width, $height)
    $capture = [System.Drawing.Bitmap]::new($width, $height)
    try {
        foreach ($point in @(@{x=$left; y=$top}, @{x=$left+$width-1; y=$top},
            @{x=$left; y=$top+$height-1}, @{x=$left+$width-1; y=$top+$height-1})) {
            if (-not $owned.TargetOwns($point.x, $point.y)) {
                throw 'The app did not own all edges of the diagnostic screenshot.'
            }
        }
        $nativePixels = $owned.ReadPixels($left, $top)
        [IO.File]::WriteAllBytes([IO.Path]::ChangeExtension($path, 'bgra'), $nativePixels)
        $graphics = [System.Drawing.Graphics]::FromImage($capture)
        try { $graphics.CopyFromScreen($left, $top, 0, 0, $capture.Size) }
        finally { $graphics.Dispose() }
        Assert-RhwpForeground $process
        $capture.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally {
        $capture.Dispose()
        $owned.Dispose()
    }
    [PSCustomObject]@{
        screenLeft = $left; screenTop = $top; width = $width; height = $height
        paragraph = $textBounds.ToString(); viewport = $viewport.ToString(); directInput = $inputBounds.ToString()
    }
}

try {
    . (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
    if (-not ('NativeKeyPaintSampler' -as [type])) {
        Add-Type -Path (Join-Path $PSScriptRoot 'NativeKeyPaintSampler.cs')
    }
    $initialDpi = [NativeKeyPaintSampler]::EnterPhysicalCoordinates()
    if ($initialDpi -eq [IntPtr]::Zero) { throw 'Physical desktop coordinates are unavailable.' }
    $exe = (Resolve-Path -LiteralPath $AppPath).Path
    $result.executableSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash

    for ($i = 1; $i -le $Trials; $i++) {
        $trial = [ordered]@{ trial = $i; lastCheck = 'start a disposable blank document' }
        $result.trials += $trial
        $app = Start-RhwpProbe $exe
        $window = Wait-RhwpState $app $trial.lastCheck {
            param($window)
            $app.MainWindowTitle.StartsWith('새 문서', [StringComparison]::Ordinal) -and
                (Find-RhwpId $window 'DocumentCanvas') -and (Find-RhwpId $window 'DocumentViewport')
        } 60
        Set-RhwpForeground $app
        if (-not (Test-RhwpFocus $app 'DirectEditorInput')) {
            (Find-RhwpId $window 'DocumentCanvas').SetFocus()
            $null = Wait-RhwpState $app 'blank document canvas focus' { Test-RhwpFocus $app 'DocumentCanvas' }
            Send-RhwpKeys $app @(0x71) # F2
        }
        $null = Wait-RhwpState $app 'native editor typing focus' { Test-RhwpFocus $app 'DirectEditorInput' }

        $trial.lastCheck = 'seed an exact physical numeric prefix and find its glyph bounds'
        Send-RhwpDigits $app $prefix
        $window = Wait-RhwpState $app $trial.lastCheck {
            param($window)
            $paragraph = Find-Paragraph $window $prefix
            $paragraph -and -not $paragraph.Current.BoundingRectangle.IsEmpty
        } 15
        $crop = Select-BodyCrop $window (Find-Paragraph $window $prefix)
        $trial.crop = $crop
        $trial.lastCheck = 'confirm the transmitted prefix actually painted'
        if ($DiagnoseCrop) {
            try {
                $destination = [IO.Path]::GetFullPath($Evidence)
                $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
                $trial.diagnostic = Save-CropDiagnostic $app $window (Find-Paragraph $window $prefix) $crop `
                    ([IO.Path]::Combine([IO.Path]::GetDirectoryName($destination), 'paint-calibration.png'))
            }
            catch { $trial.diagnosticError = $_.Exception.Message }
        }
        Wait-PrefixPaint $app $crop

        $trial.lastCheck = 'establish a stable guarded baseline in the next digit region'
        $sampler = [NativeKeyPaintSampler]::new($app.MainWindowHandle, [UInt32]$app.Id, $crop.Width, $crop.Height)
        $baseline = $sampler.ReadPixels($crop.X, $crop.Y)
        Start-Sleep -Milliseconds 45
        $steady = $sampler.ReadPixels($crop.X, $crop.Y)
        $drift = [NativeKeyPaintSampler]::CompareInk($baseline, $steady, $crop.Width)
        if ($drift.AdjacentColumns -ge $crop.MinColumns -and $drift.AddedPixels -ge 20) {
            throw 'The baseline changed by more than an isolated caret before the measured key.'
        }
        $trial.lastCheck = 'send the measured digit and sample new guarded ink'
        Assert-RhwpForeground $app
        if (-not (Test-RhwpFocus $app 'DirectEditorInput')) { throw 'The native editor has lost keyboard focus.' }
        $clock = [Diagnostics.Stopwatch]::StartNew()
        [RhwpAcceptanceInput]::Press([UInt16[]]@(0x38)) # Physical 8
        $trial.paint = $sampler.ObserveInk($crop.X, $crop.Y, $steady, $clock, $result.sampleIntervalRequestedMs,
            $result.captureDeadlineMs, $crop.MinColumns, 20)

        $trial.lastCheck = 'independently confirm the complete committed native paragraph'
        try {
            $window = Wait-RhwpState $app $trial.lastCheck {
                param($window)
                return $app.MainWindowTitle.Contains(' * ') -and (Find-Paragraph $window $expected)
            } 15
        }
        catch {
            $result.status = 'failed'
            throw
        }
        $trial.committedText = (Find-Paragraph $window $expected).Current.Name
        if ($null -eq $trial.paint.FirstInkMs) {
            throw 'The guard did not observe a sufficient sustained glyph pattern in the measured rectangle.'
        }

        $sampler.Dispose()
        $sampler = $null
        $finished = $app
        $app = $null
        $trial.closedCleanly = Stop-RhwpProbe $finished
        if (-not $trial.closedCleanly) { throw 'The test document did not close cleanly.' }
        $trial.lastCheck = 'verified'
    }

    $values = @($result.trials | ForEach-Object { [double]$_.paint.FirstInkMs } | Sort-Object)
    $mid = [int][Math]::Floor($values.Count / 2)
    $result.medianFirstInkMs = if ($values.Count % 2) { $values[$mid] } else {
        [Math]::Round(($values[$mid - 1] + $values[$mid]) / 2, 2)
    }
    $result.status = 'passed'
}
catch {
    if ($result.status -ne 'failed') { $result.status = 'unavailable' }
    $result.error = $_.Exception.Message
    Write-Warning $result.error
}
finally {
    try {
        if ($sampler) { $sampler.Dispose() }
        if ($app) { $result.closedCleanlyAfterStop = Stop-RhwpProbe $app }
    }
    finally {
        if ($initialDpi -ne [IntPtr]::Zero) { [NativeKeyPaintSampler]::RestoreCoordinates($initialDpi) }
        $destination = [IO.Path]::GetFullPath($Evidence)
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
        [IO.File]::WriteAllText($destination, ($result | ConvertTo-Json -Depth 9), [Text.UTF8Encoding]::new($false))
    }
}
if ($result.status -eq 'failed') { exit 1 }
if ($result.status -ne 'passed') { exit 2 }
