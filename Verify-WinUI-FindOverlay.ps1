[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')

function Find-VisibleControl($window, [string] $id) {
    $control = Find-RhwpId $window $id
    if ($control -and -not $control.Current.IsOffscreen -and -not $control.Current.BoundingRectangle.IsEmpty) {
        return $control
    }
}

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$document = (Resolve-Path -LiteralPath $Fixture).Path
$proof = [ordered]@{
    status = 'failed'
    appSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    checks = [ordered]@{}
}
$app = $null
try {
    $app = Start-RhwpProbe $exe $document
    $window = Wait-RhwpState $app 'a ready document with the search command' {
        param($w)
        $viewport = Find-VisibleControl $w 'DocumentViewport'
        return $viewport -and @(Read-RhwpParagraphs $w).Count -gt 0
    }
    Set-RhwpForeground $app
    $viewportBefore = (Find-VisibleControl $window 'DocumentViewport').Current.BoundingRectangle

    Send-RhwpKeys $app @(0x11, 0x46)
    $window = Wait-RhwpState $app 'Ctrl+F focuses the visible shared query' {
        param($w)
        (Find-VisibleControl $w 'SearchQuery') -and (Test-RhwpFocus $app 'SearchQuery')
    }
    $query = Find-VisibleControl $window 'SearchQuery'
    $queryBefore = $query.Current.BoundingRectangle
    if ((Find-VisibleControl $window 'ReplacementText') -or
        $queryBefore.Top -lt $viewportBefore.Top -or $queryBefore.Top -gt $viewportBefore.Top + 58 -or
        $queryBefore.Right -gt $viewportBefore.Right) {
        throw 'Find should initially show an overlay within the viewport and hide replacement.'
    }
    $proof.checks.ctrlFFocusesQuery = $true

    foreach ($letter in 'HELLO'.ToCharArray()) {
        Send-RhwpKeys $app @([UInt16]$letter)
        Start-Sleep -Milliseconds 55
    }
    $window = Wait-RhwpState $app 'the query contains the typed Hello text' {
        param($w)
        $typed = Find-VisibleControl $w 'SearchQuery'
        $typed -and $typed.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value -ieq 'Hello'
    }
    $proof.checks.queryTyped = $true
    Send-RhwpKeys $app @(0x0d)
    $window = Wait-RhwpState $app 'the native search finds Hello' {
        param($w)
        $status = Find-VisibleControl $w 'SearchStatus'
        if ($status) { $proof.checks.latestSearchStatus = $status.Current.Name }
        $status -and $status.Current.Name -match '^1 / '
    }
    $proof.checks.nativeSearch = (Find-VisibleControl $window 'SearchStatus').Current.Name

    Send-RhwpKeys $app @(0x11, 0x48)
    $window = Wait-RhwpState $app 'Ctrl+H expands the same overlay' {
        param($w)
        (Find-VisibleControl $w 'ReplacementText') -and (Test-RhwpFocus $app 'SearchQuery')
    }
    $sameQuery = Find-VisibleControl $window 'SearchQuery'
    if (-not [System.Windows.Automation.Automation]::Compare($query, $sameQuery) -or
        $sameQuery.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value -ine 'Hello') {
        throw 'The replace shortcut did not preserve the same query and its contents.'
    }
    if ((Find-VisibleControl $window 'DocumentViewport').Current.BoundingRectangle -ne $viewportBefore) {
        throw 'Opening search or replacing resized the document viewport.'
    }
    $proof.checks.sameQuery = $true
    $proof.checks.viewportStaysInPlace = $true

    $toggle = (Find-VisibleControl $window 'ShowReplace').Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($toggle.Left + $toggle.Width / 2), [int]($toggle.Top + $toggle.Height / 2), $app.Id)
    $window = Wait-RhwpState $app 'mouse collapses replacement without closing search' {
        param($w)
        (Find-VisibleControl $w 'SearchQuery') -and -not (Find-VisibleControl $w 'ReplacementText')
    }
    $proof.checks.mouseToggle = $true

    $bounds = (Find-VisibleControl $window 'SearchQuery').Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($bounds.Left + $bounds.Width / 2), [int]($bounds.Top + $bounds.Height / 2), $app.Id)
    $null = Wait-RhwpState $app 'a mouse click focuses the shared input' { Test-RhwpFocus $app 'SearchQuery' }
    Send-RhwpKeys $app @(0x1b)
    $null = Wait-RhwpState $app 'Escape closes the card and returns document focus' {
        param($w)
        -not (Find-VisibleControl $w 'SearchQuery') -and
            ((Test-RhwpFocus $app 'DirectEditorInput') -or (Test-RhwpFocus $app 'DocumentCanvas') -or
             (Test-RhwpFocus $app 'DocumentViewport'))
    }
    $proof.checks.escapeRestoresFocus = $true
    $proof.status = 'passed'
}
catch {
    $proof.error = $_.Exception.Message
    throw
}
finally {
    if ($app) { try { $null = Stop-RhwpProbe $app } catch {} }
    Write-RhwpEvidence $Evidence $proof
}
