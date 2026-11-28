[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$original = (Resolve-Path -LiteralPath $Fixture).Path
$hash = (Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash
$result = [ordered] @{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
}
$app = $null
$copy = $null
$queryText = '생년월일'
$replacementTextForProbe = 'RHWPReplaceProbe'

function Read-ReplacementNodes($window, [string] $phrase) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if ($canvas) {
        foreach ($p in Find-RhwpClass $canvas 'DocumentParagraph') {
            if ($p.Current.Name -ceq $phrase) {
                [PSCustomObject]@{ id = $p.Current.AutomationId; text = $p.Current.Name }
            }
        }
    }
}

function Set-SearchField($window, [string] $id, [string] $text) {
    $field = Find-RhwpId $window $id
    if (-not $field -or $field.Current.IsOffscreen) { throw "Search field $id is not visible." }
    $pattern = $field.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $pattern.SetValue($text)
}

function Click-SearchAction($process, $window, [string] $id) {
    $button = Find-RhwpId $window $id
    if (-not $button -or $button.Current.IsOffscreen -or -not $button.Current.IsEnabled) {
        throw "Search action $id is unavailable."
    }
    $bounds = $button.Current.BoundingRectangle
    if ($bounds.IsEmpty) { throw "Search action $id has no bounds." }
    Assert-RhwpForeground $process
    [RhwpAcceptanceInput]::Click([int]($bounds.Left + $bounds.Width / 2),
        [int]($bounds.Top + $bounds.Height / 2), $process.Id)
}

function Get-DocumentTextAddresses($nodes) {
    return @($nodes.id | ForEach-Object { $_ -creplace '^paragraph:r[0-9]+:', '' } | Sort-Object)
}

try {
    $app = Start-RhwpProbe $exe
    $window = Wait-RhwpState $app 'the untitled native document enables toolbar Find' {
        param($w)
        $find = Find-RhwpId $w 'FindToolbar'
        return $app.MainWindowTitle.StartsWith('새 문서', [StringComparison]::Ordinal) -and
            (Test-RhwpFocus $app 'DirectEditorInput') -and $find -and $find.Current.IsEnabled -and
            -not $find.Current.IsOffscreen
    } 35
    $result.untitledFindButtonEnabled = $true
    Set-RhwpForeground $app
    Send-RhwpKeys $app @(0x11, 0x48)
    $null = Wait-RhwpState $app 'untitled Ctrl+H opens the editable native replacement panel' {
        param($w)
        $query = Find-RhwpId $w 'SearchQuery'
        $replacement = Find-RhwpId $w 'ReplacementText'
        $all = Find-RhwpId $w 'ReplaceAll'
        return $query -and $query.Current.IsEnabled -and -not $query.Current.IsOffscreen -and
            $replacement -and $replacement.Current.IsEnabled -and -not $replacement.Current.IsOffscreen -and
            $all -and -not $all.Current.IsOffscreen
    } 12
    $result.untitledCtrlHOpenedNativeReplace = $true
    $untitled = $app
    $app = $null
    if (-not (Stop-RhwpProbe $untitled)) { throw 'The untitled replacement test editor did not close cleanly.' }

    $copy = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-replace-all-' + [Guid]::NewGuid().ToString('N') + '.hwpx')
    Copy-Item -LiteralPath $original -Destination $copy
    $app = Start-RhwpProbe $exe $copy
    $window = Wait-RhwpState $app 'the public form exposes two matching Native paragraphs' {
        param($w)
        return $app.MainWindowTitle.Contains([IO.Path]::GetFileName($copy)) -and
            @(Read-ReplacementNodes $w $queryText).Count -eq 2
    }
    Set-RhwpForeground $app
    $result.before = @(Read-ReplacementNodes $window $queryText)
    if (@(Read-ReplacementNodes $window $replacementTextForProbe).Count -ne 0) {
        throw 'The public fixture already contains the replacement marker.'
    }

    Send-RhwpKeys $app @(0x11, 0x48) # Ctrl+H opens the native replacement panel.
    $window = Wait-RhwpState $app 'the replacement panel exposes search and replace fields' {
        param($w)
        $query = Find-RhwpId $w 'SearchQuery'
        $replacement = Find-RhwpId $w 'ReplacementText'
        return $query -and $replacement -and -not $query.Current.IsOffscreen -and -not $replacement.Current.IsOffscreen
    } 8
    Set-SearchField $window 'SearchQuery' $queryText
    Set-SearchField $window 'ReplacementText' $replacementTextForProbe
    $window = Wait-RhwpState $app 'the Native Replace All command is enabled' {
        param($w)
        $button = Find-RhwpId $w 'ReplaceAll'
        return $button -and -not $button.Current.IsOffscreen -and $button.Current.IsEnabled
    } 8
    $result.buttonName = (Find-RhwpId $window 'ReplaceAll').Current.Name
    if ($result.buttonName -cne '모두 바꾸기') { throw 'The Replace All control has an unexpected UIA name.' }

    Click-SearchAction $app $window 'ReplaceAll'
    $window = Wait-RhwpState $app 'the native UI confirms two replaced paragraphs' {
        param($w)
        $status = Find-RhwpId $w 'SearchStatus'
        $expectedStatuses = @(
            '2개 항목을 바꿨습니다.',
            '2개 항목을 바꿨습니다. · 검색할 수 없는 문서 내용이 있습니다.'
        )
        return $status -and $expectedStatuses -ccontains $status.Current.Name -and
            @(Read-ReplacementNodes $w $replacementTextForProbe).Count -eq 2 -and
            @(Read-ReplacementNodes $w $queryText).Count -eq 0
    } 12
    $result.replaceStatus = (Find-RhwpId $window 'SearchStatus').Current.Name
    $result.afterReplace = @(Read-ReplacementNodes $window $replacementTextForProbe)
    if (((Get-DocumentTextAddresses $result.before) -join ',') -cne
        ((Get-DocumentTextAddresses $result.afterReplace) -join ',')) {
        throw 'Replace All did not update the exact two original document addresses.'
    }

    Click-SearchAction $app $window 'CloseSearch'
    $null = Wait-RhwpState $app 'the native search panel is closed' {
        param($w)
        $query = Find-RhwpId $w 'SearchQuery'
        return -not $query -or $query.Current.IsOffscreen
    } 8
    Send-RhwpKeys $app @(0x11, 0x5A) # Exactly one Ctrl+Z undoes the composite command.
    $window = Wait-RhwpState $app 'one undo restores both original document paragraphs' {
        param($w)
        return @(Read-ReplacementNodes $w $queryText).Count -eq 2 -and
            @(Read-ReplacementNodes $w $replacementTextForProbe).Count -eq 0
    } 12
    $result.afterSingleUndo = @(Read-ReplacementNodes $window $queryText)
    if (((Get-DocumentTextAddresses $result.before) -join ',') -cne
        ((Get-DocumentTextAddresses $result.afterSingleUndo) -join ',')) {
        throw 'Undo did not restore both original addresses together.'
    }

    $result.originalFixtureUnchanged = (Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash -eq $hash
    if (-not $result.originalFixtureUnchanged) { throw 'Replace All modified the supplied fixture.' }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    if ($app -and -not $app.HasExited -and $app.MainWindowHandle -ne [IntPtr]::Zero) {
        try {
            $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            $result.lastObservedSearchStatus = (Find-RhwpId $window 'SearchStatus').Current.Name
            $result.lastObservedParagraphs = @(Read-RhwpParagraphs $window)
        }
        catch { $result.diagnosticError = $_.Exception.Message }
    }
    throw
}
finally {
    try { if ($app) { $result.closed = Stop-RhwpProbe $app } }
    finally {
        if ($copy) { Remove-Item -LiteralPath $copy -Force -ErrorAction SilentlyContinue }
        Write-RhwpEvidence $Evidence $result
    }
}
