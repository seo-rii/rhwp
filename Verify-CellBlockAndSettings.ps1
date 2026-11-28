[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $TableFixture,
    [Parameter(Mandatory)][string] $Evidence,
    [switch] $SettingsOnly
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Invoke-NativeControl($control) {
    if (-not $control -or -not $control.Current.IsEnabled) { throw 'An expected native control is disabled or missing.' }
    $control.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function NativeParagraph($window, [string] $text) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if ($canvas) {
        Find-RhwpClass $canvas 'DocumentParagraph' | Where-Object {
            $_.Current.Name -ceq $text -and -not $_.Current.IsOffscreen -and
                -not $_.Current.BoundingRectangle.IsEmpty
        } | Select-Object -First 1
    }
}

function Click-Element($app, $element, [switch] $Right) {
    Assert-RhwpForeground $app
    if (-not $element -or $element.Current.IsOffscreen) { throw 'The test control is not physically visible.' }
    $r = $element.Current.BoundingRectangle
    $x = [int]($r.X + $r.Width / 2)
    $y = [int]($r.Y + $r.Height / 2)
    if ($Right) { [RhwpAcceptanceInput]::RightClick($x, $y, $app.Id) }
    else { [RhwpAcceptanceInput]::Click($x, $y, $app.Id) }
}

function Wait-CellCount($app, [int] $count) {
    $null = Wait-RhwpState $app "the editor selected $count table cells" {
        param($w)
        (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq "셀 ${count}개 선택됨"
    }
}

function Read-XmlPart($archive, [string] $path) {
    $entry = $archive.GetEntry($path)
    if (-not $entry) { throw "HWPX part is missing: $path" }
    $stream = $entry.Open()
    try {
        $xml = [Xml.XmlDocument]::new()
        $xml.XmlResolver = $null
        $xml.Load($stream)
        return ,$xml
    }
    finally { $stream.Dispose() }
}

function Wait-OwnedSettings($app, [IntPtr] $owner) {
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $handle = [RhwpAcceptanceInput]::GetForegroundWindow()
        if ($handle -ne [IntPtr]::Zero -and $handle -ne $owner) {
            $element = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
            if ($element.Current.ProcessId -eq $app.Id -and $element.Current.Name -ceq '설정' -and
                (Find-RhwpId $element 'EditorTheme')) { return $element }
        }
        Start-Sleep -Milliseconds 125
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'The owned settings window did not appear.'
}

function Select-Setting($combo, [string] $name) {
    $expand = $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expand.Expand()
    $property = [System.Windows.Automation.AutomationElement]::NameProperty
    $condition = [System.Windows.Automation.PropertyCondition]::new($property, $name)
    $deadline = [DateTime]::UtcNow.AddSeconds(8)
    do {
        $item = $combo.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
        if ($item) {
            $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            $expand.Collapse()
            return
        }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Settings choice unavailable: $name"
}

$app = $null
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-cell-edit-' + [Guid]::NewGuid().ToString('N') + '.hwpx')
$settingsPath = Join-Path $env:LOCALAPPDATA 'rhwp/WinUI/settings.json'
$settingsBefore = if (Test-Path -LiteralPath $settingsPath) { [IO.File]::ReadAllBytes($settingsPath) }
$proof = [ordered] @{ status = 'failed'; appSha256 = (Get-FileHash $exe).Hash; sourceRevision = $env:RHWP_APP_SOURCE }
try {
    Copy-Item -LiteralPath $TableFixture -Destination $scratch
    $proof.check = 'open regular table and click first cell'
    $app = Start-RhwpProbe $exe $scratch
    $window = Wait-RhwpState $app $proof.check { param($w) NativeParagraph $w '1' } 60
    Set-RhwpForeground $app
    $pattern = $null
    if ($window.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern, [ref]$pattern) -and
        $pattern.Current.CanMaximize) {
        $pattern.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
        Start-Sleep -Milliseconds 600
    }
    if (-not $SettingsOnly) {
        Click-Element $app (NativeParagraph $window '1')
        $null = Wait-RhwpState $app 'direct editor focus in first table cell' { Test-RhwpFocus $app 'DirectEditorInput' }
        Send-RhwpKeys $app @(0x74) # F5, one cell
        Wait-CellCount $app 1
        Send-RhwpKeys $app @(0x10, 0x27) # Shift+Right, a range
        Wait-CellCount $app 2
        Send-RhwpKeys $app @(0x74) # Whole 3x4 table from range phase
        Wait-CellCount $app 12
        Send-RhwpKeys $app @(0x1B)
        $null = Wait-RhwpState $app 'Escape restores a text caret' { Test-RhwpFocus $app 'DirectEditorInput' }
        $first = (NativeParagraph $window '1').Current.BoundingRectangle
        $last = (NativeParagraph $window '2').Current.BoundingRectangle
        [RhwpAcceptanceInput]::Drag([int]($first.X + $first.Width / 2), [int]($first.Y + $first.Height / 2), $app.Id,
            [int]($last.X + $last.Width / 2 - $first.X - $first.Width / 2),
            [int]($last.Y + $last.Height / 2 - $first.Y - $first.Height / 2))
        Wait-CellCount $app 2
        Send-RhwpKeys $app @(0x1B)
        $proof.cellBlock = [ordered] @{ f5 = 1; shiftRight = 2; wholeTable = 12; drag = 2 }

        $proof.check = 'set 18 pt at a table-cell caret and type a prefix'
        Click-Element $app (NativeParagraph $window '1')
        $null = Wait-RhwpState $app 'editing first cell before applying font size' { Test-RhwpFocus $app 'DirectEditorInput' }
        Send-RhwpKeys $app @(0x24)
        $sizeField = Find-RhwpId $window 'FormattingFontSize'
        if (-not $sizeField -or $sizeField.Current.IsOffscreen) {
            $bar = Find-RhwpId $window 'DocumentCommands'
            Invoke-NativeControl (Find-RhwpId $bar 'MoreButton')
            $proof.usedToolbarOverflow = $true
        }
        $window = Wait-RhwpState $app 'editable size field at a caret' {
            param($w)
            $size = Find-RhwpId $w 'FormattingFontSize'
            $size -and $size.Current.IsEnabled -and -not $size.Current.IsOffscreen
        }
        $size = Find-RhwpId $window 'FormattingFontSize'
        $size.SetFocus()
        $size.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('18')
        Send-RhwpKeys $app @(0x0D)
        $null = Wait-RhwpState $app 'caret regains keyboard focus after changing size' { Test-RhwpFocus $app 'DirectEditorInput' }
        if ($app.MainWindowTitle.Contains(' * ')) { throw 'The caret-only format dirtied the document.' }
        Send-RhwpDigits $app '7'
        $null = Wait-RhwpState $app 'new text appears in the edited first table cell' { param($w) NativeParagraph $w '71' }

        $proof.check = 'insert a nested 2x2 table at the second cell caret'
        Click-Element $app (NativeParagraph $window '2') -Right
        $window = Wait-RhwpState $app 'the cell context menu offers table insertion' {
            param($w)
            $item = Find-RhwpId $w 'ContextInsertTable'
            $item -and $item.Current.IsEnabled -and -not $item.Current.IsOffscreen
        }
        Invoke-NativeControl (Find-RhwpId $window 'ContextInsertTable')
        $window = Wait-RhwpState $app 'table dimensions dialog' { param($w) Find-RhwpId $w 'TableRows' }
        $buttons = Find-RhwpClass $window 'Button'
        $insert = $buttons | Where-Object { $_.Current.Name -ceq '삽입' -and -not $_.Current.IsOffscreen } | Select-Object -First 1
        Invoke-NativeControl $insert
        $window = Wait-RhwpState $app 'native table edit settles before save' {
            param($w)
            $save = Find-RhwpId $w 'SaveDocument'
            $save -and $save.Current.IsEnabled -and -not (Find-RhwpId $w 'TableRows')
        }
        Invoke-NativeControl (Find-RhwpId $window 'SaveDocument')
        $null = Wait-RhwpState $app 'HWPX saved without dirty state' { -not $app.MainWindowTitle.Contains(' * ') }

        $archive = [IO.Compression.ZipFile]::OpenRead($scratch)
        try {
            $section = Read-XmlPart $archive 'Contents/section0.xml'
            $header = Read-XmlPart $archive 'Contents/header.xml'
            $nested = $section.SelectNodes("//*[local-name()='tbl'][ancestor::*[local-name()='tc']]")
            if ($nested.Count -ne 1 -or $nested[0].GetAttribute('rowCnt') -ne '2' -or
                $nested[0].GetAttribute('colCnt') -ne '2') { throw 'Exactly one new 2x2 table should be stored inside a cell.' }
            $fresh = $section.SelectSingleNode("//*[local-name()='run'][*[local-name()='t' and text()='7']]")
            $old = $section.SelectSingleNode("//*[local-name()='run'][*[local-name()='t' and text()='1']]")
            if (-not $fresh -or -not $old) { throw 'Individual inserted and original text runs were not preserved.' }
            $styleId = $fresh.GetAttribute('charPrIDRef')
            $style = $header.SelectSingleNode("//*[local-name()='charPr' and @id='$styleId']")
            if (-not $style -or $style.GetAttribute('height') -ne '1800' -or $old.GetAttribute('charPrIDRef') -eq $styleId) {
                throw 'The typed character did not keep 18 pt separately from the surrounding content.'
            }
            $proof.nestedTable = [ordered] @{ rows = 2; columns = 2; persisted = $true }
            $proof.typingFormat = [ordered] @{ typed = '7'; surrounding = '1'; sizeInHundredthsOfPoint = 1800 }
        }
        finally { $archive.Dispose() }

    }

    $proof.check = 'save default Claude Code and dark theme in owned settings'
    Set-RhwpForeground $app
    $owner = $app.MainWindowHandle
    Click-Element $app (Find-RhwpId $window 'FileMenu')
    $window = Wait-RhwpState $app 'settings is present in the File menu' { param($w) Find-RhwpId $w 'EditorSettings' }
    Invoke-NativeControl (Find-RhwpId $window 'EditorSettings')
    $settings = Wait-OwnedSettings $app $owner
    Select-Setting (Find-RhwpId $settings 'EditorTheme') '어둡게'
    Select-Setting (Find-RhwpId $settings 'DefaultLocalAgent') 'Claude Code'
    Invoke-NativeControl (Find-RhwpId $settings 'PropertyApply')
    $null = Wait-RhwpState $app 'settings JSON saved locally' {
        if (Test-Path -LiteralPath $settingsPath) {
            $saved = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
            $saved.Theme -eq 2 -and $saved.DefaultAgent -eq 1
        }
    }
    if (-not (Stop-RhwpProbe $app)) { throw 'The editor did not close after saving settings.' }
    $app = Start-RhwpProbe $exe $scratch
    $expectedParagraph = if ($SettingsOnly) { '1' } else { '71' }
    $window = Wait-RhwpState $app 'reopen the saved document with the updated settings' {
        param($w) NativeParagraph $w $expectedParagraph
    }
    Set-RhwpForeground $app
    $owner = $app.MainWindowHandle
    Click-Element $app (Find-RhwpId $window 'FileMenu')
    $window = Wait-RhwpState $app 'settings entry after restart' { param($w) Find-RhwpId $w 'EditorSettings' }
    Invoke-NativeControl (Find-RhwpId $window 'EditorSettings')
    $settings = Wait-OwnedSettings $app $owner
    $settingChoices = foreach ($id in @('EditorTheme', 'DefaultLocalAgent')) {
        $combo = Find-RhwpId $settings $id
        $pattern = $combo.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern)
        foreach ($item in $pattern.Current.GetSelection()) { $item.Current.Name }
    }
    if ($settingChoices -cnotcontains '어둡게' -or $settingChoices -cnotcontains 'Claude Code') {
        throw 'The restarted editor did not load the saved preferences.'
    }
    Invoke-NativeControl (Find-RhwpId $settings 'PropertyClose')
    $proof.settings = [ordered] @{ theme = 'dark'; provider = 'Claude Code'; persisted = $true; restarted = $true }
    $proof.status = 'passed'
}
finally {
    if ($app) { $null = Stop-RhwpProbe $app }
    if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Force }
    if ($null -ne $settingsBefore) { [IO.File]::WriteAllBytes($settingsPath, [byte[]]$settingsBefore) }
    elseif (Test-Path -LiteralPath $settingsPath) { Remove-Item -LiteralPath $settingsPath -Force }
    $proof | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $Evidence -Encoding UTF8
}
