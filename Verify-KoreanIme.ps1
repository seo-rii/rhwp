[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $AppPath,

    [Parameter(Mandatory)]
    [string] $Evidence,

    [ValidateRange(1, 60)]
    [int] $ProfileWaitSeconds = 15,

    [string] $CellFixture,

    [switch] $ProvisionRunnerKorean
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

function Send-KoreanKeys([IntPtr] $target, [UInt16[]] $keys) {
    if ([RhwpAcceptanceInput]::GetForegroundWindow() -ne $target) {
        throw 'The expected test window lost the foreground. Input was withheld.'
    }
    if ([RhwpAcceptanceInput]::ActiveKeyboardLanguage($target) -ne 0x0412) {
        Stop-Blocked 'The target lost its active Korean input profile. Input was withheld.'
    }
    [RhwpAcceptanceInput]::Press($keys)
}

function Send-KoreanPhrase([IntPtr] $target, [scriptblock] $pump) {
    foreach ($key in $phrase) {
        Send-KoreanKeys $target @($key)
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

function Set-RhwpInitialHangulMode($app) {
    if ($result.referenceRightAltSent -ne $true) { return $false }

    # The hosted runner started in Latin in both controls. The WinForms toggle
    # does not carry over to the new WinUI edit control on that runner.
    if (-not (Test-RhwpFocus $app 'DirectEditorInput')) {
        throw 'The native editor lost keyboard focus before changing IME mode.'
    }
    Send-KoreanKeys $app.MainWindowHandle @(0xA5) # Physical Right Alt
    Start-Sleep -Milliseconds 235
    $null = Wait-RhwpState $app 'native editor retains focus after Hangul mode toggle' {
        Test-RhwpFocus $app 'DirectEditorInput'
    } 3
    return $true
}

function Find-NestedCellTarget($window, [string] $label) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if (-not $canvas) { return }

    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    foreach ($candidate in (Find-RhwpClass $canvas 'DocumentParagraph')) {
        if ($candidate.Current.Name -cne $label -or $candidate.Current.IsOffscreen) { continue }
        $rect = $candidate.Current.BoundingRectangle
        if ($rect.IsEmpty -or $rect.Width -lt 6 -or $rect.Height -lt 6) { continue }

        $depth = 0
        $ancestor = $walker.GetParent($candidate)
        while ($ancestor -and $ancestor.Current.AutomationId -ne 'DocumentCanvas') {
            if ($ancestor.Current.ClassName -eq 'DocumentCell') { $depth++ }
            $ancestor = $walker.GetParent($ancestor)
        }
        if ($depth -ge 2) {
            return [PSCustomObject]@{
                Depth = $depth
                X = [int]($rect.Left + [Math]::Min(3, $rect.Width / 4))
                Y = [int]($rect.Top + $rect.Height / 2)
            }
        }
    }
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

    $result.lastCheck = 'set the native document IME mode for the new editor control'
    $result.editorRightAltSent = Set-RhwpInitialHangulMode $app
    $result.lastCheck = 'two consecutive physical Dubeolsik phrases commit in the native document'
    Send-KoreanPhrase $app.MainWindowHandle $noPump
    Send-KoreanPhrase $app.MainWindowHandle $noPump
    try {
        $window = Wait-RhwpState $app $result.lastCheck {
            param($window)
            $app.MainWindowTitle.Contains(' * ') -and
                @(Read-RhwpParagraphs $window | ForEach-Object { $_.TrimEnd() }) -ccontains '한글 한글'
        } 15
        $result.observedParagraphs = @(Read-RhwpParagraphs $window)
    }
    catch {
        $app.Refresh()
        if (-not $app.HasExited -and $app.MainWindowHandle -ne [IntPtr]::Zero) {
            $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            $result.observedParagraphs = @(Read-RhwpParagraphs $window)
        }
        throw
    }

    $result.committedText = '한글 한글'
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
        $result.nestedCell.expectedText = $expected
        $app = Start-RhwpProbe $exe $fixtureCopy

        $result.lastCheck = 'find the editable paragraph in a visible nested cell'
        $window = Wait-RhwpState $app $result.lastCheck {
            param($window)
            $app.MainWindowTitle.Contains([IO.Path]::GetFileName($fixtureCopy)) -and
                (Find-NestedCellTarget $window $label)
        } 60
        $point = Find-NestedCellTarget $window $label
        $result.nestedCell.depth = $point.Depth
        Set-RhwpForeground $app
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

        $result.lastCheck = 'set IME mode in the focused nested-cell editor'
        Send-KoreanKeys $app.MainWindowHandle @(0x24) # Home
        Start-Sleep -Milliseconds 140
        $result.nestedCell.editorRightAltSent = Set-RhwpInitialHangulMode $app
        $result.lastCheck = 'two consecutive Dubeolsik phrases commit before original text in the same nested cell'
        Send-KoreanPhrase $app.MainWindowHandle $noPump
        Send-KoreanPhrase $app.MainWindowHandle $noPump
        try {
            $window = Wait-RhwpState $app $result.lastCheck {
                param($window)
                $app.MainWindowTitle.Contains(' * ') -and (Find-NestedCellTarget $window $expected)
            } 15
        }
        finally {
            $app.Refresh()
            if (-not $app.HasExited -and $app.MainWindowHandle -ne [IntPtr]::Zero) {
                $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
                $result.nestedCell.observedParagraphs = @(Read-RhwpParagraphs $window)
            }
        }
        $result.nestedCell.committedText = $expected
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
