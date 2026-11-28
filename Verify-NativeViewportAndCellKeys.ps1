[CmdletBinding(DefaultParameterSetName = 'Full')]
param(
    [Parameter(Mandatory)]
    [string] $AppPath,

    [Parameter(Mandatory)]
    [string] $MultipageHwp,

    [Parameter(Mandatory, ParameterSetName = 'Full')]
    [string] $CellFixture,

    [Parameter(Mandatory, ParameterSetName = 'ViewportOnly')]
    [switch] $ViewportOnly,

    [Parameter(Mandatory)]
    [string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')

$result = [ordered] @{
    status = 'in-progress'
    sourceRevision = $env:RHWP_APP_SOURCE
    lastCheck = 'resolve inputs'
    noArguments = [ordered] @{}
    wheel = [ordered] @{}
    nestedCell = [ordered] @{}
}
$app = $null
$scratch = $null

function Read-RhwpPosition($window) {
    $node = Find-RhwpId $window 'PagePosition'
    if ($node -and $node.Current.Name -match '^(\d+)\s*/\s*(\d+)') {
        [PSCustomObject] @{ Page = [int]$Matches[1]; Count = [int]$Matches[2]; Name = $node.Current.Name }
    }
}

function Find-RhwpViewportPoint($window) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if (-not $canvas) { return }

    $doc = $canvas.Current.BoundingRectangle
    $screen = $window.Current.BoundingRectangle
    $left = [Math]::Max($doc.Left, $screen.Left + 8)
    $right = [Math]::Min($doc.Right, $screen.Right - 24)
    $top = [Math]::Max($doc.Top, $screen.Top + 70)
    $bottom = [Math]::Min($doc.Bottom, $screen.Bottom - 45)
    if ($right - $left -ge 30 -and $bottom - $top -ge 30) {
        [PSCustomObject] @{
            X = [int](($left + $right) / 2)
            Y = [int]($top + [Math]::Min(140, ($bottom - $top) / 2))
        }
    }
}

function Find-NextPageMenuItem($window) {
    $automation = [System.Windows.Automation.AutomationElement]
    $name = [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, '다음 쪽')
    $kind = [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::MenuItem)
    $condition = [System.Windows.Automation.AndCondition]::new($name, $kind)
    return $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Find-VisibleNestedParagraph($window, [string] $label) {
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
            return [PSCustomObject] @{
                Depth = $depth
                X = [int]($rect.Left + [Math]::Min(3, $rect.Width / 4))
                Y = [int]($rect.Top + $rect.Height / 2)
            }
        }
    }
}

function Confirm-Paragraph($app, [string] $text) {
    $result.lastCheck = 'committed paragraph ' + $text
    $null = Wait-RhwpState $app $result.lastCheck {
        param($window)
        return $app.MainWindowTitle.Contains(' * ') -and @(Read-RhwpParagraphs $window) -ccontains $text
    } 12
}

try {
    $exe = (Resolve-Path -LiteralPath $AppPath).Path
    $hwp = (Resolve-Path -LiteralPath $MultipageHwp).Path
    $result.executableSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash
    $hwpHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $hwp).Hash
    $result.hwpFixtureSha256 = $hwpHash
    if (-not $ViewportOnly) {
        $hwpx = (Resolve-Path -LiteralPath $CellFixture).Path
        $hwpxHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $hwpx).Hash
        $result.hwpxFixtureSha256 = $hwpxHash
    }

    $scratch = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-input-acceptance-' + [guid]::NewGuid().ToString('N'))
    $null = [IO.Directory]::CreateDirectory($scratch)
    $pagesCopy = Join-Path $scratch 'multipage-wheel.hwp'
    Copy-Item -LiteralPath $hwp -Destination $pagesCopy

    $result.lastCheck = 'start native application without arguments'
    $app = Start-RhwpProbe $exe
    $window = Wait-RhwpState $app $result.lastCheck {
        param($window)
        $position = Read-RhwpPosition $window
        $app.MainWindowTitle.StartsWith('새 문서', [StringComparison]::Ordinal) -and
            $position -and $position.Page -eq 1 -and $position.Count -eq 1
    } 90
    $result.noArguments.title = $app.MainWindowTitle
    $result.noArguments.pagePosition = (Read-RhwpPosition $window).Name

    Set-RhwpForeground $app
    (Find-RhwpId $window 'DocumentCanvas').SetFocus()
    $null = Wait-RhwpState $app 'blank document canvas focus' { Test-RhwpFocus $app 'DocumentCanvas' }
    Send-RhwpKeys $app @(0x71) # F2
    $null = Wait-RhwpState $app 'blank document native input focus' { Test-RhwpFocus $app 'DirectEditorInput' }
    Send-RhwpDigits $app '7429'
    Confirm-Paragraph $app '7429'
    $result.noArguments.committedText = '7429'
    $closed = Stop-RhwpProbe $app
    $app = $null
    if (-not $closed) { throw 'Blank document did not close cleanly after discarding the probe edit.' }

    $result.lastCheck = 'multipage HWP at page one'
    $app = Start-RhwpProbe $exe $pagesCopy
    $window = Wait-RhwpState $app $result.lastCheck {
        param($window)
        $position = Read-RhwpPosition $window
        $position -and $position.Page -eq 1 -and $position.Count -gt 1 -and
            (Find-RhwpViewportPoint $window)
    } 90
    $result.wheel.before = (Read-RhwpPosition $window).Name
    Set-RhwpForeground $app
    $result.lastCheck = 'physical wheel changes active page without any click'
    for ($wheel = 1; $wheel -le 26; $wheel++) {
        Assert-RhwpForeground $app
        $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
        $point = Find-RhwpViewportPoint $window
        if (-not $point) { throw 'The visible document viewport has no in-window pointer target.' }
        [RhwpAcceptanceInput]::Wheel($point.X, $point.Y, $app.Id, -120)
        Start-Sleep -Milliseconds 180
        $position = Read-RhwpPosition $window
        if ($position -and $position.Page -gt 1) { break }
    }
    $window = Wait-RhwpState $app $result.lastCheck {
        param($window)
        $position = Read-RhwpPosition $window
        $position -and $position.Page -gt 1
    } 12
    $result.wheel.after = (Read-RhwpPosition $window).Name
    $result.wheel.wheelNotches = $wheel

    $result.lastCheck = 'native View menu advances to the next page'
    $pageBeforeMenu = (Read-RhwpPosition $window).Page
    $viewBounds = (Find-RhwpId $window 'ViewMenu').Current.BoundingRectangle
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Click([int]($viewBounds.Left + $viewBounds.Width / 2),
        [int]($viewBounds.Top + $viewBounds.Height / 2), $app.Id)
    $window = Wait-RhwpState $app 'View menu shows next page' {
        param($w)
        $next = Find-NextPageMenuItem $w
        return $next -and $next.Current.IsEnabled -and -not $next.Current.IsOffscreen
    } 10
    $next = Find-NextPageMenuItem $window
    $invoke = $next.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $invoke.Invoke()
    $window = Wait-RhwpState $app $result.lastCheck {
        param($w)
        $position = Read-RhwpPosition $w
        return $position -and $position.Page -eq ($pageBeforeMenu + 1)
    } 12
    $result.wheel.afterNextPageMenu = (Read-RhwpPosition $window).Name

    $closed = Stop-RhwpProbe $app
    $app = $null
    if (-not $closed) { throw 'Multipage document did not close cleanly after the wheel probe.' }

    if (-not $ViewportOnly) {
        $cellCopy = Join-Path $scratch 'nested-cell-keys.hwpx'
        Copy-Item -LiteralPath $hwpx -Destination $cellCopy
        $label = '생년월일'
        $result.lastCheck = 'select a visible paragraph inside the nested HWPX table'
        $app = Start-RhwpProbe $exe $cellCopy
        $window = Wait-RhwpState $app $result.lastCheck {
            param($window)
            $app.MainWindowTitle.Contains('nested-cell-keys.hwpx') -and (Find-VisibleNestedParagraph $window $label)
        } 90
        $point = Find-VisibleNestedParagraph $window $label
        $result.nestedCell.label = $label
        $result.nestedCell.depth = $point.Depth
        Set-RhwpForeground $app
        Assert-RhwpForeground $app
        [RhwpAcceptanceInput]::Click($point.X, $point.Y, $app.Id)
        $null = Wait-RhwpState $app 'nested cell native input focus' { Test-RhwpFocus $app 'DirectEditorInput' } 12

        Send-RhwpKeys $app @(0x24) # Home
        Send-RhwpDigits $app '4186'
        Confirm-Paragraph $app ('4186' + $label)
        foreach ($key in @(0x25, 0x25, 0x08, 0x27, 0x2E)) { # Left, Left, Backspace, Right, Delete.
            Send-RhwpKeys $app @([UInt16]$key)
            Start-Sleep -Milliseconds 90
        }
        Confirm-Paragraph $app ('48' + $label)
        $result.nestedCell.horizontal = 'Left, Right, Backspace and Delete produced 48'

        Assert-RhwpForeground $app
        if (-not [RhwpAcceptanceInput]::SelectLeft(1)) { throw 'The runner could not hold Shift for selection.' }
        Send-RhwpDigits $app '7'
        Confirm-Paragraph $app ('47' + $label)
        $result.nestedCell.extendSelection = 'Shift+Left replaced the last prefix digit'

        Send-RhwpKeys $app @(0x0D) # Enter creates another paragraph in this same cell.
        $null = Wait-RhwpState $app 'new nested cell paragraph' {
            param($window)
            $paragraphs = @(Read-RhwpParagraphs $window)
            $paragraphs -ccontains '47' -and $paragraphs -ccontains $label
        } 12
        Send-RhwpDigits $app '93'
        Confirm-Paragraph $app ('93' + $label)
        Send-RhwpKeys $app @(0x26) # Up
        Send-RhwpKeys $app @(0x24) # Home
        Send-RhwpDigits $app '5'
        Confirm-Paragraph $app '547'
        Send-RhwpKeys $app @(0x28) # Down
        Send-RhwpKeys $app @(0x24) # Home
        Send-RhwpDigits $app '6'
        Confirm-Paragraph $app ('693' + $label)
        $result.nestedCell.vertical = 'Up and Down reached the expected separate cell paragraphs'
        $closed = Stop-RhwpProbe $app
        $app = $null
        if (-not $closed) { throw 'Nested cell document did not close cleanly after discarding the probe edits.' }
        $result.nestedCell.status = 'passed'
    }
    else {
        $result.nestedCell.status = 'not-selected'
    }

    $result.originalFixturesUnchanged = (Get-FileHash -Algorithm SHA256 -LiteralPath $hwp).Hash -eq $hwpHash
    if (-not $ViewportOnly) {
        $result.originalFixturesUnchanged = $result.originalFixturesUnchanged -and
            (Get-FileHash -Algorithm SHA256 -LiteralPath $hwpx).Hash -eq $hwpxHash
    }
    if (-not $result.originalFixturesUnchanged) { throw 'A supplied fixture changed during the probe.' }
    $result.status = 'passed'
    Write-Output 'RHWP Windows blank launch and physical wheel probe passed.'
    if (-not $ViewportOnly) { Write-Output 'RHWP Windows nested-cell keyboard probe passed.' }
}
catch {
    $result.status = 'failed'
    $result.error = $_.Exception.Message
    throw
}
finally {
    try {
        if ($app) { $result.failureCleanupClosedCleanly = Stop-RhwpProbe $app }
        if ($scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue }
    }
    finally { Write-RhwpEvidence $Evidence $result }
}
