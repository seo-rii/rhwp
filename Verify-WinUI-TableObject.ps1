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
$hash = (Get-FileHash -LiteralPath $fixturePath -Algorithm SHA256).Hash
$copy = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-table-object-' + [Guid]::NewGuid().ToString('N') + '.hwpx')
$app = $null
$result = [ordered] @{ status = 'failed'; exeSha256 = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant() }

function Find-FirstTableCell($window) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if ($canvas) {
        Find-RhwpClass $canvas 'DocumentParagraph' | Where-Object {
            $_.Current.AutomationId -match '^paragraph:r[0-9]+:s[0-9]+:p[0-9]+:t[0-9]+:c0:p0$' -and
                $_.Current.Name -ceq '1' -and -not $_.Current.IsOffscreen
        } | Select-Object -First 1
    }
}

function Invoke-TableContextCommand($process, $window, [string] $command) {
    $cell = Find-FirstTableCell $window
    if (-not $cell) { throw 'The first text-bearing physical table cell did not appear.' }
    $rect = $cell.Current.BoundingRectangle
    Assert-RhwpForeground $process
    [RhwpAcceptanceInput]::RightClick([int]($rect.Left + $rect.Width / 2), [int]($rect.Top + $rect.Height / 2), $process.Id)
    $window = Wait-RhwpState $process "the physical table context offers $command" {
        param($w)
        $item = Find-RhwpId $w $command
        $item -and -not $item.Current.IsOffscreen -and $item.Current.IsEnabled
    } 10
    (Find-RhwpId $window $command).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Get-TableDialogButton($window, [string] $name) {
    $condition = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $name),
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Button))
    $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { -not $_.Current.IsOffscreen -and $_.Current.IsEnabled } | Select-Object -First 1
}

function Invoke-VisibleButton($button) {
    if (-not $button -or $button.Current.IsOffscreen -or -not $button.Current.IsEnabled) { throw 'The expected object action was unavailable.' }
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Read-SavedTableObject($path) {
    $file = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $reader = [IO.StreamReader]::new($file.GetEntry('Contents/section0.xml').Open())
        try { [xml]$section = $reader.ReadToEnd() }
        finally { $reader.Dispose() }
        $table = $section.SelectSingleNode("//*[local-name()='tbl']")
        [PSCustomObject]@{
            rowCount = [int]$table.GetAttribute('rowCnt')
            columnCount = [int]$table.GetAttribute('colCnt')
            widthHwpUnits = [int]$table.SelectSingleNode("./*[local-name()='sz']").GetAttribute('width')
            repeatHeader = $table.GetAttribute('repeatHeader')
            cells = @($table.SelectNodes(".//*[local-name()='t']") | ForEach-Object InnerText)
        }
    }
    finally { $file.Dispose() }
}

try {
    Copy-Item -LiteralPath $fixturePath -Destination $copy
    $result.original = Read-SavedTableObject $copy
    $app = Start-RhwpProbe $exe $copy
    $window = Wait-RhwpState $app 'the first 3-by-4 table cell is visible' { param($w) Find-FirstTableCell $w } 30
    Set-RhwpForeground $app
    Invoke-TableContextCommand $app $window 'ContextSelectTableObject'
    $window = Wait-RhwpState $app 'the whole-table selection status appears without changing the document' {
        param($w)
        (Find-RhwpId $w 'DocumentStatus').Current.Name -match '표.*선택' -and -not $app.MainWindowTitle.Contains(' * ')
    } 10
    $result.selectedStatus = (Find-RhwpId $window 'DocumentStatus').Current.Name

    Invoke-TableContextCommand $app $window 'ContextResizeTableObject'
    $window = Wait-RhwpState $app 'the whole-table size NumberBox' {
        param($w)
        (Find-RhwpId $w 'TableObjectWidth') -and (Get-TableDialogButton $w '적용')
    } 10
    $width = Find-RhwpId $window 'TableObjectWidth'
    $editType = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
    $textBox = $width.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $editType)
    $textBox.SetFocus()
    $widthMm = [Math]::Floor($result.original.widthHwpUnits * 25.4 / 7200.0) - 5
    Send-RhwpKeys $app @(0x11, 0x41)
    Send-RhwpDigits $app ([string]$widthMm)
    Send-RhwpKeys $app @(0x09)
    Invoke-VisibleButton (Get-TableDialogButton $window '적용')
    $window = Wait-RhwpState $app 'the resizing operation is committed' {
        param($w)
        (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq '표 크기를 변경했습니다.' -and $app.MainWindowTitle.Contains(' * ')
    } 12
    $result.widthMm = $widthMm

    Invoke-TableContextCommand $app $window 'ContextTableObjectProperties'
    $window = Wait-RhwpState $app 'the table properties and repeated header controls' {
        param($w)
        (Find-RhwpId $w 'TableObjectRepeatHeader') -and (Get-TableDialogButton $w '적용')
    } 12
    $checkbox = Find-RhwpId $window 'TableObjectRepeatHeader'
    $toggle = $checkbox.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $toggle.Toggle()
    Invoke-VisibleButton (Get-TableDialogButton $window '적용')
    $window = Wait-RhwpState $app 'the whole-table property operation is committed' {
        param($w)
        (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq '표 속성을 변경했습니다.'
    } 12
    Invoke-VisibleButton (Find-RhwpId $window 'SaveDocument')
    $null = Wait-RhwpState $app 'the saved HWPX contains both object edits' {
        -not $app.MainWindowTitle.Contains(' * ') -and (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -ne $hash
    } 15
    $result.persisted = Read-SavedTableObject $copy
    if ($result.persisted.widthHwpUnits -ne [Math]::Round($widthMm * 7200.0 / 25.4) -or
        $result.persisted.repeatHeader -eq $result.original.repeatHeader -or
        $result.persisted.rowCount -ne $result.original.rowCount -or $result.persisted.columnCount -ne $result.original.columnCount -or
        ($result.persisted.cells -join "`n") -cne ($result.original.cells -join "`n")) {
        throw 'Saved table dimensions, repeated headers, or unchanged table cells did not match.'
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
