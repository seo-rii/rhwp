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
$fixturePath = (Resolve-Path -LiteralPath $Fixture).Path
$copy = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-table-toolbar-' + [Guid]::NewGuid().ToString('N') + '.hwpx')
$app = $null
$result = [ordered] @{
    status = 'failed'
    executableSha256 = (Get-FileHash -LiteralPath $exe).Hash
    fixtureSha256 = (Get-FileHash -LiteralPath $fixturePath).Hash
}

function Find-VisibleCell($window, [int] $index) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if ($canvas) {
        Find-RhwpClass $canvas 'DocumentParagraph' | Where-Object {
            $_.Current.AutomationId -match ":t[0-9]+:c${index}:p0$" -and
            -not $_.Current.IsOffscreen -and $_.Current.Name
        } | Select-Object -First 1
    }
}

function Find-EnabledCommand($window, [string] $id) {
    $element = Find-RhwpId $window $id
    if ($element -and $element.Current.IsEnabled -and -not $element.Current.IsOffscreen) { $element }
}

function Invoke-RhwpCommand($element) {
    if (-not $element) { throw 'The expected table action is unavailable.' }
    $element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Click-RhwpElement($element) {
    if (-not $element) { throw 'The expected physical target is unavailable.' }
    $rect = $element.Current.BoundingRectangle
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Click([int]($rect.Left + $rect.Width / 2),
        [int]($rect.Top + $rect.Height / 2), $app.Id)
}

function Read-Table($path) {
    $file = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $reader = [IO.StreamReader]::new($file.GetEntry('Contents/section0.xml').Open())
        try { [xml]$section = $reader.ReadToEnd() }
        finally { $reader.Dispose() }
        $table = $section.SelectSingleNode("//*[local-name()='tbl']")
        $cells = $table.SelectNodes("./*[local-name()='tr']/*[local-name()='tc']")
        $first = $cells[0]
        $firstSpan = $first.SelectSingleNode("./*[local-name()='cellSpan']")
        [PSCustomObject] @{
            rows = [int]$table.GetAttribute('rowCnt')
            columns = [int]$table.GetAttribute('colCnt')
            cells = $cells.Count
            firstSpan = [int]$firstSpan.GetAttribute('colSpan')
            firstText = (@($first.SelectNodes(".//*[local-name()='t']") | ForEach-Object InnerText) -join '')
        }
    }
    finally { $file.Dispose() }
}

function Save-Table([string] $name) {
    $window = Wait-RhwpState $app "${name} leaves the document dirty" {
        param($w) $app.MainWindowTitle.Contains(' * ') -and (Find-EnabledCommand $w 'SaveDocument')
    } 12
    $hash = (Get-FileHash -LiteralPath $copy).Hash
    Invoke-RhwpCommand (Find-EnabledCommand $window 'SaveDocument')
    $null = Wait-RhwpState $app "${name} changes the saved HWPX" {
        -not $app.MainWindowTitle.Contains(' * ') -and (Get-FileHash -LiteralPath $copy).Hash -ne $hash
    } 15
    Read-Table $copy
}

try {
    Copy-Item -LiteralPath $fixturePath -Destination $copy
    $original = Read-Table $copy
    $result.original = $original
    if ($original.rows -lt 2 -or $original.columns -lt 2 -or $original.firstSpan -ne 1) {
        throw 'The proof needs at least two unmerged cells in the first row.'
    }
    $app = Start-RhwpProbe $exe $copy
    $window = Wait-RhwpState $app 'the first two table cells are visible' {
        param($w) (Find-VisibleCell $w 0) -and (Find-VisibleCell $w 1)
    } 30
    if (Find-EnabledCommand $window 'TableSplitCells') { throw 'The table toolbar appeared before a table was active.' }
    Set-RhwpForeground $app
    $first = Find-VisibleCell $window 0
    $second = Find-VisibleCell $window 1
    $firstText = $first.Current.Name
    $secondText = $second.Current.Name
    Click-RhwpElement $first
    $window = Wait-RhwpState $app 'table tools appear for the caret with merge disabled' {
        param($w)
        (Find-EnabledCommand $w 'TableSplitCells') -and -not (Find-EnabledCommand $w 'TableMergeCells')
    } 10
    Send-RhwpKeys $app @(0x74) # F5 enters cell selection.
    $null = Wait-RhwpState $app 'F5 selects one cell' {
        param($w) (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq '셀 1개 선택됨'
    } 10
    Send-RhwpKeys $app @(0x10, 0x27)
    $window = Wait-RhwpState $app 'two selected cells enable merge' {
        param($w) Find-EnabledCommand $w 'TableMergeCells'
    } 10
    Invoke-RhwpCommand (Find-EnabledCommand $window 'TableMergeCells')
    $result.merged = Save-Table 'merge'
    if ($result.merged.cells -ne ($original.cells - 1) -or $result.merged.firstSpan -ne 2 -or
        $result.merged.firstText -cne ($firstText + $secondText)) {
        throw 'The native merge did not preserve both cell texts and write a two-column span.'
    }

    $window = Wait-RhwpState $app 'split remains available in the merged table' {
        param($w) Find-EnabledCommand $w 'TableSplitCells'
    } 10
    Invoke-RhwpCommand (Find-EnabledCommand $window 'TableSplitCells')
    $window = Wait-RhwpState $app 'the native split dialog shows the row and column fields' {
        param($w) (Find-RhwpId $w 'TableSplitRows') -and (Find-RhwpId $w 'TableSplitColumns')
    } 10
    $name = [System.Windows.Automation.AutomationElement]::NameProperty
    $condition = [System.Windows.Automation.PropertyCondition]::new($name, '나누기')
    $button = $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button } |
        Select-Object -First 1
    Invoke-RhwpCommand $button
    $result.split = Save-Table 'split'
    if ($result.split.cells -ne $original.cells -or $result.split.firstSpan -ne 1 -or
        $result.split.firstText -cne $result.merged.firstText) {
        throw 'The native split did not write the two requested cells while preserving their text.'
    }

    $window = Wait-RhwpState $app 'row and column insert menu is available' {
        param($w) Find-EnabledCommand $w 'TableInsertRowColumn'
    } 10
    Click-RhwpElement (Find-EnabledCommand $window 'TableInsertRowColumn')
    $window = Wait-RhwpState $app 'insert row below command is visible' {
        param($w) Find-EnabledCommand $w 'TableInsertRowBelow'
    } 10
    Invoke-RhwpCommand (Find-EnabledCommand $window 'TableInsertRowBelow')
    $result.inserted = Save-Table 'insert row'
    if ($result.inserted.rows -ne ($original.rows + 1) -or $result.inserted.columns -ne $original.columns) {
        throw 'The insert command did not add one table row.'
    }

    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    try { if ($app) { $result.closed = Stop-RhwpProbe $app } }
    finally {
        Remove-Item -LiteralPath $copy -ErrorAction SilentlyContinue
        Write-RhwpEvidence $Evidence $result
    }
}
