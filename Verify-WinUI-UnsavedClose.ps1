[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $NamedFixture,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$fixture = (Resolve-Path -LiteralPath $NamedFixture).Path
$originalHash = (Get-FileHash -LiteralPath $fixture -Algorithm SHA256).Hash
$tempDocument = $null
$app = $null
$result = [ordered]@{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    scenarios = [ordered]@{}
}

function Find-VisibleSaveDialogButton($window, [string] $name) {
    $type = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Button)
    $matchingName = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, $name)
    $condition = [System.Windows.Automation.AndCondition]::new($type, $matchingName)
    foreach ($button in $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)) {
        if ($button.Current.IsEnabled -and -not $button.Current.IsOffscreen -and
            -not $button.Current.BoundingRectangle.IsEmpty) { return $button }
    }
}

function Click-SaveDialogButton($process, $window, [string] $name) {
    $target = Find-VisibleSaveDialogButton $window $name
    if (-not $target -or $target.Current.ProcessId -ne $process.Id) {
        throw 'The expected save dialog button is unavailable in the editor.'
    }
    Assert-RhwpForeground $process
    $bounds = $target.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($bounds.Left + $bounds.Width / 2),
        [int]($bounds.Top + $bounds.Height / 2), $process.Id)
}

function Test-OnlyEmptyParagraphs($window) {
    $paragraphs = @(Read-RhwpParagraphs $window)
    return $paragraphs.Count -gt 0 -and
        @($paragraphs | Where-Object { $_ -cne '빈 문단' -and $_ -cne '' }).Count -eq 0
}

function Wait-Untitled($process) {
    Wait-RhwpState $process 'the new untitled editor is focused on an empty document' {
        param($w)
        return $process.MainWindowTitle.StartsWith('새 문서', [StringComparison]::Ordinal) -and
            (Test-RhwpFocus $process 'DirectEditorInput') -and (Test-OnlyEmptyParagraphs $w)
    } 35
}

function Request-WindowClose($process) {
    Assert-RhwpForeground $process
    if (-not $process.CloseMainWindow()) { throw 'Could not issue the Win32 close request.' }
}

function Wait-ClosedWithoutPrompt($process) {
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    do {
        $process.Refresh()
        if ($process.HasExited) { return }
        if ($process.MainWindowHandle -ne [IntPtr]::Zero) {
            try {
                $window = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
                if (Find-VisibleSaveDialogButton $window '저장 안함') {
                    throw 'Empty untitled editor showed the save confirmation.'
                }
            }
            catch [System.Windows.Automation.ElementNotAvailableException] {}
        }
        Start-Sleep -Milliseconds 75
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'The empty untitled editor did not close.'
}

function Wait-SavePrompt($process) {
    Wait-RhwpState $process 'the save confirmation declares the exact discard and cancel buttons' {
        param($w)
        return (Find-VisibleSaveDialogButton $w '저장 안함') -and (Find-VisibleSaveDialogButton $w '취소')
    } 10
}

function Prepare-EditableUntitled($process) {
    $null = Wait-Untitled $process
    Set-RhwpForeground $process
}

try {
    $app = Start-RhwpProbe $exe
    Prepare-EditableUntitled $app
    Request-WindowClose $app
    Wait-ClosedWithoutPrompt $app
    $result.scenarios.emptyUntouched = 'closed without prompt'
    $app.Dispose()
    $app = $null

    foreach ($testCase in @('emptyAfterUndo', 'emptyAfterBackspace', 'nonemptyUntitled')) {
        $app = Start-RhwpProbe $exe
        Prepare-EditableUntitled $app
        Send-RhwpDigits $app '7'
        $null = Wait-RhwpState $app 'a physical digit appears in an unsaved untitled document' {
            param($w)
            return $app.MainWindowTitle.Contains(' * ') -and @(Read-RhwpParagraphs $w) -ccontains '7'
        } 12

        if ($testCase -eq 'nonemptyUntitled') {
            Request-WindowClose $app
            $window = Wait-SavePrompt $app
            Click-SaveDialogButton $app $window '취소'
            $null = Wait-RhwpState $app 'cancelling close leaves the unsaved digit intact' {
                param($w)
                return -not (Find-VisibleSaveDialogButton $w '저장 안함') -and
                    $app.MainWindowTitle.Contains(' * ') -and @(Read-RhwpParagraphs $w) -ccontains '7'
            } 10
            Request-WindowClose $app
            $window = Wait-SavePrompt $app
            Click-SaveDialogButton $app $window '저장 안함'
            if (-not $app.WaitForExit(10000)) { throw 'Discarding the untitled digit did not close the editor.' }
            $result.scenarios[$testCase] = 'exact save prompt, Cancel preserved the digit, discard closed'
        }
        else {
            if ($testCase -eq 'emptyAfterUndo') { Send-RhwpKeys $app @(0x11, 0x5A) }
            else { Send-RhwpKeys $app @(0x08) }
            $null = Wait-RhwpState $app 'the untitled document is empty after undo or deletion' {
                param($w)
                Test-OnlyEmptyParagraphs $w
            } 12
            $result.scenarios[$testCase] = [ordered]@{ dirtyAtClose = $app.MainWindowTitle.Contains(' * ') }
            Request-WindowClose $app
            Wait-ClosedWithoutPrompt $app
            $result.scenarios[$testCase].closedWithoutPrompt = $true
        }
        $app.Dispose()
        $app = $null
    }

    $tempDocument = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-empty-named-' + [Guid]::NewGuid().ToString('N') + '.hwpx')
    Copy-Item -LiteralPath $fixture -Destination $tempDocument
    $app = Start-RhwpProbe $exe $tempDocument
    $window = Wait-RhwpState $app 'the named public fixture has the original body text' {
        param($w)
        return $app.MainWindowTitle.Contains([IO.Path]::GetFileName($tempDocument)) -and
            @(Read-RhwpParagraphs $w) -ccontains '안녕 Hello 123'
    } 35
    Set-RhwpForeground $app
    (Find-RhwpId $window 'DocumentCanvas').SetFocus()
    Send-RhwpKeys $app @(0x71)
    $null = Wait-RhwpState $app 'native editor gets text focus on the named HWPX' {
        Test-RhwpFocus $app 'DirectEditorInput'
    } 12
    Send-RhwpKeys $app @(0x24) # Home
    Send-RhwpKeys $app @(0x10, 0x23) # Shift+End
    Send-RhwpKeys $app @(0x08) # Clear the only line.
    $null = Wait-RhwpState $app 'clearing the text explicitly dirties the named document' {
        param($w)
        return $app.MainWindowTitle.Contains(' * ') -and (Test-OnlyEmptyParagraphs $w)
    } 12
    Request-WindowClose $app
    $window = Wait-SavePrompt $app
    Click-SaveDialogButton $app $window '저장 안함'
    if (-not $app.WaitForExit(10000)) { throw 'Declining to save the cleared named document did not close the editor.' }
    $result.scenarios.namedCleared = 'exact save prompt shown and discard preserved on-disk text'
    $result.namedCopyUnchanged = (Get-FileHash -LiteralPath $tempDocument -Algorithm SHA256).Hash -eq $originalHash
    $result.originalFixtureUnchanged = (Get-FileHash -LiteralPath $fixture -Algorithm SHA256).Hash -eq $originalHash
    if (-not $result.namedCopyUnchanged -or -not $result.originalFixtureUnchanged) {
        throw 'The save dialog regression test modified an on-disk document.'
    }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    if ($app -and -not $app.HasExited -and $app.MainWindowHandle -ne [IntPtr]::Zero) {
        try {
            $last = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            $result.lastTitle = $app.MainWindowTitle
            $result.lastParagraphs = @(Read-RhwpParagraphs $last)
        }
        catch { $result.diagnosticError = $_.Exception.Message }
    }
    throw
}
finally {
    try { if ($app) { $result.closed = Stop-RhwpProbe $app } }
    finally {
        if ($tempDocument) { Remove-Item -LiteralPath $tempDocument -Force -ErrorAction SilentlyContinue }
        Write-RhwpEvidence $Evidence $result
    }
}
