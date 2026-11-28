[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Evidence,
    [string] $Helpers
)

$ErrorActionPreference = 'Stop'
if (-not $Helpers) { $Helpers = Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1' }
. $Helpers

function Test-VisibleControl($element) {
    return $element -and -not $element.Current.IsOffscreen -and -not $element.Current.BoundingRectangle.IsEmpty
}

function Test-UsableControl($element) {
    return (Test-VisibleControl $element) -and $element.Current.IsEnabled
}

function Click-Control($element) {
    if (-not (Test-UsableControl $element)) { throw 'The requested control is not visible and enabled.' }
    Assert-RhwpForeground $app
    $bounds = $element.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($bounds.Left + $bounds.Width / 2),
        [int]($bounds.Top + $bounds.Height / 2), $app.Id)
}

function Find-AlternateStyle($window) {
    for ($id = 1; $id -le 9; $id++) {
        $option = Find-RhwpId $window "ParagraphStyleOption-$id"
        if ((Test-UsableControl $option) -and $option.Current.Name -cne '바탕글') { return $option }
    }
}

function Find-LanguageOption($window, [string] $name) {
    $element = [System.Windows.Automation.AutomationElement]
    $condition = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($element::NameProperty, $name),
        [System.Windows.Automation.PropertyCondition]::new($element::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::ListItem))
    $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { Test-UsableControl $_ } | Select-Object -First 1
}

function Read-Language($window) {
    $scope = Find-RhwpId $window 'FontLanguageScope'
    $pattern = $null
    if ($scope -and $scope.TryGetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern, [ref]$pattern)) {
        foreach ($selected in $pattern.Current.GetSelection()) { return $selected.Current.Name }
    }
}

function Find-ConfirmationButton($window, [string] $name) {
    $type = [System.Windows.Automation.AutomationElement]
    $condition = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($type::NameProperty, $name),
        [System.Windows.Automation.PropertyCondition]::new($type::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Button))
    $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { Test-UsableControl $_ } | Select-Object -First 1
}

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$app = $null
$result = [ordered]@{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
}

try {
    $result.stage = 'open the blank editor'
    $app = Start-RhwpProbe $exe
    $window = Wait-RhwpState $app 'a blank document is ready to edit' {
        Test-RhwpFocus $app 'DirectEditorInput'
    } 35
    Set-RhwpForeground $app
    $pattern = $null
    if ($window.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern, [ref]$pattern) -and
        $pattern.Current.CanMaximize) {
        $pattern.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
    }

    $result.stage = 'read the document status strip'
    $window = Wait-RhwpState $app 'page, section, edit mode, and two fit commands are visible' {
        param($w)
        $position = Find-RhwpId $w 'PagePosition'
        $section = Find-RhwpId $w 'DocumentSection'
        $mode = Find-RhwpId $w 'DocumentMode'
        (Test-VisibleControl $position) -and $position.Current.Name -match '^1\s*/\s*1쪽$' -and
            (Test-VisibleControl $section) -and $section.Current.Name -match '^구역\s+1\s*/\s*1$' -and
            (Test-VisibleControl $mode) -and $mode.Current.Name -ceq '편집' -and
            (Test-UsableControl (Find-RhwpId $w 'StatusFitWidth')) -and
            (Test-UsableControl (Find-RhwpId $w 'StatusFitPage'))
    } 15
    $result.statusStrip = [ordered]@{
        page = (Find-RhwpId $window 'PagePosition').Current.Name
        section = (Find-RhwpId $window 'DocumentSection').Current.Name
        mode = (Find-RhwpId $window 'DocumentMode').Current.Name
        fitWidth = (Find-RhwpId $window 'StatusFitWidth').Current.Name
        fitPage = (Find-RhwpId $window 'StatusFitPage').Current.Name
    }

    $result.stage = 'type into the blank document'
    $null = Wait-RhwpState $app 'the editor has focus after maximizing' {
        Test-RhwpFocus $app 'DirectEditorInput'
    } 12
    Send-RhwpKeys $app @(0x31)
    $window = Wait-RhwpState $app 'the document has unsaved content' {
        param($w) (Read-RhwpParagraphs $w) -contains '1'
    } 12

    $result.stage = 'read and apply a document paragraph style'
    $window = Wait-RhwpState $app 'the toolbar displays the current Native paragraph style' {
        param($w)
        $style = Find-RhwpId $w 'ParagraphStyleButton'
        (Test-UsableControl $style) -and $style.Current.ItemStatus -ceq '바탕글'
    } 15
    $result.initialParagraphStyle = (Find-RhwpId $window 'ParagraphStyleButton').Current.ItemStatus
    Click-Control (Find-RhwpId $window 'ParagraphStyleButton')
    $window = Wait-RhwpState $app 'the flyout offers another paragraph style from the document' {
        param($w) Find-AlternateStyle $w
    } 15
    # WinUI advertises the flyout children before its entrance animation finishes.
    Start-Sleep -Milliseconds 400
    $option = Find-AlternateStyle $window
    $result.chosenStyleId = $option.Current.AutomationId
    $chosen = $option.Current.Name
    $result.chosenStyle = $chosen
    $result.clickedBounds = $option.Current.BoundingRectangle.ToString()
    Click-Control $option
    $window = Wait-RhwpState $app 'applying the style updates the Native readback' {
        param($w)
        $style = Find-RhwpId $w 'ParagraphStyleButton'
        $result.observedStyle = if ($style) { $style.Current.ItemStatus }
        $result.styleFlyoutStillOpen = [bool](Find-AlternateStyle $w)
        (Test-UsableControl $style) -and $style.Current.ItemStatus -ceq $chosen
    } 15
    $result.appliedParagraphStyle = (Find-RhwpId $window 'ParagraphStyleButton').Current.ItemStatus
    $null = Wait-RhwpState $app 'the style command returns focus to the editor' {
        Test-RhwpFocus $app 'DirectEditorInput'
    } 12

    $result.stage = 'select the English font language scope'
    $window = Wait-RhwpState $app 'the font language is a ComboBox with the representative value selected' {
        param($w)
        $scope = Find-RhwpId $w 'FontLanguageScope'
        (Test-UsableControl $scope) -and
            $scope.Current.ControlType -eq [System.Windows.Automation.ControlType]::ComboBox -and
            (Read-Language $w) -ceq '대표'
    } 15
    $result.initialLanguage = Read-Language $window
    Click-Control (Find-RhwpId $window 'FontLanguageScope')
    $window = Wait-RhwpState $app 'both Korean and English font scopes are visible' {
        param($w)
        (Find-LanguageOption $w '한글') -and (Find-LanguageOption $w '영문')
    } 15
    Start-Sleep -Milliseconds 400
    Click-Control (Find-LanguageOption $window '영문')
    $window = Wait-RhwpState $app 'the ComboBox now reports the selected English scope' {
        param($w) (Read-Language $w) -ceq '영문'
    } 15
    $result.selectedLanguage = Read-Language $window

    $result.stage = 'exercise both status-strip fit buttons'
    Click-Control (Find-RhwpId $window 'StatusFitWidth')
    Start-Sleep -Milliseconds 500
    $result.zoomAfterFitWidth = (Find-RhwpId $window 'ZoomValue').Current.Name
    Click-Control (Find-RhwpId $window 'StatusFitPage')
    Start-Sleep -Milliseconds 500
    $result.zoomAfterFitPage = (Find-RhwpId $window 'ZoomValue').Current.Name
    if ($result.zoomAfterFitWidth -notmatch '^\d+%$' -or $result.zoomAfterFitPage -notmatch '^\d+%$') {
        throw 'A fit command did not leave a readable zoom percentage.'
    }

    $result.stage = 'cancel and discard a dirty close'
    if (-not $app.CloseMainWindow()) { throw 'Could not close the edited window.' }
    $window = Wait-RhwpState $app 'the close prompt offers Cancel and Discard' {
        param($w) (Find-ConfirmationButton $w '취소') -and (Find-ConfirmationButton $w '저장 안함')
    } 12
    Click-Control (Find-ConfirmationButton $window '취소')
    $window = Wait-RhwpState $app 'cancel leaves the content and process active' {
        param($w) -not (Find-ConfirmationButton $w '저장 안함') -and ((Read-RhwpParagraphs $w) -contains '1')
    } 12
    $result.cancelKeptDocument = $true
    if (-not $app.CloseMainWindow()) { throw 'Could not close the edited window again.' }
    $window = Wait-RhwpState $app 'the close prompt returns' {
        param($w) Find-ConfirmationButton $w '저장 안함'
    } 12
    Click-Control (Find-ConfirmationButton $window '저장 안함')
    if (-not $app.WaitForExit(15000) -or $app.ExitCode -ne 0) {
        throw 'The edited application did not exit normally after discarding.'
    }
    $result.discardedAndExited = $true
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    try { $result.cleanExit = Stop-RhwpProbe $app }
    finally { Write-RhwpEvidence $Evidence $result }
}
