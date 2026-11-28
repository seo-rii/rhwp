[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $AppPath,

    [Parameter(Mandatory)]
    [string] $Evidence,

    [ValidateRange(1, 60)]
    [int] $ProfileWaitSeconds = 15,

    [string] $CellFixture,

    [switch] $ProvisionRunnerKorean,

    [switch] $MeasureCommitLatency,

    [switch] $VerifyStableToolbar
)

$ErrorActionPreference = 'Stop'

$result = [ordered] @{
    status = 'in-progress'
    sourceRevision = $env:RHWP_APP_SOURCE
    provisioningRequested = [bool]$ProvisionRunnerKorean
    lastCheck = 'interactive Windows PowerShell prerequisites'
    windowsReferencePassed = $false
    koreanIMETested = $false
    nestedCell = [ordered] @{ status = $(if ($CellFixture) { 'not-reached' } else { 'not-requested' }) }
}
$originalLanguages = $null
$originalDefault = ''
$restoreLanguages = $false
$restoreDefault = $false
$app = $null
$fixture = $null
$fixtureCopy = $null

# Dubeolsik positions G K S R M F produce 한글. The space ends composition.
$noPump = { return }
$phrase = [UInt16[]]@(0x47, 0x4B, 0x53, 0x52, 0x4D, 0x46, 0x20)

function Get-KoreanInputTips($languages) {
    foreach ($language in $languages) {
        $language.InputMethodTips | Where-Object { $_ -match '^0412:' }
    }
}

function Get-InputOverrideTip {
    $current = Get-WinDefaultInputMethodOverride
    if ($null -eq $current) { return '' }
    if ($current -is [string]) { return $current }
    if ($current.PSObject.Properties['InputMethodTip']) { return [string]$current.InputMethodTip }
    throw 'Windows returned an unrecognized default input override. Settings were left alone.'
}

function Stop-Blocked([string] $reason) {
    $result.status = 'blocked'
    throw $reason
}

function Select-KoreanInput([IntPtr] $target, [scriptblock] $pump) {
    $start = [DateTime]::UtcNow
    $deadline = $start.AddSeconds($ProfileWaitSeconds)
    $nextSwitch = $start
    $attempts = 0
    do {
        & $pump
        if ([RhwpAcceptanceInput]::GetForegroundWindow() -eq $target) {
            if ([RhwpAcceptanceInput]::ActiveKeyboardLanguage($target) -eq 0x0412) { break }
            if ($ProvisionRunnerKorean -and $attempts -lt 4 -and [DateTime]::UtcNow -ge $nextSwitch) {
                [RhwpAcceptanceInput]::Press([UInt16[]]@(0x5B, 0x20)) # Win+Space
                $attempts++
                $nextSwitch = [DateTime]::UtcNow.AddMilliseconds(1250)
            }
        }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)

    return @{
        foreground = [RhwpAcceptanceInput]::GetForegroundWindow() -eq $target
        language = [RhwpAcceptanceInput]::ActiveKeyboardLanguage($target)
        winSpaceAttempts = $attempts
    }
}

function Send-KoreanKeys([IntPtr] $target, [UInt16[]] $keys, [Diagnostics.Stopwatch] $clock) {
    if ([RhwpAcceptanceInput]::GetForegroundWindow() -ne $target) {
        throw 'The expected test window lost the foreground. Input was withheld.'
    }
    if ([RhwpAcceptanceInput]::ActiveKeyboardLanguage($target) -ne 0x0412) {
        Stop-Blocked 'The target lost its active Korean input profile. Input was withheld.'
    }
    if ($clock) { $clock.Start() }
    [RhwpAcceptanceInput]::Press($keys)
}

function Send-KoreanPhrase([IntPtr] $target, [scriptblock] $pump, [Diagnostics.Stopwatch] $finalSpaceClock) {
    for ($index = 0; $index -lt $phrase.Length; $index++) {
        if ($finalSpaceClock -and $index -eq $phrase.Length - 1) {
            Send-KoreanKeys $target @($phrase[$index]) $finalSpaceClock
            return
        }
        Send-KoreanKeys $target @($phrase[$index])
        Start-Sleep -Milliseconds 65
        & $pump
    }
}

function Read-WindowsReference($textbox) {
    $deadline = [DateTime]::UtcNow.AddSeconds(4)
    do {
        [System.Windows.Forms.Application]::DoEvents()
        $observed = $textbox.Text.TrimEnd()
        if ($observed -ceq '한글' -or $observed -ceq 'gksrmf') { break }
        Start-Sleep -Milliseconds 85
    } while ([DateTime]::UtcNow -lt $deadline)
    return $textbox.Text
}

function Test-WindowsKoreanReference {
    Add-Type -AssemblyName System.Windows.Forms
    $form = [System.Windows.Forms.Form]::new()
    $textbox = [System.Windows.Forms.TextBox]::new()
    $pump = { [System.Windows.Forms.Application]::DoEvents() }
    try {
        $form.Text = 'RHWP Windows Korean IME reference'
        $form.TopMost = $true
        $textbox.Dock = [System.Windows.Forms.DockStyle]::Top
        $form.Controls.Add($textbox)
        $form.Show()
        $form.Activate()
        [void]$textbox.Focus()
        & $pump
        [void][RhwpAcceptanceInput]::SetForegroundWindow($form.Handle)
        $layout = Select-KoreanInput $form.Handle $pump
        $result.referenceLayout = $layout
        if (-not $layout.foreground -or $layout.language -ne 0x0412 -or -not $textbox.Focused) {
            Stop-Blocked 'The WinForms reference could not obtain an active Korean input profile and text focus.'
        }

        Send-KoreanPhrase $form.Handle $pump
        $result.referenceInitialText = Read-WindowsReference $textbox
        if ($ProvisionRunnerKorean -and $result.referenceInitialText.TrimEnd() -ceq 'gksrmf') {
            # Reset only the disposable WinForms control between physical input trials.
            $textbox.Clear()
            & $pump
            if ($textbox.Text.Length -ne 0) { throw 'Could not clear the isolated WinForms reference textbox.' }
            Send-KoreanKeys $form.Handle @(0xA5) # Right Alt on the Korean 101-key Type 1 layout
            $result.referenceRightAltSent = $true
            Start-Sleep -Milliseconds 200
            & $pump
            Send-KoreanPhrase $form.Handle $pump
        }

        $result.referenceFinalText = Read-WindowsReference $textbox
        if ($result.referenceFinalText.TrimEnd() -cne '한글') {
            Stop-Blocked 'The WinForms reference did not commit the expected Dubeolsik text with the active profile.'
        }
        $result.windowsReferencePassed = $true
    }
    finally {
        $form.Close()
        $form.Dispose()
        & $pump
    }
}

function Send-RhwpHangulToggle($app) {
    if (-not (Test-RhwpFocus $app 'DirectEditorInput')) {
        throw 'The native editor lost keyboard focus before changing IME mode.'
    }
    Send-KoreanKeys $app.MainWindowHandle @(0xA5) # Physical Right Alt
    Start-Sleep -Milliseconds 235
    $null = Wait-RhwpState $app 'native editor retains focus after Hangul mode toggle' {
        Test-RhwpFocus $app 'DirectEditorInput'
    } 3
}

function Read-RhwpTypingText($window, [string] $paragraphId) {
    if (-not $paragraphId) {
        Read-RhwpParagraphs $window
        return
    }
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if (-not $canvas) { return }
    $address = $paragraphId -creplace '^paragraph:r[0-9]+:', 'paragraph:'
    foreach ($paragraph in (Find-RhwpClass $canvas 'DocumentParagraph')) {
        $candidate = $paragraph.Current.AutomationId -creplace '^paragraph:r[0-9]+:', 'paragraph:'
        if ($candidate -ceq $address) { $paragraph.Current.Name }
    }
}

function Get-RhwpTypingText($app, [string] $paragraphId) {
    $app.Refresh()
    if (-not $app.HasExited -and $app.MainWindowHandle -ne [IntPtr]::Zero) {
        $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
        Read-RhwpTypingText $window $paragraphId
    }
}

function Measure-KoreanCommit($app, $measurement, [Diagnostics.Stopwatch] $clock,
        [string] $expected, [string] $latin, [string] $paragraphId) {
    $measurement.intervalRequestedMs = 8
    $measurement.observation = 'first exact committed UI Automation text after physical final Space'
    $measurement.sampleCount = 0
    $measurement.maxPollStartGapMs = 0
    # Include the actual final Space in the exact body string. Without this,
    # UI Automation may already show the complete composition before Space.
    if (-not $paragraphId) {
        $expected += ' '
        $latin += ' '
    }
    $previous = $null
    while ($clock.ElapsedMilliseconds -lt 15000) {
        $started = $clock.Elapsed.TotalMilliseconds
        if ($null -ne $previous) {
            $measurement.maxPollStartGapMs = [Math]::Round([Math]::Max($measurement.maxPollStartGapMs, $started - $previous), 2)
        }
        $previous = $started
        $measurement.sampleCount++
        try {
            $actual = @(Get-RhwpTypingText $app $paragraphId)
            if ($app.HasExited) { throw 'RHWP exited before the IME measurement completed.' }
            if ($app.MainWindowTitle.Contains(' * ')) {
                if ($actual -ccontains $expected) {
                    $measurement.firstExactKoreanMs = [Math]::Round($clock.Elapsed.TotalMilliseconds, 2)
                    return
                }
                if ($actual -ccontains $latin) {
                    $measurement.firstExactLatinMs = [Math]::Round($clock.Elapsed.TotalMilliseconds, 2)
                    return
                }
            }
        }
        catch [System.Windows.Automation.ElementNotAvailableException] {
            # The previous revision's paragraph peers may retire during lookup.
        }
        Start-Sleep -Milliseconds $measurement.intervalRequestedMs
    }
    throw 'Timed out waiting for exact text after the physically dispatched Space.'
}

function Read-ToolbarField([IntPtr] $handle, [string] $id) {
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
    $item = Find-RhwpId $window $id
    if (-not $item) { throw "The previously visible toolbar field disappeared: $id" }
    return [ordered] @{
        enabled = $item.Current.IsEnabled
        visible = -not $item.Current.IsOffscreen
        bounds = $item.Current.BoundingRectangle.ToString()
    }
}

function Set-ToolbarProbeWidth([IntPtr] $handle) {
    if (-not ('RhwpImeToolbarWindow' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class RhwpImeToolbarWindow
{
    [DllImport("user32.dll", ExactSpelling = true)]
    public static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int left, int top,
        int width, int height, uint flags);
}
'@
    }
    # Keep the primary formatting cluster inside the hosted desktop even if the
    # right side of this disposable test window extends past the desktop edge.
    if ([RhwpImeToolbarWindow]::SetWindowPos($handle, [IntPtr]::Zero, 0, 0, 1440, 700, 0x0014)) {
        Start-Sleep -Milliseconds 350
    }
}

function Confirm-RhwpKoreanTyping($app, $record, [string] $expected, [string] $originalText, [string] $paragraphId) {
    $latin = ('gksrmf gksrmf ' + $originalText).TrimEnd()
    $record.expectedText = $expected
    $record.editorRightAltSent = $false
    if ($result.referenceRightAltSent -eq $true) {
        # Windows started in Latin in both controls on the hosted runner.
        Send-RhwpHangulToggle $app
        $record.editorRightAltSent = $true
    }

    for ($attempt = 1; $attempt -le 2; $attempt++) {
        if (-not (Test-RhwpFocus $app 'DirectEditorInput')) {
            throw 'The document input does not own keyboard focus before IME typing.'
        }
        if ($VerifyStableToolbar) {
            $top = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            $format = Find-RhwpId $top 'FormattingFontSize'
            $fieldId = if ($format -and -not $format.Current.IsOffscreen) { 'FormattingFontSize' } else { 'NewDocument' }
            $before = Read-ToolbarField $app.MainWindowHandle $fieldId
            if (-not $before.enabled -or -not $before.visible) { throw 'The formatting field did not settle before typing.' }
            $observations = [System.Collections.Generic.List[object]]::new()
            $capture = { $observations.Add((Read-ToolbarField $app.MainWindowHandle $fieldId)) }
            Send-KoreanPhrase $app.MainWindowHandle $capture
            $record.toolbarDuringPreedit = [ordered] @{ automationId = $fieldId; before = $before; samples = $observations.ToArray() }
            $changed = @($observations | Where-Object { -not $_.enabled -or -not $_.visible -or $_.bounds -ne $before.bounds })
            if ($changed.Count -gt 0) { throw 'The visible toolbar field changed enabled state or bounds during Korean composition.' }
        }
        else {
            Send-KoreanPhrase $app.MainWindowHandle $noPump
        }
        $clock = if ($MeasureCommitLatency) { [Diagnostics.Stopwatch]::new() }
        Send-KoreanPhrase $app.MainWindowHandle $noPump $clock

        try {
            if ($clock) {
                $measurement = [ordered] @{ attempt = $attempt }
                $record.commitTiming = @($record.commitTiming | Where-Object { $null -ne $_ }) + @($measurement)
                Measure-KoreanCommit $app $measurement $clock $expected $latin $paragraphId
            }
            else {
                $null = Wait-RhwpState $app 'exact Hangul or known Latin scan-code text in the native paragraph' {
                    param($window)
                    if (-not $app.MainWindowTitle.Contains(' * ')) { return $false }
                    $observed = @(Read-RhwpTypingText $window $paragraphId | ForEach-Object { $_.TrimEnd() })
                    return $observed -ccontains $expected -or $observed -ccontains $latin
                } 15
            }
        }
        finally {
            $record.observedParagraphs = @(Get-RhwpTypingText $app $paragraphId)
        }
        $normalized = @($record.observedParagraphs | ForEach-Object { $_.TrimEnd() })
        if ($normalized -ccontains $expected) {
            $record.committedText = $expected
            return
        }
        if ($attempt -ne 1 -or -not $ProvisionRunnerKorean -or $normalized -cnotcontains $latin) {
            throw 'The native paragraph did not commit the exact Korean text after physical input.'
        }

        # Remove only the exact ASCII prefix that this probe just inserted.
        # In a blank document, require the trailing space too before erasing.
        $ascii = 'gksrmf gksrmf '
        $rawLatin = $ascii + $originalText
        if ($record.observedParagraphs -cnotcontains $rawLatin) {
            throw 'The raw Latin trial differed from the exact scratch text. Retry was withheld.'
        }
        $record.firstLatinAttempt = $rawLatin
        $record.retryRemovedCharacters = $ascii.Length
        if (-not (Test-RhwpFocus $app 'DirectEditorInput')) {
            throw 'The native editor lost keyboard focus before Latin trial cleanup.'
        }
        for ($character = 0; $character -lt $ascii.Length; $character++) {
            Send-KoreanKeys $app.MainWindowHandle @(0x08) # Backspace
            Start-Sleep -Milliseconds 85
        }
        $null = Wait-RhwpState $app 'restore exact original text before Korean IME retry' {
            param($window)
            $restored = @(Read-RhwpTypingText $window $paragraphId)
            if ($paragraphId) { return $restored.Count -eq 1 -and $restored[0] -ceq $originalText }
            return $restored.Count -eq 1 -and $restored[0] -ceq '빈 문단'
        } 8
        $record.restoredBeforeRetry = $true
        Send-RhwpHangulToggle $app
        $record.retryRightAltSent = $true
    }
}

function Get-NestedFixtureDepths([string] $path, [string] $label) {
    Add-Type -AssemblyName 'System.IO.Compression'
    Add-Type -AssemblyName 'System.IO.Compression.FileSystem'
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $section = $zip.GetEntry('Contents/section0.xml')
        if (-not $section -or $section.Length -gt 4000000) { throw 'The HWPX fixture section is absent or too large.' }
        $settings = [System.Xml.XmlReaderSettings]::new()
        $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
        $settings.MaxCharactersInDocument = 4000000
        $stream = $section.Open()
        try {
            $reader = [System.Xml.XmlReader]::Create($stream, $settings)
            try {
                $xml = [System.Xml.XmlDocument]::new()
                $xml.Load($reader)
                foreach ($text in $xml.SelectNodes("//*[local-name()='t']")) {
                    if ($text.InnerText -ceq $label) {
                        $text.SelectNodes("ancestor::*[local-name()='tc']").Count
                    }
                }
            }
            finally { $reader.Dispose() }
        }
        finally { $stream.Dispose() }
    }
    finally { $zip.Dispose() }
}

function Find-NestedCellTarget($window, [string] $label) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    $viewport = Find-RhwpId $window 'DocumentViewport'
    if (-not $canvas -or -not $viewport) { return }

    $bounds = $viewport.Current.BoundingRectangle
    foreach ($candidate in (Find-RhwpClass $canvas 'DocumentParagraph')) {
        if ($candidate.Current.Name -cne $label -or $candidate.Current.IsOffscreen) { continue }
        $rect = $candidate.Current.BoundingRectangle
        $left = [Math]::Max($rect.Left, $bounds.Left + 4)
        $right = [Math]::Min($rect.Right, $bounds.Right - 18)
        $top = [Math]::Max($rect.Top, $bounds.Top + 4)
        $bottom = [Math]::Min($rect.Bottom, $bounds.Bottom - 6)
        if ($rect.IsEmpty -or $right - $left -lt 6 -or $bottom - $top -lt 12) { continue }
        $id = $candidate.Current.AutomationId
        if ($id) {
            return [PSCustomObject]@{
                AutomationId = $id
                Rect = $rect.ToString()
                X = [int]($left + [Math]::Min(20, ($right - $left) / 3))
                Y = [int](($top + $bottom) / 2)
            }
        }
    }
}

function Find-VisibleFixtureLabel($app, $window, [string] $label, $record) {
    $record.wheelNotches = 0
    for ($step = 0; $step -le 16; $step++) {
        Assert-RhwpForeground $app
        $target = Find-NestedCellTarget $window $label
        if ($target) { return $target }
        if ($step -eq 16) { break }

        $viewport = Find-RhwpId $window 'DocumentViewport'
        $bounds = $viewport.Current.BoundingRectangle
        if ($bounds.IsEmpty -or $bounds.Width -lt 45 -or $bounds.Height -lt 45) {
            throw 'The document viewport lacks a guarded wheel target.'
        }
        [RhwpAcceptanceInput]::Wheel([int]($bounds.Left + $bounds.Width / 2),
            [int]($bounds.Top + $bounds.Height / 2), $app.Id, -120)
        $record.wheelNotches++
        Start-Sleep -Milliseconds 430
        $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    }
    $record.visibleParagraphs = @(Read-RhwpParagraphs $window)
    throw 'No visible exact nested-cell label was available inside the document viewport.'
}

try {
    . (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
    $result.lastCheck = 'Korean input profile is installed and configured'
    if ($ProvisionRunnerKorean) {
        if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
            Stop-Blocked 'ProvisionRunnerKorean is reserved for disposable GitHub-hosted runners.'
        }

        try {
            $originalLanguages = Get-WinUserLanguageList
            $originalDefault = Get-InputOverrideTip
            $result.originalDefaultInputTip = $originalDefault
            $result.originalLanguageTags = @($originalLanguages | ForEach-Object { $_.LanguageTag })
            if ($result.originalLanguageTags.Count -eq 0) {
                Stop-Blocked 'Windows returned an empty language list. Settings were left alone.'
            }

            $workingLanguages = Get-WinUserLanguageList
            $tips = @(Get-KoreanInputTips $workingLanguages)
            if ($tips.Count -eq 0) {
                $koreanDefaults = New-WinUserLanguageList -Language 'ko-KR'
                $tips = @(Get-KoreanInputTips $koreanDefaults)
                if ($tips.Count -eq 0) { Stop-Blocked 'Windows did not expose a default Korean input profile.' }

                $koreanLanguage = $workingLanguages | Where-Object { $_.LanguageTag -eq 'ko-KR' } | Select-Object -First 1
                if ($koreanLanguage) {
                    foreach ($tip in $tips) { $koreanLanguage.InputMethodTips.Add($tip) }
                }
                else { $workingLanguages.Add('ko-KR') }

                $restoreLanguages = $true
                $restoreDefault = $true
                Set-WinUserLanguageList -LanguageList $workingLanguages -Force
            }

            $configuredTips = @(Get-KoreanInputTips (Get-WinUserLanguageList))
            if ($configuredTips.Count -eq 0) { Stop-Blocked 'Windows did not retain a configured Korean input profile.' }
            $result.provisionedInputTip = $configuredTips[0]
            if ($originalDefault -cne $result.provisionedInputTip) {
                $restoreDefault = $true
                Set-WinDefaultInputMethodOverride -InputTip $result.provisionedInputTip
            }
        }
        catch {
            Stop-Blocked ('Could not configure the runner Korean input profile. ' + $_.Exception.Message)
        }
    }

    $result.configuredKoreanTips = @(Get-KoreanInputTips (Get-WinUserLanguageList))
    if ($result.configuredKoreanTips.Count -eq 0) {
        Stop-Blocked 'Configure the Korean Microsoft IME for the test account.'
    }

    $exe = (Resolve-Path -LiteralPath $AppPath).Path
    $result.executableSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash
    $result.lastCheck = 'WinForms reference commits Hangul from physical Dubeolsik keys'
    Test-WindowsKoreanReference

    $app = Start-RhwpProbe $exe
    $result.lastCheck = 'blank native document available'
    $window = Wait-RhwpState $app $result.lastCheck {
        param($window)
        $app.MainWindowTitle.StartsWith('새 문서', [StringComparison]::Ordinal) -and
            (Find-RhwpId $window 'DocumentCanvas')
    } 90
    Set-RhwpForeground $app
    if ($VerifyStableToolbar) { Set-ToolbarProbeWidth $app.MainWindowHandle }
    (Find-RhwpId $window 'DocumentCanvas').SetFocus()
    $null = Wait-RhwpState $app 'blank document canvas focus' { Test-RhwpFocus $app 'DocumentCanvas' }
    Send-RhwpKeys $app @(0x71) # F2
    $null = Wait-RhwpState $app 'native editor input focus' { Test-RhwpFocus $app 'DirectEditorInput' }

    $result.lastCheck = 'target editor thread uses Korean input locale 0412'
    $layout = Select-KoreanInput $app.MainWindowHandle $noPump
    $result.editorLayout = $layout
    if (-not $layout.foreground -or $layout.language -ne 0x0412) {
        Stop-Blocked 'The RHWP input thread could not obtain the active Korean input profile.'
    }
    $null = Wait-RhwpState $app 'native editor input still focused' { Test-RhwpFocus $app 'DirectEditorInput' }

    $result.lastCheck = 'two consecutive physical Dubeolsik phrases commit in the native document'
    Confirm-RhwpKoreanTyping $app $result '한글 한글' '' ''
    $result.koreanIMETested = $true

    if ($CellFixture) {
        $result.nestedCell.status = 'in-progress'
        $result.lastCheck = 'close blank document and open disposable nested-cell fixture'
        $bodyApp = $app
        $app = $null
        $result.closedBlankDocumentCleanly = Stop-RhwpProbe $bodyApp
        if (-not $result.closedBlankDocumentCleanly) { throw 'The blank document did not close cleanly.' }

        $fixture = (Resolve-Path -LiteralPath $CellFixture).Path
        $result.nestedCell.fixtureSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $fixture).Hash
        $fixtureCopy = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-korean-cell-' + [guid]::NewGuid().ToString('N') + '.hwpx')
        Copy-Item -LiteralPath $fixture -Destination $fixtureCopy
        $label = '생년월일'
        $expected = '한글 한글 ' + $label
        $result.nestedCell.originalText = $label
        $result.lastCheck = 'prove that all occurrences of the target label are in nested HWPX XML cells'
        $depths = @(Get-NestedFixtureDepths $fixtureCopy $label)
        $result.nestedCell.xmlCellDepths = $depths
        if ($depths.Count -eq 0 -or @($depths | Where-Object { $_ -lt 2 }).Count -ne 0) {
            throw 'The fixture does not identify the exact label exclusively inside nested cells.'
        }
        $app = Start-RhwpProbe $exe $fixtureCopy

        $result.lastCheck = 'open and paint the nested-cell HWPX'
        $window = Wait-RhwpState $app $result.lastCheck {
            param($window)
            $status = Find-RhwpId $window 'DocumentStatus'
            $app.MainWindowTitle.Contains([IO.Path]::GetFileName($fixtureCopy)) -and
                (-not $status -or [string]::IsNullOrWhiteSpace($status.Current.Name)) -and
                (Find-RhwpId $window 'DocumentViewport') -and
                (Find-RhwpId $window 'DocumentCanvas')
        } 60
        Set-RhwpForeground $app
        $windowPattern = $null
        if ($window.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern, [ref]$windowPattern) -and
            $windowPattern.Current.CanMaximize) {
            $windowPattern.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
            Start-Sleep -Milliseconds 600
            $result.nestedCell.probeMaximizedWindow = $true
        }
        $result.lastCheck = 'find the exact nested-cell label in the visible document area'
        $point = Find-VisibleFixtureLabel $app $window $label $result.nestedCell
        $result.nestedCell.paragraphAutomationId = $point.AutomationId
        $result.nestedCell.clickCoordinates = @($point.X, $point.Y)
        $result.nestedCell.targetRectangle = $point.Rect
        Assert-RhwpForeground $app
        [RhwpAcceptanceInput]::Click($point.X, $point.Y, $app.Id)
        $null = Wait-RhwpState $app 'nested cell native editor input focus' { Test-RhwpFocus $app 'DirectEditorInput' } 12

        $result.lastCheck = 'nested-cell editor thread uses Korean input locale 0412'
        $layout = Select-KoreanInput $app.MainWindowHandle $noPump
        $result.nestedCell.editorLayout = $layout
        if (-not $layout.foreground -or $layout.language -ne 0x0412) {
            $result.nestedCell.status = 'blocked'
            Stop-Blocked 'The nested-cell editor thread could not obtain the active Korean input profile.'
        }
        $null = Wait-RhwpState $app 'nested cell still focused after profile selection' { Test-RhwpFocus $app 'DirectEditorInput' }

        $result.lastCheck = 'two consecutive Dubeolsik phrases commit before original text in the same nested cell'
        Send-KoreanKeys $app.MainWindowHandle @(0x24) # Home
        Start-Sleep -Milliseconds 140
        try {
            Confirm-RhwpKoreanTyping $app $result.nestedCell $expected $label $point.AutomationId
        }
        catch {
            $failedWindow = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            $canvas = Find-RhwpId $failedWindow 'DocumentCanvas'
            $result.nestedCell.observedDocumentParagraphs = @((Find-RhwpClass $canvas 'DocumentParagraph') |
                ForEach-Object { [PSCustomObject]@{ Id = $_.Current.AutomationId; Text = $_.Current.Name } })
            throw
        }
        $result.nestedCell.status = 'passed'
    }
    $result.status = 'passed'
    Write-Output 'Windows and RHWP committed Hangul through the Korean IME from scan-code input.'
}
catch {
    $result.error = $_.Exception.Message
    if ($result.status -ne 'blocked') { $result.status = 'failed' }
    if ($result.nestedCell.status -eq 'in-progress') { $result.nestedCell.status = $result.status }
    Write-Warning $result.error
}
finally {
    try {
        if ($app) {
            $result.closedCleanly = Stop-RhwpProbe $app
            if ($result.closedCleanly -ne $true) {
                $result.status = 'failed'
                $result.closeError = 'The RHWP test window did not close cleanly.'
            }
        }
    }
    catch {
        $result.status = 'failed'
        $result.closeError = $_.Exception.Message
    }

    if ($fixtureCopy) {
        try {
            if (Test-Path -LiteralPath $fixtureCopy) { Remove-Item -LiteralPath $fixtureCopy }
            $result.nestedCell.originalFixtureUnchanged = (Get-FileHash -Algorithm SHA256 -LiteralPath $fixture).Hash -eq $result.nestedCell.fixtureSha256
            if (-not $result.nestedCell.originalFixtureUnchanged) { throw 'The original HWPX fixture changed.' }
        }
        catch {
            $result.status = 'failed'
            $result.nestedCell.fixtureCleanupError = $_.Exception.Message
        }
    }

    if ($restoreLanguages) {
        try {
            Set-WinUserLanguageList -LanguageList $originalLanguages -Force
            $result.restoredUserLanguages = $true
        }
        catch {
            $result.status = 'failed'
            $result.languageRestoreError = $_.Exception.Message
        }
    }

    if ($restoreDefault) {
        try {
            if ($originalDefault) { Set-WinDefaultInputMethodOverride -InputTip $originalDefault }
            else { Set-WinDefaultInputMethodOverride }
            $result.restoredDefaultInput = (Get-InputOverrideTip) -ceq $originalDefault
            if (-not $result.restoredDefaultInput) { throw 'The restored default input override differed.' }
        }
        catch {
            $result.status = 'failed'
            $result.defaultRestoreError = $_.Exception.Message
        }
    }
    $destination = [System.IO.Path]::GetFullPath($Evidence)
    [void][System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($destination))
    [System.IO.File]::WriteAllText($destination, ($result | ConvertTo-Json -Depth 6), [System.Text.UTF8Encoding]::new($false))
}

if ($result.status -eq 'blocked') { exit 2 }
if ($result.status -ne 'passed') { exit 1 }
