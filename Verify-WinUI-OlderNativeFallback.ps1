[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$document = (Resolve-Path -LiteralPath $Fixture).Path
$result = [ordered]@{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    nativeSourceRevision = $env:RHWP_SKIA_SOURCE
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
}
$app = $null

function Is-ActionShown($window, [string] $id) {
    $action = Find-RhwpId $window $id
    return $action -and -not $action.Current.IsOffscreen -and -not $action.Current.BoundingRectangle.IsEmpty
}

try {
    $app = Start-RhwpProbe $exe $document
    $window = Wait-RhwpState $app 'the old Native DLL opens the HWPX document' {
        param($w)
        return $app.MainWindowTitle.Contains([IO.Path]::GetFileName($document)) -and
            @(Read-RhwpParagraphs $w).Count -gt 0
    }
    Set-RhwpForeground $app
    $result.createTableVisible = Is-ActionShown $window 'InsertMenu'
    Send-RhwpKeys $app @(0x11, 0x48)
    $window = Wait-RhwpState $app 'the legacy replacement panel opens' {
        param($w)
        return (Is-ActionShown $w 'SearchQuery') -and (Is-ActionShown $w 'ReplacementText') -and
            (Is-ActionShown $w 'ReplaceMatch')
    } 12
    $result.legacyReplaceVisible = Is-ActionShown $window 'ReplaceMatch'
    $result.replaceAllVisible = Is-ActionShown $window 'ReplaceAll'
    if ($result.createTableVisible -or $result.replaceAllVisible -or -not $result.legacyReplaceVisible) {
        throw 'The old Native library exposed an unsupported capability or lost legacy replacement.'
    }
    $openedDocument = $app
    $app = $null
    if (-not (Stop-RhwpProbe $openedDocument)) { throw 'The fallback HWPX did not close cleanly.' }
    $app = Start-RhwpProbe $exe
    $window = Wait-RhwpState $app 'an untitled fallback editor exposes enabled toolbar Find' {
        param($w)
        $find = Find-RhwpId $w 'FindToolbar'
        return (Test-RhwpFocus $app 'DirectEditorInput') -and $find -and $find.Current.IsEnabled -and
            (Is-ActionShown $w 'FindToolbar')
    } 30
    Set-RhwpForeground $app
    Send-RhwpKeys $app @(0x11, 0x48)
    $window = Wait-RhwpState $app 'Ctrl+H opens the legacy replacement panel in an untitled editor' {
        param($w)
        return (Is-ActionShown $w 'SearchQuery') -and (Is-ActionShown $w 'ReplacementText')
    } 12
    $result.untitledFindAndReplace = $true
    $result.untitledReplaceAllVisible = Is-ActionShown $window 'ReplaceAll'
    if ($result.untitledReplaceAllVisible) { throw 'Untitled fallback exposed an unsupported Replace All command.' }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    try {
        if ($app) {
            $result.closed = Stop-RhwpProbe $app
            if (-not $result.closed -and $result.status -eq 'passed') {
                $result.status = 'failed'
                throw 'The fallback test editor did not close cleanly.'
            }
        }
    }
    finally { Write-RhwpEvidence $Evidence $result }
}
