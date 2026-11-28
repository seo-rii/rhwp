[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.IO.Compression.FileSystem

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$original = (Resolve-Path -LiteralPath $Fixture).Path
$originalHash = (Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash
$app = $null
$copy = $null
$result = [ordered] @{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    fixtureSha256 = $originalHash.ToLowerInvariant()
}

function Test-TableControl($element) {
    return $element -and -not $element.Current.IsOffscreen -and $element.Current.IsEnabled -and
        -not $element.Current.BoundingRectangle.IsEmpty
}

function Click-TableControl($process, $element) {
    if (-not (Test-TableControl $element) -or $element.Current.ProcessId -ne $process.Id) {
        throw 'The expected table control is not available in the editor.'
    }
    Assert-RhwpForeground $process
    $rect = $element.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($rect.Left + $rect.Width / 2),
        [int]($rect.Top + $rect.Height / 2), $process.Id)
}

function Find-TableDialogButton($window, [string] $buttonName) {
    $type = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Button)
    $name = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, $buttonName)
    $both = [System.Windows.Automation.AndCondition]::new($type, $name)
    foreach ($button in $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $both)) {
        if (Test-TableControl $button) { return $button }
    }
}

function Read-TableDimension($control) {
    if (-not (Test-TableControl $control)) { return $null }
    $pattern = $null
    if ($control.TryGetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern, [ref]$pattern)) {
        return $pattern.Current.Value
    }
    if ($control.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$pattern)) {
        return $pattern.Current.Value
    }
    $edit = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Edit)
    $inner = $control.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $edit)
    if ($inner -and $inner.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$pattern)) {
        return $pattern.Current.Value
    }
}

function Open-ProbeTableDialog($process, $window) {
    Click-TableControl $process (Find-RhwpId $window 'InsertMenu')
    $window = Wait-RhwpState $process 'the Insert Table menu item is enabled for a body caret' {
        param($w)
        return Test-TableControl (Find-RhwpId $w 'InsertTable')
    } 10
    $command = Find-RhwpId $window 'InsertTable'
    if ($command.Current.Name -cne '표 삽입…') { throw 'Unexpected Insert Table menu item name.' }
    $command.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    return Wait-RhwpState $process 'the Insert Table dialog exposes row and column defaults' {
        param($w)
        return (Read-TableDimension (Find-RhwpId $w 'TableRows')) -eq 2 -and
            (Read-TableDimension (Find-RhwpId $w 'TableColumns')) -eq 2 -and
            (Find-TableDialogButton $w '삽입') -and (Find-TableDialogButton $w '취소')
    } 10
}

function Read-TopLevelTableAddresses($window, [switch] $OnlyTwoByTwo) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if ($canvas) {
        foreach ($table in Find-RhwpClass $canvas 'DocumentTable') {
            if ($table.Current.AutomationId -cmatch '^document/Table:(s[0-9]+/p[0-9]+/t[0-9]+)$' -and
                (-not $OnlyTwoByTwo -or $table.Current.Name -ceq '표, 2행 2열')) {
                $Matches[1].Replace('/', ':')
            }
        }
    }
}

function Read-FirstCell($window, [string] $tableAddress) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if (-not $canvas) { return $null }
    $address = "${tableAddress}:c0:p0"
    foreach ($paragraph in Find-RhwpClass $canvas 'DocumentParagraph') {
        if (($paragraph.Current.AutomationId -creplace '^paragraph:r[0-9]+:', '') -ceq $address) {
            return [PSCustomObject]@{ address = $address; text = $paragraph.Current.Name }
        }
    }
}

function Read-HwpxTableContent([string] $path) {
    $archive = [System.IO.Compression.ZipFile]::OpenRead($path)
    try {
        foreach ($entry in $archive.Entries) {
            if ($entry.FullName -cnotmatch '^Contents/section[0-9]+\.xml$') { continue }
            $stream = $entry.Open()
            try {
                $document = [System.Xml.XmlDocument]::new()
                $document.XmlResolver = $null
                $document.Load($stream)
            }
            finally { $stream.Dispose() }
            $tableShape = @(
                foreach ($table in $document.SelectNodes("//*[local-name()='tbl' and not(ancestor::*[local-name()='tbl'])]")) {
                    $firstCell = $table.SelectSingleNode("./*[local-name()='tr']/*[local-name()='tc'][*[local-name()='cellAddr' and @colAddr='0' and @rowAddr='0']]")
                    [PSCustomObject]@{
                        rows = [int]$table.GetAttribute('rowCnt')
                        columns = [int]$table.GetAttribute('colCnt')
                        firstCell = if ($firstCell) {
                            @($firstCell.SelectNodes(".//*[local-name()='t']") | ForEach-Object InnerText) -join ''
                        } else { $null }
                    }
                }
            )
            [PSCustomObject]@{
                section = $entry.FullName
                tables = $tableShape
                originalLabelCount = @($document.SelectNodes("//*[local-name()='t']") |
                    Where-Object { $_.InnerText -ceq '생년월일' }).Count
            }
        }
    }
    finally { $archive.Dispose() }
}

try {
    $copy = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-insert-table-' + [Guid]::NewGuid().ToString('N') + '.hwpx')
    Copy-Item -LiteralPath $original -Destination $copy
    $result.hwpxBefore = @(Read-HwpxTableContent $copy)
    $name = [IO.Path]::GetFileName($copy)
    $app = Start-RhwpProbe $exe $copy
    $window = Wait-RhwpState $app 'the public form has opened with its native table and Insert menu' {
        param($w)
        return $app.MainWindowTitle.Contains($name) -and
            @(Read-TopLevelTableAddresses $w).Count -gt 0 -and (Test-TableControl (Find-RhwpId $w 'InsertMenu'))
    }
    Set-RhwpForeground $app
    $result.before = @(Read-TopLevelTableAddresses $window)
    if (@(Read-TopLevelTableAddresses $window -OnlyTwoByTwo).Count -ne 0) {
        throw 'Expected the public fixture to have no existing top-level 2-by-2 table.'
    }
    $result.insertMenuLabel = (Find-RhwpId $window 'InsertMenu').Current.Name
    if ($result.insertMenuLabel -cne '삽입') { throw 'Unexpected Insert menu name.' }
    (Find-RhwpId $window 'DocumentCanvas').SetFocus()
    Send-RhwpKeys $app @(0x71) # F2 produces a native caret near the start of the public body.
    $window = Wait-RhwpState $app 'the first body caret is ready for insertion' { Test-RhwpFocus $app 'DirectEditorInput' }

    $window = Open-ProbeTableDialog $app $window
    $result.defaultRows = Read-TableDimension (Find-RhwpId $window 'TableRows')
    $result.defaultColumns = Read-TableDimension (Find-RhwpId $window 'TableColumns')
    Click-TableControl $app (Find-TableDialogButton $window '취소')
    $window = Wait-RhwpState $app 'cancelling the table dialog leaves the clean document unchanged' {
        param($w)
        return -not (Find-TableDialogButton $w '취소') -and -not $app.MainWindowTitle.Contains(' * ') -and
            ((@(Read-TopLevelTableAddresses $w) -join ',') -ceq ($result.before -join ','))
    } 10
    $result.cancelledWithoutChange = $true

    $window = Open-ProbeTableDialog $app $window
    Click-TableControl $app (Find-TableDialogButton $window '삽입')
    $window = Wait-RhwpState $app 'inserting the table dirties the document and restores native text focus' {
        return $app.MainWindowTitle.Contains(' * ') -and (Test-RhwpFocus $app 'DirectEditorInput')
    } 14
    $result.firstCellFocusAfterInsert = $true
    $result.tableAddressesBeforeTyping = @(Read-TopLevelTableAddresses $window)

    # The document snapshot is page-scoped. Empty cells may have no exposed
    # paragraph bounds, and insertion may move the previous table off this page.
    Send-RhwpDigits $app '7'
    $window = Wait-RhwpState $app 'one physical key types directly into the new two-by-two first cell' {
        param($w)
        $addresses = @(Read-TopLevelTableAddresses $w -OnlyTwoByTwo)
        return $addresses.Count -eq 1 -and (Read-FirstCell $w $addresses[0]).text -ceq '7'
    } 12
    $result.inserted = @(Read-TopLevelTableAddresses $window -OnlyTwoByTwo)
    $inserted = $result.inserted[0]
    $result.typedInFirstCell = Read-FirstCell $window $inserted
    Send-RhwpKeys $app @(0x11, 0x5A)
    $null = Wait-RhwpState $app 'the first undo removes the typed character' {
        param($w)
        return (Read-FirstCell $w $inserted).text -cne '7' -and
            (Test-RhwpFocus $app 'DirectEditorInput')
    } 12
    # Typing once more into the very same cell proves the first undo kept the
    # table even if the empty cell no longer has page-scoped geometry.
    Send-RhwpDigits $app '8'
    $null = Wait-RhwpState $app 'the unchanged first cell accepts a second physical character after undo' {
        param($w)
        return (Read-FirstCell $w $inserted).text -ceq '8'
    } 12
    $result.firstUndoKeptTable = $true
    Send-RhwpKeys $app @(0x11, 0x5A)
    $null = Wait-RhwpState $app 'the second tested input is also undone' {
        param($w)
        return (Read-FirstCell $w $inserted).text -cne '8' -and
            (Test-RhwpFocus $app 'DirectEditorInput')
    } 12
    Send-RhwpKeys $app @(0x11, 0x5A)
    $window = Wait-RhwpState $app 'a single additional undo removes the entire new table' {
        param($w)
        return ((@(Read-TopLevelTableAddresses $w) -join ',') -ceq ($result.before -join ',')) -and
            @(Read-TopLevelTableAddresses $w -OnlyTwoByTwo).Count -eq 0
    } 12
    $result.singleTableUndoRestoredOriginal = $true

    # Open the menu from the restored body caret and persist a second insertion to the scratch HWPX.
    $window = Open-ProbeTableDialog $app $window
    Click-TableControl $app (Find-TableDialogButton $window '삽입')
    $null = Wait-RhwpState $app 'the second insertion again returns native editor focus' {
        return $app.MainWindowTitle.Contains(' * ') -and (Test-RhwpFocus $app 'DirectEditorInput')
    } 12
    $marker = '7318'
    Send-RhwpDigits $app $marker
    $null = Wait-RhwpState $app 'the cell contains the physical text before save' {
        param($w)
        return (Read-FirstCell $w $inserted).text -ceq $marker
    } 12
    Send-RhwpKeys $app @(0x11, 0x53)
    $null = Wait-RhwpState $app 'Ctrl+S saves the new table to the disposable HWPX' {
        return -not $app.MainWindowTitle.Contains(' * ') -and
            (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -ne $originalHash
    } 20
    $result.hwpxAfter = @(Read-HwpxTableContent $copy)
    $oldLabelCount = ($result.hwpxBefore | Measure-Object -Property originalLabelCount -Sum).Sum
    $newLabelCount = ($result.hwpxAfter | Measure-Object -Property originalLabelCount -Sum).Sum
    $beforeTables = @($result.hwpxBefore | ForEach-Object { foreach ($item in $_.tables) { $item } })
    $afterTables = @($result.hwpxAfter | ForEach-Object { foreach ($item in $_.tables) { $item } })
    $saved = @($afterTables | Where-Object { $_.firstCell -ceq $marker })
    $result.savedXmlSummary = @{
        tablesBefore = $beforeTables.Count; tablesAfter = $afterTables.Count
        originalLabelsBefore = $oldLabelCount; originalLabelsAfter = $newLabelCount
        tablesWithMarker = $saved.Count
    }
    if ($saved.Count -ne 1 -or $saved[0].rows -ne 2 -or $saved[0].columns -ne 2 -or
        $oldLabelCount -lt 1 -or $oldLabelCount -ne $newLabelCount -or
        $afterTables.Count -ne ($beforeTables.Count + 1)) {
        throw 'Saved HWPX did not preserve the original labels and one additional editable 2-by-2 table.'
    }
    $result.savedTableDimensions = $saved[0]
    $savingApp = $app
    $app = $null
    if (-not (Stop-RhwpProbe $savingApp)) { throw 'The first editor did not close cleanly after saving.' }
    $app = Start-RhwpProbe $exe $copy
    $window = Wait-RhwpState $app 'the reopened native HWPX exposes the saved first-cell text' {
        param($w)
        $savedAddress = @(Read-TopLevelTableAddresses $w -OnlyTwoByTwo)
        return $app.MainWindowTitle.Contains($name) -and $savedAddress.Count -eq 1 -and
            (Read-FirstCell $w $savedAddress[0]).text -ceq $marker
    } 30
    $result.reopenedAddress = @(Read-TopLevelTableAddresses $window -OnlyTwoByTwo)[0]
    $result.reopenedCell = Read-FirstCell $window $result.reopenedAddress
    $result.originalFixtureUnchanged = (Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash -eq $originalHash
    if (-not $result.originalFixtureUnchanged) { throw 'The table probe modified the original fixture.' }
    # A new table has meaningful structure even when every cell is empty.
    $reopened = $app
    $app = $null
    if (-not (Stop-RhwpProbe $reopened)) { throw 'The reopened editor did not close cleanly.' }
    $app = Start-RhwpProbe $exe
    $window = Wait-RhwpState $app 'the untitled editor exposes table insertion' {
        param($w)
        return $app.MainWindowTitle.StartsWith('새 문서', [StringComparison]::Ordinal) -and
            (Test-RhwpFocus $app 'DirectEditorInput') -and (Test-TableControl (Find-RhwpId $w 'InsertMenu'))
    } 35
    Set-RhwpForeground $app
    $window = Open-ProbeTableDialog $app $window
    Click-TableControl $app (Find-TableDialogButton $window '삽입')
    $window = Wait-RhwpState $app 'inserting an empty table dirties the untitled editor' {
        return $app.MainWindowTitle.Contains(' * ') -and (Test-RhwpFocus $app 'DirectEditorInput')
    } 12
    $result.tableOnlyAccessibleAddresses = @(Read-TopLevelTableAddresses $window -OnlyTwoByTwo)
    Assert-RhwpForeground $app
    if (-not $app.CloseMainWindow()) { throw 'Could not request close on the table-only document.' }
    $window = Wait-RhwpState $app 'the empty table triggers the normal save confirmation' {
        param($w)
        return (Find-TableDialogButton $w '저장 안함') -and (Find-TableDialogButton $w '취소')
    } 10
    $result.tableOnlyUntitledShowsSavePrompt = $true
    Click-TableControl $app (Find-TableDialogButton $window '저장 안함')
    if (-not $app.WaitForExit(10000)) { throw 'Discarding the new table did not close the editor.' }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    if ($app -and -not $app.HasExited -and $app.MainWindowHandle -ne [IntPtr]::Zero) {
        try {
            $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            $result.lastDocumentStatus = (Find-RhwpId $window 'DocumentStatus').Current.Name
            $result.lastTableAddresses = @(Read-TopLevelTableAddresses $window)
            $result.lastParagraphs = @(Read-RhwpParagraphs $window)
            $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
            $result.lastFocus = if ($focused) {
                @{ id = $focused.Current.AutomationId; name = $focused.Current.Name; processId = $focused.Current.ProcessId }
            }
            if ($inserted) { $result.lastFirstCell = Read-FirstCell $window $inserted }
        }
        catch { $result.diagnosticError = $_.Exception.Message }
    }
    throw
}
finally {
    try {
        if ($app) {
            $result.closed = Stop-RhwpProbe $app
            if (-not $result.closed -and $result.status -eq 'passed') {
                $result.status = 'failed'
                throw 'The reopened test editor did not close cleanly.'
            }
        }
    }
    finally {
        if ($copy) { Remove-Item -LiteralPath $copy -Force -ErrorAction SilentlyContinue }
        Write-RhwpEvidence $Evidence $result
    }
}
