[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string[]] $Fixture,
    [Parameter(Mandatory)][string] $Helpers,
    [Parameter(Mandatory)][string] $Evidence
)
$ErrorActionPreference = 'Stop'
. $Helpers
. (Join-Path $PSScriptRoot 'PhysicalProbeForeground.ps1')
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$report = [ordered]@{ status='failed'; executableSha256=(Get-FileHash -LiteralPath $exe).Hash; cases=@() }
$app = $null
$folder = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ('rhwp-savepoint-' + [Guid]::NewGuid().ToString('N'))))

function Find-SavepointTab($window, [string]$title) {
    $ae = [System.Windows.Automation.AutomationElement]
    $match = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty, 'DocumentTab'),
        [System.Windows.Automation.PropertyCondition]::new($ae::NameProperty, $title))
    $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $match)
}
function Test-SavepointTitles($window, [bool]$dirty) {
    $title = $name
    if ($dirty) { $title += ' *' }
    $app.Refresh()
    return $app.MainWindowTitle -ceq ($title + ' — RHWP') -and [bool](Find-SavepointTab $window $title)
}
function Find-DialogButton($window, [string]$label) {
    $ae = [System.Windows.Automation.AutomationElement]
    $match = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button),
        [System.Windows.Automation.PropertyCondition]::new($ae::NameProperty, $label),
        [System.Windows.Automation.PropertyCondition]::new($ae::IsOffscreenProperty, $false))
    $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $match)
}
function Find-EditableParagraph($window) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if (!$canvas) { return }
    foreach ($paragraph in (Find-RhwpClass $canvas 'DocumentParagraph')) {
        $bounds = $paragraph.Current.BoundingRectangle
        if (!$paragraph.Current.IsOffscreen -and ([string]$paragraph.Current.Name).Trim().Length -ge 2 -and
            !$bounds.IsEmpty -and $bounds.Width -gt 4 -and $bounds.Height -gt 4) { return $paragraph }
    }
}
function Focus-SavepointText {
    $window = Wait-RhwpState $app 'visible editable paragraph' { param($w) Find-EditableParagraph $w }
    $bounds = (Find-EditableParagraph $window).Current.BoundingRectangle
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Click([int]($bounds.Left + $bounds.Width/2), [int]($bounds.Top + $bounds.Height/2), $app.Id)
    $null = Wait-RhwpState $app 'document text input focused' { Test-RhwpFocus $app 'DirectEditorInput' }
}
function Read-SavepointText($window) {
    [string]::Join([char]0x1F, [string[]]@(Read-RhwpParagraphs $window))
}
function Wait-ClosedDocument {
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $app.Refresh()
        if ($app.HasExited) {
            if ($app.ExitCode -ne 0) { throw "The editor exited with code $($app.ExitCode)." }
            return 'process exited normally'
        }
        if ($app.MainWindowHandle -ne [IntPtr]::Zero) {
            try {
                $w = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
                if (Find-DialogButton $w '저장 안함') { throw 'The clean document still prompted to save.' }
                if ((Find-RhwpId $w 'DocumentTabs') -and !$app.MainWindowTitle.Contains($name) -and
                    !(Find-SavepointTab $w $name) -and !(Find-SavepointTab $w ($name + ' *'))) {
                    return 'document tab closed'
                }
            } catch [System.Windows.Automation.ElementNotAvailableException] { }
        }
        Start-Sleep -Milliseconds 120
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'The clean document did not close after Ctrl+W.'
}

try {
    foreach ($source in $Fixture) {
        $source = (Resolve-Path -LiteralPath $source).Path
        $extension = [IO.Path]::GetExtension($source)
        if ($extension -notin @('.hwp', '.hwpx')) { throw "Expected an HWP or HWPX fixture: $source" }
        $name = 'savepoint-' + [Guid]::NewGuid().ToString('N').Substring(0, 8) + $extension
        $copy = Join-Path $folder.FullName $name
        Copy-Item -LiteralPath $source -Destination $copy
        $case = [ordered]@{ fixture=[IO.Path]::GetFileName($source); sourceSha256=(Get-FileHash -LiteralPath $copy).Hash; stage='open' }
        $report.cases += $case
        $app = Start-RhwpProbe $exe $copy
        $window = Wait-RhwpState $app 'initial clean file and tab title' {
            param($w) (Test-SavepointTitles $w $false) -and [bool](Find-EditableParagraph $w)
        } 25
        Set-RhwpForeground $app
        Focus-SavepointText
        Send-RhwpKeys $app @(0x24)
        Send-RhwpKeys $app @(0x27)
        $window = Wait-RhwpState $app 'original document text' { param($w) (Read-SavepointText $w).Length -gt 0 }
        $original = Read-SavepointText $window
        $case.stage = 'dirty close control'
        Send-RhwpDigits $app '7'
        $window = Wait-RhwpState $app 'new text and dirty tab/window titles' {
            param($w) (Test-SavepointTitles $w $true) -and (Read-SavepointText $w) -cne $original
        }
        $edited = Read-SavepointText $window
        $case.dirtyWindowTitle = $app.MainWindowTitle
        Send-RhwpKeys $app @(0x11,0x57)
        $window = Wait-RhwpState $app 'real save prompt for unsaved text' {
            param($w) (Find-DialogButton $w '저장 안함') -and (Find-DialogButton $w '취소')
        }
        (Find-DialogButton $window '취소').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $null = Wait-RhwpState $app 'cancel kept the dirty document' {
            param($w) !(Find-DialogButton $w '저장 안함') -and (Test-SavepointTitles $w $true)
        }
        $case.dirtyClosePrompt = $true
        Focus-SavepointText
        $case.stage = 'undo and redo'
        Send-RhwpKeys $app @(0x11,0x5A)
        $null = Wait-RhwpState $app 'Ctrl+Z restored original text and removed both asterisks' {
            param($w) (Test-SavepointTitles $w $false) -and (Read-SavepointText $w) -ceq $original
        }
        Send-RhwpKeys $app @(0x11,0x59)
        $null = Wait-RhwpState $app 'Ctrl+Y restored the edit and both asterisks' {
            param($w) (Test-SavepointTitles $w $true) -and (Read-SavepointText $w) -ceq $edited
        }
        Send-RhwpKeys $app @(0x11,0x5A)
        $null = Wait-RhwpState $app 'Ctrl+Z returned to the saved content again' {
            param($w) (Test-SavepointTitles $w $false) -and (Read-SavepointText $w) -ceq $original
        }
        $case.cleanWindowTitle = $app.MainWindowTitle
        $case.stage = 'clean close'
        Send-RhwpKeys $app @(0x11,0x57)
        $case.close = Wait-ClosedDocument
        $case.closedSha256 = (Get-FileHash -LiteralPath $copy).Hash
        if ($case.sourceSha256 -ne $case.closedSha256) { throw 'Closing an undone edit wrote the fixture.' }
        $case.stage = 'passed'
        if (!$app.HasExited) { $null = Stop-RhwpProbe $app }
        $app.Dispose()
        $app = $null
    }
    $report.status = 'passed'
} catch {
    $report.error = $_.Exception.Message
    throw
} finally {
    try {
        if ($app) {
            if (!$app.HasExited) { $null = Stop-RhwpProbe $app }
            $app.Dispose()
        }
    } finally {
        try { if ($folder.Exists) { $folder.Delete($true) } }
        finally { Write-RhwpEvidence $Evidence $report }
    }
}
