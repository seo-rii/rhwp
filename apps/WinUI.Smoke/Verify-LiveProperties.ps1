[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence,
    [Parameter(Mandatory)][string] $Helpers
)
$ErrorActionPreference = 'Stop'
. $Helpers
Add-Type -AssemblyName System.IO.Compression.FileSystem
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$copy = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-live-props-' + [Guid]::NewGuid().ToString('N') + '.hwpx')
$app = $null
$result = [ordered]@{ status = 'failed'; executableSha256 = (Get-FileHash -LiteralPath $exe).Hash }

function Visible($window, [string] $id) {
    $x = Find-RhwpId $window $id
    if ($x -and -not $x.Current.IsOffscreen -and $x.Current.IsEnabled) { $x }
}
function Invoke-Property($window, [string] $id) {
    $el = Visible $window $id
    if (!$el) { throw "The native control $id is unavailable." }
    $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Cell($window, [int] $index = 0) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if ($canvas) {
        Find-RhwpClass $canvas 'DocumentParagraph' | Where-Object {
            $_.Current.AutomationId -match ":t[0-9]+:c${index}:p0$" -and -not $_.Current.IsOffscreen -and $_.Current.Name
        } | Select-Object -First 1
    }
}
function Click-Element($element, [switch] $Right) {
    $rect = $element.Current.BoundingRectangle
    $x = [int]($rect.Left + $rect.Width / 2); $y = [int]($rect.Top + $rect.Height / 2)
    Assert-RhwpForeground $app
    if ($Right) { [RhwpAcceptanceInput]::RightClick($x, $y, $app.Id) } else { [RhwpAcceptanceInput]::Click($x, $y, $app.Id) }
}
function Open-TableProperties($window, [string]$command = 'ContextTableObjectProperties', [string]$field = 'TableObjectRepeatHeader') {
    Click-Element (Cell $window) -Right
    $w = Wait-RhwpState $app 'native table properties command' { param($w) Visible $w $command } 12
    Invoke-Property $w $command
    Wait-RhwpState $app 'modeless table property panel' { param($w) (Find-RhwpId $w $field) -and !(Visible $w 'PropertyApply') } 12
}
function Read-TableFile {
    $zip = [IO.Compression.ZipFile]::OpenRead($copy)
    try {
        $xml = @()
        foreach ($part in @('Contents/section0.xml','Contents/header.xml')) {
            $reader = [IO.StreamReader]::new($zip.GetEntry($part).Open())
            try { $xml += ,([xml]$reader.ReadToEnd()) } finally { $reader.Dispose() }
        }
        $tbl = $xml[0].SelectSingleNode("//*[local-name()='tbl']")
        $edges = @()
        foreach ($c in $tbl.SelectNodes("./*[local-name()='tr']/*[local-name()='tc']")) {
            $id = $c.GetAttribute('borderFillIDRef')
            $fill = $xml[1].SelectSingleNode("//*[local-name()='borderFill' and @id='$id']")
            $edges += ,(@('topBorder','bottomBorder','leftBorder','rightBorder') | ForEach-Object {
                $fill.SelectSingleNode("./*[local-name()='$_']").GetAttribute('type')
            })
        }
        [pscustomobject]@{ repeat = $tbl.GetAttribute('repeatHeader'); cells = $edges;
            width = [int]$tbl.SelectSingleNode("./*[local-name()='sz']").GetAttribute('width');
            text = (@($tbl.SelectNodes(".//*[local-name()='t']") | ForEach-Object InnerText) -join '|') }
    } finally { $zip.Dispose() }
}
function Save-Live([string]$description) {
    $w = Wait-RhwpState $app "$description has a native dirty document" {
        param($w) $app.MainWindowTitle.Contains(' * ') -and (Visible $w 'SaveDocument')
    } 15
    Invoke-Property $w 'SaveDocument'
    $null = Wait-RhwpState $app "$description saved" { !$app.MainWindowTitle.Contains(' * ') } 15
    Read-TableFile
}
try {
    Copy-Item -LiteralPath $Fixture -Destination $copy
    $before = Read-TableFile
    if ($before.cells.Length -lt 3) { throw 'This probe requires the editable multi-cell HWPX fixture.' }
    $app = Start-RhwpProbe $exe $copy
    $w = Wait-RhwpState $app 'visible first and second cell' { param($w) (Cell $w) -and (Cell $w 1) } 30
    Set-RhwpForeground $app
    $w = Open-TableProperties $w
    if ($app.MainWindowTitle.Contains(' * ')) { throw 'Opening the form mutated the document.' }
    Click-Element (Visible $w 'LocalAgentMenu')
    $w = Wait-RhwpState $app 'AI command while the table form is open' { param($w) Visible $w 'OpenLocalAgentChat' } 12
    Invoke-Property $w 'OpenLocalAgentChat'
    $w = Wait-RhwpState $app 'both side tabs with the chat active' {param($w)
        (Visible $w 'SideTabChat') -and (Visible $w 'SideTabProperties') -and (Visible $w 'LocalAgentChatInstruction') -and
            !(Visible $w 'TableObjectRepeatHeader')
    } 12
    $draft = Visible $w 'LocalAgentChatInstruction'
    $draft.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('panel draft')
    Click-Element (Visible $w 'SideTabProperties')
    $w = Wait-RhwpState $app 'same table tab restored' {param($w) Visible $w 'TableObjectRepeatHeader'} 12
    Click-Element (Visible $w 'SideTabChat')
    $w = Wait-RhwpState $app 'retained chat input' {param($w)
        $v=Visible $w 'LocalAgentChatInstruction'
        $v -and $v.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value -eq 'panel draft'
    } 12
    Invoke-Property $w 'CloseLocalAgentChat'
    $w = Wait-RhwpState $app 'closing chat returns to the live table form' {param($w) Visible $w 'TableObjectRepeatHeader'} 12
    $result.sidePanelTabs = 'properties-chat-properties-chat-close'
    $repeat = Find-RhwpId $w 'TableObjectRepeatHeader'
    $repeat.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
    $first = Save-Live 'first header toggle'
    if ($first.repeat -eq $before.repeat) { throw 'The toggle was not saved directly.' }
    $w = Wait-RhwpState $app 'table panel remains open for the second edit' { param($w) Find-RhwpId $w 'TableObjectRepeatHeader' } 12
    (Find-RhwpId $w 'TableObjectRepeatHeader').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
    $second = Save-Live 'return header setting to its original value'
    if ($second.repeat -ne $before.repeat) { throw 'Reverting a live control was lost.' }
    $result.repeatHeader = @($before.repeat, $first.repeat, $second.repeat)
    $w = Open-TableProperties $w 'ContextResizeTableObject' 'TableObjectWidth'
    $width = Find-RhwpId $w 'TableObjectWidth'
    $edits = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Edit)
    $edit = $width.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $edits)
    $edit.SetFocus()
    $mm = [Math]::Max(1, [int][Math]::Floor($before.width * 25.4 / 7200) - 3)
    Send-RhwpKeys $app @(0x11,0x41)
    Send-RhwpDigits $app ([string]$mm)
    if ($app.MainWindowTitle.Contains(' * ')) { throw 'An unfinished number was applied before its commit.' }
    Send-RhwpKeys $app @(0x0D)
    $size = Save-Live 'numeric table width by Enter'
    if ($size.width -ne [int][Math]::Round($mm * 7200 / 25.4)) { throw 'The committed size did not match the typed width.' }
    $result.width = @($before.width, $size.width)
    Invoke-Property $w 'PropertyClose'
    $w = Wait-RhwpState $app 'document after closing table properties' { param($w) (Cell $w) -and !(Visible $w 'PropertyClose') } 12
    Click-Element (Cell $w)
    $null = Wait-RhwpState $app 'cell caret' { param($w) Visible $w 'TableSplitCells' } 12
    Send-RhwpKeys $app @(0x74)
    $null = Wait-RhwpState $app 'first cell selected' { param($w) (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq '셀 1개 선택됨' } 12
    Send-RhwpKeys $app @(0x10,0x27)
    $w = Wait-RhwpState $app 'two selected cells' { param($w) Visible $w 'TableMergeCells' } 12
    $button = Visible $w 'TableCellAppearance'
    if (!$button) {
        Click-Element (Visible (Find-RhwpId $w 'TableContextToolbar') 'MoreButton')
        $w = Wait-RhwpState $app 'table styling in overflow' { param($w) Visible $w 'TableCellAppearance' } 12
        $button = Visible $w 'TableCellAppearance'
    }
    Click-Element $button
    $w = Wait-RhwpState $app 'border menu' { param($w) Visible $w 'TableCellFormat-borders' } 12
    Invoke-Property $w 'TableCellFormat-borders'
    $w = Wait-RhwpState $app 'one style control for all four visible edges' {
        param($w) (Visible $w 'CellAppearance-borderStyle') -and !(Visible $w 'PropertyApply')
    } 12
    $combo = Visible $w 'CellAppearance-borderStyle'
    $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, '파선')
    $w = Wait-RhwpState $app 'dashed style in the visible list' {
        param($w) $w.FindAll([System.Windows.Automation.TreeScope]::Descendants,$condition) |
            Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::ListItem -and !$_.Current.IsOffscreen } | Select-Object -First 1
    } 12
    $item = $w.FindAll([System.Windows.Automation.TreeScope]::Descendants,$condition) |
        Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::ListItem -and !$_.Current.IsOffscreen } | Select-Object -First 1
    $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $expand = $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    if ($expand.Current.ExpandCollapseState -eq [System.Windows.Automation.ExpandCollapseState]::Expanded) { $expand.Collapse() }
    $dashed = Save-Live 'dashed edges on two cells'
    # HWPX LineType2 serializes the model's HWP5 dash (code 2) as DOT.
    foreach ($index in 0,1) {
        $edges = @($dashed.cells[$index])
        if ($edges.Length -ne 4 -or @($edges | Where-Object { $_ -ine 'DOT' }).Length) {
            throw "Cell $index expected four dashed edges (HWPX DOT), saw [$($edges -join ', ')]."
        }
    }
    if (($dashed.cells[2] -join '|') -cne ($before.cells[2] -join '|')) { throw 'Formatting changed an untouched cell.' }
    $w = Wait-RhwpState $app 'clear border preset' { param($w) Visible $w 'CellAppearance-preset-none' } 12
    Invoke-Property $w 'CellAppearance-preset-none'
    $empty = Save-Live 'clear preset in the existing panel'
    foreach ($index in 0,1) { if (@($empty.cells[$index] | Where-Object { $_ -ine 'NONE' }).Length) { throw 'The clear preset missed an edge.' } }
    Invoke-Property $w 'PropertyClose'
    Set-RhwpForeground $app
    Send-RhwpKeys $app @(0x11,0x5A)
    $undo = Save-Live 'a single undo of the preset'
    if ($undo.text -cne $before.text -or (ConvertTo-Json $undo.cells -Compress) -cne (ConvertTo-Json $dashed.cells -Compress)) {
        throw 'Undo did not restore the two cells together or changed table text.'
    }
    $result.firstTwoBorders = @($dashed.cells[0],$empty.cells[0],$undo.cells[0])
    $result.status = 'passed'
}
catch { $result.error = $_.Exception.Message; throw }
finally {
    try { if ($app) { $result.closed = Stop-RhwpProbe $app } }
    finally { Remove-Item $copy -ErrorAction SilentlyContinue; Write-RhwpEvidence $Evidence $result }
}
