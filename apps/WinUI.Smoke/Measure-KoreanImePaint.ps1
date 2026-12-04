<#
.SYNOPSIS
Measure physical Dubeolsik G to visible preedit and final Space to the shifted printed marker.
.EXAMPLE
.\Measure-KoreanImePaint.ps1 -AppPath .\Rhwp.WinUI.exe -ProbeTools .\windows-probes -Fixture .\samples\issue5599_oracle\3191107_leave_request_form.hwpx -Context NestedCell -Evidence .\nested-paint.json
.DESCRIPTION
Run separately for Body and NestedCell in an interactive Windows test account at 60 Hz. Use a single
Korean input profile in Hangul mode. The fixture copy contains a short marker at the selected depth.
The first untimed cycle supplies reference pixels. Subsequent cycles must match the same frames.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppPath,
    [Parameter(Mandatory)][string]$ProbeTools,
    [Parameter(Mandatory)][string]$Fixture,
    [Parameter(Mandatory)][ValidateSet('Body','NestedCell')][string]$Context,
    [Parameter(Mandatory)][string]$Evidence,
    [ValidateRange(20, 200)][int]$Trials = 20,
    [string]$TargetText,
    [switch]$ToggleHangul
)
$ErrorActionPreference = 'Stop'
$marker = '1    88'
$committed = '1한     88'

function Set-FixtureMarker($path, $text, $context) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::Open($path, [IO.Compression.ZipArchiveMode]::Update)
    try {
        $entry = $zip.GetEntry('Contents/section0.xml')
        $xml = [xml]::new()
        $xml.PreserveWhitespace = $true
        $xml.XmlResolver = $null
        $stream = $entry.Open()
        try { $xml.Load($stream) } finally { $stream.Dispose() }
        $found = $null
        foreach ($node in $xml.SelectNodes("//*[local-name()='t']")) {
            if ($node.InnerText -ceq $marker) { throw 'The marker already exists in the fixture.' }
            if ($found -or $node.InnerText -cne $text) { continue }
            $depth = $node.SelectNodes("ancestor::*[local-name()='tc']").Count
            if (($context -eq 'Body' -and $depth -ne 0) -or ($context -eq 'NestedCell' -and $depth -lt 2)) { continue }
            $paragraph = $node.SelectSingleNode("ancestor::*[local-name()='p'][1]")
            if ($paragraph.SelectNodes(".//*[local-name()='t']").Count -eq 1 -and $node.ChildNodes.Count -eq 1) {
                $found = $node
            }
        }
        if (!$found) { throw 'The target is not a plain paragraph at the requested XML cell depth.' }
        $found.InnerText = $marker
        $stream = $entry.Open()
        try {
            $stream.SetLength(0)
            $xml.Save($stream)
        } finally { $stream.Dispose() }
    } finally { $zip.Dispose() }
}

function Send-TestKey([uint16]$key) {
    Assert-RhwpForeground $app
    if (!(Test-RhwpFocus $app 'DirectEditorInput') -or
        [RhwpAcceptanceInput]::ActiveKeyboardLanguage($app.MainWindowHandle) -ne 0x0412) {
        throw 'The Korean editor input lost focus or its Korean input locale.'
    }
    [RhwpAcceptanceInput]::Press([uint16[]]@($key))
}

function Wait-Text([string]$text) {
    $null = Wait-RhwpState $app 'the exact marker paragraph' { param($window)
        $p = Find-RhwpId (Find-RhwpId $window 'DocumentCanvas') $paragraphId
        $p -and $p.Current.Name -ceq $text
    }
}

function Read-Frame($region) {
    return ,$region.sampler.ReadPixels($region.x, $region.y)
}

function Wait-Frame($region, $transition, [bool]$final) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($transition.Matches((Read-Frame $region), $final)) { return }
        Start-Sleep -Milliseconds 10
    } while ($clock.ElapsedMilliseconds -lt 4000)
    throw 'The non-timed reference state did not settle before the next key.'
}

function Measure-Key($region, $transition, [uint16]$key) {
    Wait-Frame $region $transition $false
    Assert-RhwpForeground $app
    if (!(Test-RhwpFocus $app 'DirectEditorInput') -or
        [RhwpAcceptanceInput]::ActiveKeyboardLanguage($app.MainWindowHandle) -ne 0x0412) {
        throw 'The expected Korean editor lost focus before the measured key.'
    }
    $keys = [uint16[]]@($key)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    [RhwpAcceptanceInput]::Press($keys)
    return $transition.Observe($region.sampler, $region.x, $region.y, $clock)
}

function Set-StartCaret {
    Send-TestKey 0x24 # Home
    Send-TestKey 0x27 # Right, past the first digit
    Start-Sleep -Milliseconds 150
}

$exe = (Resolve-Path -LiteralPath $AppPath).ProviderPath
$source = (Resolve-Path -LiteralPath $Fixture).ProviderPath
$evidenceFile = [IO.Path]::GetFullPath($Evidence)
if (Test-Path -LiteralPath $evidenceFile) { throw 'Choose a new evidence path.' }
$null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($evidenceFile))
$profilePath = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'rhwp\WinUI'
if ((Get-Process -Name 'Rhwp.WinUI' -ErrorAction SilentlyContinue) -or
    ((Test-Path -LiteralPath $profilePath) -and @(Get-ChildItem -LiteralPath $profilePath -Force).Count)) {
    throw 'Run with an empty editor profile in a disposable test account.'
}
. (Join-Path $ProbeTools 'NativeGuiProbe.Helpers.ps1')
. (Join-Path $PSScriptRoot 'PhysicalProbeForeground.ps1')
Add-Type -AssemblyName System.Windows.Forms
Add-Type -Path @((Join-Path $ProbeTools 'NativeKeyPaintSampler.cs'), (Join-Path $PSScriptRoot 'ImePaintTransition.cs'))
$copy = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-ime-paint-' + [guid]::NewGuid().ToString('N') + '.hwpx')
$report = [ordered]@{
    status='failed'; context=$Context; trials=@(); requestedTrials=$Trials; os=[Environment]::OSVersion.VersionString
    executableSha256=(Get-FileHash -LiteralPath $exe).Hash; sourceFixtureSha256=(Get-FileHash -LiteralPath $source).Hash
    metric='SendInput to first of two captures matching at least 90 percent of the calibrated changed pixels'
}
$app = $null
$pre = $null
$space = $null
$dpi = [IntPtr]::Zero
try {
    $tips = @(Get-WinUserLanguageList | ForEach-Object { $_.InputMethodTips } | Where-Object { $_ -like '0412:*' } | Sort-Object -Unique)
    if ($tips.Count -ne 1) { throw 'Select one Korean input profile per run in the test account.' }
    $report.configuredKoreanInputTip = $tips[0]
    Copy-Item -LiteralPath $source -Destination $copy
    if (!$TargetText) { $TargetText = if ($Context -eq 'Body') { '【별지 제9호 서식】' } else { '생년월일' } }
    Set-FixtureMarker $copy $TargetText $Context
    $report.markedFixtureSha256 = (Get-FileHash -LiteralPath $copy).Hash
    $dpi = [NativeKeyPaintSampler]::EnterPhysicalCoordinates()
    if ($dpi -eq [IntPtr]::Zero) { throw 'Physical desktop pixels are unavailable.' }
    $app = Start-RhwpProbe $exe $copy
    $window = Wait-RhwpState $app 'the disposable marked HWPX document' { param($root)
        $app.MainWindowTitle.Contains([IO.Path]::GetFileName($copy)) -and (Find-RhwpId $root 'DocumentCanvas')
    } 60
    Set-RhwpForeground $app
    $screen = [Windows.Forms.Screen]::FromHandle($app.MainWindowHandle)
    $report.monitor = $screen.DeviceName
    $report.displayFrequencyHz = [ImePaintTransition]::DisplayFrequency($screen.DeviceName)
    $viewport = (Find-RhwpId $window 'DocumentViewport').Current.BoundingRectangle
    $point = $null
    for ($i = 0; $i -lt 20; $i++) {
        $canvas = Find-RhwpId $window 'DocumentCanvas'
        foreach ($p in (Find-RhwpClass $canvas 'DocumentParagraph')) {
            if ($p.Current.Name -cne $marker -or $p.Current.IsOffscreen) { continue }
            $b = $p.Current.BoundingRectangle
            if ($b.IsEmpty) { continue }
            $x = [int]($b.Left + $b.Width / 2)
            $y = [int]($b.Top + $b.Height / 2)
            if ($viewport.Contains($x, $y)) { $point=@($x,$y); $paragraphId=$p.Current.AutomationId; break }
        }
        if ($point) { break }
        Assert-RhwpForeground $app
        [RhwpAcceptanceInput]::Wheel([int]($viewport.Left + $viewport.Width/2), [int]($viewport.Top + $viewport.Height/2), $app.Id, -120)
        Start-Sleep -Milliseconds 350
    }
    if (!$point -or !$paragraphId) { throw 'The marked paragraph was not visible.' }
    [RhwpAcceptanceInput]::Click($point[0], $point[1], $app.Id)
    $null = Wait-RhwpState $app 'direct input focus on the marked paragraph' { Test-RhwpFocus $app 'DirectEditorInput' }
    if ($ToggleHangul) { Send-TestKey 0xA5; Start-Sleep -Milliseconds 150 }
    Set-StartCaret
    $caret = (Find-RhwpId $window 'DirectEditorInput').Current.BoundingRectangle
    if ($caret.IsEmpty -or $caret.Height -lt 8 -or $caret.Height -gt 70) { throw 'Invalid native caret bounds.' }
    $height = [int][Math]::Ceiling($caret.Height)
    $pre = @{x=[int][Math]::Floor($caret.Left); y=[int][Math]::Floor($caret.Top); width=$height; sampler=$null}
    # Sample the printed '88' suffix past the Hangul and caret. Space alone has no ink.
    $space = @{x=[int]($pre.x + [Math]::Ceiling(1.5 * $height)); y=$pre.y; width=3*$height; sampler=$null}
    foreach ($r in @($pre, $space)) {
        if (!$viewport.Contains($r.x,$r.y) -or !$viewport.Contains($r.x+$r.width-1,$r.y+$height-1)) {
            throw 'The viewport clips a measurement rectangle.'
        }
        $r.sampler = [NativeKeyPaintSampler]::new($app.MainWindowHandle,[uint32]$app.Id,$r.width,$height)
    }
    $report.calibration = @{x=$pre.x; y=$pre.y; preeditWidth=$pre.width; markerX=$space.x; markerWidth=$space.width; height=$height}
    for ($trial=0; $trial -le $Trials; $trial++) {
        if ($trial -eq 0) {
            $initial = Read-Frame $pre
            Send-TestKey 0x47 # G: composing ㅎ
            Start-Sleep -Milliseconds 1500
            $composing = Read-Frame $pre
            $preedit = [ImePaintTransition]::new($initial,$composing,$pre.width,$false)
        } else {
            $sample = [ordered]@{trial=$trial}
            $report.trials += $sample
            $sample.preedit = Measure-Key $pre $preedit 0x47
        }
        Send-TestKey 0x4B # K, then S: 하 then 한
        Send-TestKey 0x53
        if ($trial -eq 0) {
            Start-Sleep -Milliseconds 1500
            $hangul = Read-Frame $pre
            $hangulReady = [ImePaintTransition]::new($composing,$hangul,$pre.width,$false)
            $beforeSpace = Read-Frame $space
            Send-TestKey 0x20
        } else {
            Wait-Frame $pre $hangulReady $true
            $sample.commit = Measure-Key $space $commit 0x20
        }
        Wait-Text $committed
        if ($trial -eq 0) {
            Start-Sleep -Milliseconds 500
            $afterSpace = Read-Frame $space
            $commit = [ImePaintTransition]::new($beforeSpace,$afterSpace,$space.width,$true)
            $report.calibration.bgra32 = @{
                empty=[Convert]::ToBase64String($initial); composingHieut=[Convert]::ToBase64String($composing)
                composingHan=[Convert]::ToBase64String($hangul); beforeSpace=[Convert]::ToBase64String($beforeSpace)
                afterSpace=[Convert]::ToBase64String($afterSpace)
            }
        }
        # Reset only the verified Hangul and space in our disposable fixture.
        Set-StartCaret
        Send-TestKey 0x2E
        Send-TestKey 0x2E
        Wait-Text $marker
        Set-StartCaret
    }
    foreach ($stage in @('preedit','commit')) {
        $values = @($report.trials | ForEach-Object { $_[$stage].FirstMatchingFrameMs } | Sort-Object)
        $report[$stage] = @{count=$values.Count; p50Ms=$values[[int][Math]::Ceiling(0.50*$Trials)-1]; p95Ms=$values[[int][Math]::Ceiling(0.95*$Trials)-1]}
    }
    $report.status = 'passed'
} catch { $report.error=$_.Exception.Message; throw }
finally {
    try {
        foreach ($r in @($pre,$space)) { if ($r -and $r.sampler) { $r.sampler.Dispose() } }
        if ($dpi -ne [IntPtr]::Zero) { [NativeKeyPaintSampler]::RestoreCoordinates($dpi) }
        if ($app -and !(Stop-RhwpProbe $app)) { throw 'The disposable editor did not close cleanly.' }
        if (Test-Path -LiteralPath $copy) { Remove-Item -LiteralPath $copy }
    } catch { $report.status='failed'; $report.cleanupError=$_.Exception.Message; throw }
    finally { [IO.File]::WriteAllText($evidenceFile, ($report | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false)) }
}
