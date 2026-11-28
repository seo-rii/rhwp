[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$result = [ordered] @{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
}
$app = $null

function Click-FormatControl($process, [string] $id, [switch] $SplitButtonPrimary) {
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
    $element = Find-RhwpId $root $id
    if (-not $element -or -not $element.Current.IsEnabled -or $element.Current.IsOffscreen) {
        throw "Formatting control $id is unavailable."
    }
    $rect = $element.Current.BoundingRectangle
    if ($rect.IsEmpty) { throw "Formatting control $id has no visible bounds." }
    $fraction = if ($SplitButtonPrimary) { 0.25 } else { 0.5 }
    Assert-RhwpForeground $process
    [RhwpAcceptanceInput]::Click([int]($rect.Left + $rect.Width * $fraction),
        [int]($rect.Top + $rect.Height / 2), $process.Id)
}

function Read-NativeFormattingIndicators($window) {
    $bold = Find-RhwpId $window 'ApplyBold'
    $size = Find-RhwpId $window 'FormattingFontSize'
    $align = Find-RhwpId $window 'AlignRight'
    $value = $null
    if ($size) {
        [void]$size.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$value)
    }
    [PSCustomObject]@{
        boldStatus = if ($bold) { $bold.Current.ItemStatus } else { $null }
        sizeStatus = if ($size) { $size.Current.ItemStatus } else { $null }
        fontSize = if ($value) { $value.Current.Value } else { $null }
        alignRightStatus = if ($align) { $align.Current.ItemStatus } else { $null }
    }
}

function Read-CurrentFormatting($process) {
    Read-NativeFormattingIndicators ([System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle))
}

function Wait-EditorFocus($process) {
    [void](Wait-RhwpState $process 'DirectEditorInput receives the focus again' {
        Test-RhwpFocus $process 'DirectEditorInput'
    } 10)
}

function Select-BodyCharacters($process, [UInt16] $direction, [int] $length) {
    Wait-EditorFocus $process
    for ($step = 0; $step -lt $length; $step++) {
        Send-RhwpKeys $process @(0x10, $direction)
        Start-Sleep -Milliseconds 70
    }
}

try {
    $app = Start-RhwpProbe $exe
    $window = Wait-RhwpState $app 'blank document is editable' { Test-RhwpFocus $app 'DirectEditorInput' }
    Set-RhwpForeground $app
    $pattern = $null
    if ($window.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern, [ref]$pattern) -and
        $pattern.Current.CanMaximize) {
        $pattern.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
        Start-Sleep -Milliseconds 500
    }

    Send-RhwpDigits $app '2468'
    $null = Wait-RhwpState $app 'physical probe text is present in the document' {
        param($w)
        return @(Read-RhwpParagraphs $w) -ccontains '2468'
    }
    Select-BodyCharacters $app 0x25 2
    $window = Wait-RhwpState $app 'initial Native font size is read back' {
        param($w)
        $state = Read-NativeFormattingIndicators $w
        $bold = Find-RhwpId $w 'ApplyBold'
        return $bold -and $bold.Current.IsEnabled -and $state.fontSize -match '^\d+$'
    }
    $result.initial = Read-NativeFormattingIndicators $window

    Click-FormatControl $app 'ApplyBold' -SplitButtonPrimary
    $null = Wait-RhwpState $app 'the same selection is now entirely bold' {
        param($w)
        return (Read-NativeFormattingIndicators $w).boldStatus -eq '굵게 적용됨'
    }
    $result.firstToggle = Read-CurrentFormatting $app

    Click-FormatControl $app 'ApplyBold' -SplitButtonPrimary
    $null = Wait-RhwpState $app 'the same selection has had bold removed' {
        param($w)
        $state = Read-NativeFormattingIndicators $w
        return $state.boldStatus -eq '' -and $state.fontSize -match '^\d+$'
    }
    $result.secondToggle = Read-CurrentFormatting $app

    $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    $size = Find-RhwpId $window 'FormattingFontSize'
    $size.SetFocus()
    $value = $size.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $value.SetValue('18')
    Wait-RhwpState $app 'font-size command becomes enabled' {
        param($w)
        return (Find-RhwpId $w 'ApplyFontSize').Current.IsEnabled
    } | Out-Null
    Click-FormatControl $app 'ApplyFontSize'
    Wait-EditorFocus $app
    Click-FormatControl $app 'AlignRight'
    $null = Wait-RhwpState $app 'right alignment and 18 pt are exposed through UI Automation' {
        param($w)
        $state = Read-NativeFormattingIndicators $w
        return $state.alignRightStatus -eq '현재 문단의 정렬' -and $state.fontSize -eq '18'
    }
    $result.updatedFormatting = Read-CurrentFormatting $app

    Wait-EditorFocus $app
    Send-RhwpKeys $app @(0x24) # Home moves to the first two, unchanged glyphs.
    Select-BodyCharacters $app 0x27 2
    $expectedOriginalSize = $result.initial.fontSize
    $null = Wait-RhwpState $app 'the neighboring unformatted range restores its original font size' {
        param($w)
        return (Read-NativeFormattingIndicators $w).fontSize -eq $expectedOriginalSize
    }
    $result.neighboringRange = Read-CurrentFormatting $app

    Send-RhwpKeys $app @(0x23) # End moves to the explicitly formatted range.
    Select-BodyCharacters $app 0x25 2
    $null = Wait-RhwpState $app 'the changed range freshly reads back 18 pt' {
        param($w)
        return (Read-NativeFormattingIndicators $w).fontSize -eq '18'
    }
    $result.refreshedFormattedRange = Read-CurrentFormatting $app
    Click-FormatControl $app 'ApplyBold' -SplitButtonPrimary
    $null = Wait-RhwpState $app 'only the final two characters are bold' {
        param($w)
        return (Read-NativeFormattingIndicators $w).boldStatus -eq '굵게 적용됨'
    }

    Wait-EditorFocus $app
    Send-RhwpKeys $app @(0x23)
    Select-BodyCharacters $app 0x25 4
    $null = Wait-RhwpState $app 'the full range reports mixed bold and size' {
        param($w)
        $state = Read-NativeFormattingIndicators $w
        return $state.boldStatus -eq '굵기가 혼합되어 있음' -and
            $state.sizeStatus -eq '글자 크기가 혼합되어 있음' -and $state.fontSize -eq '' -and
            $state.alignRightStatus -eq '현재 문단의 정렬'
    }
    $result.mixedRange = Read-CurrentFormatting $app
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    if ($app -and -not $app.HasExited -and $app.MainWindowHandle -ne [IntPtr]::Zero) {
        try { $result.lastObserved = Read-CurrentFormatting $app }
        catch { $result.lastObservedError = $_.Exception.Message }
    }
    throw
}
finally {
    try {
        if ($app) {
            $result.closed = Stop-RhwpProbe $app
            if (-not $result.closed -and $result.status -eq 'passed') {
                $result.status = 'failed'
                throw 'The temporary formatting document did not close cleanly.'
            }
        }
    }
    finally { Write-RhwpEvidence $Evidence $result }
}
