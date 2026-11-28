[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence,
    [string] $Helpers = (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
)

$ErrorActionPreference = 'Stop'
. $Helpers
Add-Type -AssemblyName System.Windows.Forms
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Run the physical clipboard probe on a disposable Windows desktop.'
}
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') {
    throw 'Run powershell.exe with -Sta for clipboard access.'
}

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$document = (Resolve-Path -LiteralPath $Fixture).Path
$fileName = [IO.Path]::GetFileName($document)
$hash = (Get-FileHash -LiteralPath $document -Algorithm SHA256).Hash
$doubleClickTime = [System.Windows.Forms.SystemInformation]::DoubleClickTime
$clickGap = [int][Math]::Min(70, $doubleClickTime / 4)
$result = [ordered]@{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
    fixtureSha256 = $hash
    clickGapMs = $clickGap
    checks = [System.Collections.Generic.List[object]]::new()
}
$app = $null

function Find-TextPoint($window, [string] $text) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    $viewport = Find-RhwpId $window 'DocumentViewport'
    if (-not $canvas -or -not $viewport) { return }
    $visible = [System.Windows.Rect]::Intersect($viewport.Current.BoundingRectangle, $window.Current.BoundingRectangle)
    foreach ($paragraph in Find-RhwpClass $canvas 'DocumentParagraph') {
        if ($paragraph.Current.Name -cne $text -or $paragraph.Current.IsOffscreen) { continue }
        $bounds = $paragraph.Current.BoundingRectangle
        $clip = [System.Windows.Rect]::Intersect($visible, $bounds)
        if ($clip.IsEmpty -or $bounds.Left -lt $clip.Left -or $clip.Width -lt 12 -or $clip.Height -lt 6) { continue }
        # Both fixture paragraphs begin with two full-width Hangul syllables.
        # Click within the first glyph rather than the center of the whole line.
        return [PSCustomObject]@{
            x = [int]($clip.Left + [Math]::Min(9, $clip.Width / 8))
            y = [int]($clip.Top + $clip.Height / 2)
            automationId = $paragraph.Current.AutomationId
        }
    }
}

function Test-PhysicalSelection($process, $case) {
    $window = Wait-RhwpState $process "visible $($case.area) paragraph" {
        param($w)
        $null -ne (Find-TextPoint $w $case.paragraph)
    } 20
    $point = Find-TextPoint $window $case.paragraph
    $sentinel = 'rhwp-before-text-unit-selection-' + [Guid]::NewGuid().ToString('N')
    [System.Windows.Forms.Clipboard]::SetText($sentinel)
    try {
        Start-Sleep -Milliseconds ($doubleClickTime + 150)
        for ($index = 0; $index -lt $case.clicks; $index++) {
            if ($index -gt 0) { Start-Sleep -Milliseconds $clickGap }
            Assert-RhwpForeground $process
            [RhwpAcceptanceInput]::Click($point.x, $point.y, $process.Id)
        }
        $null = Wait-RhwpState $process 'keyboard focus on the Native document input' {
            Test-RhwpFocus $process 'DirectEditorInput'
        } 10
        Send-RhwpKeys $process @(0x11, 0x43)
        $deadline = [DateTime]::UtcNow.AddSeconds(6)
        do {
            Start-Sleep -Milliseconds 100
            $copied = [System.Windows.Forms.Clipboard]::GetText()
        } while ($copied -ceq $sentinel -and [DateTime]::UtcNow -lt $deadline)
        $process.Refresh()
        $clean = $process.MainWindowTitle.Contains($fileName) -and -not $process.MainWindowTitle.Contains(' * ')
        $observed = if ($copied -cne $sentinel) { $copied } else { $null }
        $result.checks.Add([ordered]@{
            area = $case.area
            clickCount = $case.clicks
            point = $point
            expected = $case.expected
            copied = $observed
            clean = $clean
        })
        if ($copied -cne $case.expected -or -not $clean) {
            throw "The $($case.area) $($case.clicks)-click + Ctrl+C probe did not copy the expected text on a clean document."
        }
    }
    finally { [System.Windows.Forms.Clipboard]::Clear() }
}

try {
    $app = Start-RhwpProbe $exe $document
    $window = Wait-RhwpState $app 'the clean HWPX fixture and canvas' {
        param($w)
        $status = Find-RhwpId $w 'DocumentStatus'
        $app.MainWindowTitle.Contains($fileName) -and -not $app.MainWindowTitle.Contains(' * ') -and
            $status -and [string]::IsNullOrEmpty($status.Current.Name) -and (Find-RhwpId $w 'DocumentCanvas')
    } 35
    $visual = $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
    if ($visual.Current.CanMaximize) {
        $visual.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
    }
    $app.Refresh()
    $module = $app.Modules | Where-Object ModuleName -eq 'rhwp_native_ffi.dll' | Select-Object -First 1
    if (-not $module) { throw 'The standalone GUI did not load its embedded Native DLL.' }
    $result.nativeDllSha256 = (Get-FileHash -LiteralPath $module.FileName -Algorithm SHA256).Hash
    Set-RhwpForeground $app
    $body = '안녕 새 문장! 다음 문장.'
    $cell = '서울 셀 문장! 다음.'
    foreach ($case in @(
        @{ area = 'body'; paragraph = $body; clicks = 2; expected = '안녕' },
        @{ area = 'body'; paragraph = $body; clicks = 3; expected = '안녕 새 문장!' },
        @{ area = 'nestedCell'; paragraph = $cell; clicks = 2; expected = '서울' },
        @{ area = 'nestedCell'; paragraph = $cell; clicks = 3; expected = '서울 셀 문장!' }
    )) {
        Test-PhysicalSelection $app $case
    }
    $result.fixtureUnchanged = (Get-FileHash -LiteralPath $document -Algorithm SHA256).Hash -ceq $hash
    if (-not $result.fixtureUnchanged) { throw 'The text selection fixture changed on disk.' }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    try {
        if ($app) { $result.closed = Stop-RhwpProbe $app }
    }
    finally { Write-RhwpEvidence $Evidence $result }
}
