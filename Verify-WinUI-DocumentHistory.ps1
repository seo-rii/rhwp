[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Evidence
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.IO.Compression.FileSystem

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$root = [System.Windows.Automation.AutomationElement]::RootElement
$scope = [System.Windows.Automation.TreeScope]::Descendants
$controlType = [System.Windows.Automation.AutomationElement]::ControlTypeProperty
$appData = Join-Path $env:LOCALAPPDATA 'rhwp/WinUI'
$preferences = Join-Path $appData 'settings.json'
$store = Join-Path $appData 'History'
$label = 'rhwp-proof-' + [guid]::NewGuid().ToString('N')
$probeDir = Join-Path ([IO.Path]::GetTempPath()) $label
$document = Join-Path $probeDir 'history-probe.hwpx'
$backup = [IO.Path]::ChangeExtension($document, '.bak')
$app = $null
$originalSettings = $null
$hadSettings = $false
$launched = $false
$result = [ordered]@{ status = 'failed'; executableSha256 = (Get-FileHash -LiteralPath $exe).Hash }

function Get-OwnedWindows {
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ProcessIdProperty, [int]$app.Id)
    $root.FindAll([System.Windows.Automation.TreeScope]::Children, $condition)
}
function Get-Control([string] $id) {
    foreach ($window in Get-OwnedWindows) {
        try {
            $e = Find-RhwpId $window $id
            if ($e -and -not $e.Current.IsOffscreen) { return $e }
        } catch [System.Windows.Automation.ElementNotAvailableException] {}
    }
    return $null
}
function Wait-For([string] $name, [scriptblock] $condition, [int] $seconds = 18) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    do {
        $app.Refresh()
        if ($app.HasExited) { throw "The editor exited during $name." }
        try { $value = & $condition; if ($value) { return $value } }
        catch [System.Windows.Automation.ElementNotAvailableException] {}
        Start-Sleep -Milliseconds 180
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out during $name."
}
function Ready([string] $id) {
    Wait-For $id { $c = Get-Control $id; if ($c -and $c.Current.IsEnabled) { $c } }
}
function Click-Ui($e) {
    $r = $e.Current.BoundingRectangle
    if ($r.IsEmpty -or $r.Width -le 0 -or $r.Height -le 0 -or $e.Current.ProcessId -ne $app.Id) {
        throw "The control has no clickable bounds [$($e.Current.Name)]."
    }
    $point = [System.Windows.Point]::new(0.0, 0.0)
    if (-not $e.TryGetClickablePoint([ref]$point)) { $point = [System.Windows.Point]::new($r.X + $r.Width / 2, $r.Y + $r.Height / 2) }
    $result.lastClick = [ordered]@{ name=$e.Current.Name; id=$e.Current.AutomationId; bounds=$r.ToString(); x=$point.X; y=$point.Y }
    [RhwpAcceptanceInput]::Click([int]$point.X, [int]$point.Y, $app.Id)
}
function Invoke-Ui($e) {
    $p = $null
    if ($e.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$p)) { $p.Invoke() }
    else { Click-Ui $e }
}
function Item($list, [string] $text) {
    $c = [System.Windows.Automation.PropertyCondition]::new($controlType, [System.Windows.Automation.ControlType]::ListItem)
    foreach ($item in $list.FindAll($scope, $c)) {
        if ($item.Current.Name.Contains($text)) { return $item }
        foreach ($child in $item.FindAll($scope, [System.Windows.Automation.Condition]::TrueCondition)) {
            if ($child.Current.Name.Contains($text)) { return $item }
        }
    }
    return $null
}
function Select-Ui($e) {
    $p = $null
    if ($e.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$p)) { $p.Select() }
    else { Click-Ui $e }
}
function Set-Text($e, [string] $text) {
    $p = $null
    if ($e.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$p) -and -not $p.Current.IsReadOnly) {
        $p.SetValue($text); return
    }
    $edit = $e.FindFirst($scope, [System.Windows.Automation.PropertyCondition]::new($controlType, [System.Windows.Automation.ControlType]::Edit))
    if (-not $edit) { throw "The control does not expose an editable value." }
    $edit.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($text)
}
function BodyParagraph($w, [string] $needle) {
    $canvas = Find-RhwpId $w 'DocumentCanvas'
    if (-not $canvas) { return $null }
    foreach ($p in Find-RhwpClass $canvas 'DocumentParagraph') {
        if (-not $p.Current.IsOffscreen -and $p.Current.Name.Contains($needle)) { return $p }
    }
    return $null
}
function Open-History([bool] $shortcut) {
    if ($shortcut) {
        Set-RhwpForeground $app
        Send-RhwpKeys $app @(0x11,0x10,0x48)
    } else {
        Set-RhwpForeground $app
        $targetHandle = $app.MainWindowHandle
        $null = Wait-For 'the editor regains the foreground after its settings window closes' {
            [RhwpAcceptanceInput]::GetForegroundWindow() -eq $targetHandle
        }
        $menu = Ready 'EditMenu'
        $expand = $null
        if ($menu.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$expand)) { $expand.Expand() }
        else { Click-Ui $menu }
        Invoke-Ui (Ready 'DocumentHistoryMenu')
    }
    return (Ready 'HistoryLabel')
}
function Page-Scroll($w) {
    $element = Find-RhwpId $w 'DocumentCanvas'
    $walk = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    while ($element) {
        $pattern = $null
        if ($element.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$pattern) -and $pattern.Current.VerticallyScrollable) { return $pattern }
        $element = $walk.GetParent($element)
    }
    return $null
}
function ArchiveText([string] $path) {
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $reader = [IO.StreamReader]::new($zip.GetEntry('Contents/section0.xml').Open())
        try { [xml]$xml = $reader.ReadToEnd() } finally { $reader.Dispose() }
        return (($xml.SelectNodes("//*[local-name()='t']") | ForEach-Object { $_.InnerText }) -join '')
    } finally { $zip.Dispose() }
}
function Own-HistoryFiles {
    if (-not (Test-Path -LiteralPath $store)) { return }
    foreach ($file in Get-ChildItem -LiteralPath $store -Filter '*.history' -File) {
        # Read only the bounded JSON header. Other documents' snapshots need not be decompressed.
        try {
            $stream = [IO.File]::OpenRead($file.FullName)
            try {
                $reader = [IO.BinaryReader]::new($stream)
                $n = $reader.ReadInt32()
                if ($n -gt 0 -and $n -le 262144) {
                    $header = [Text.Encoding]::UTF8.GetString($reader.ReadBytes($n)) | ConvertFrom-Json
                    if ([string]$header.Label -ceq $label) { $file.FullName }
                }
            } finally { $stream.Dispose() }
        } catch [IO.IOException] {}
    }
}

try {
    # The production app redirects activation to an existing process. Keep this proof scoped to its own instance and file.
    if (Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($exe)) -ErrorAction SilentlyContinue) {
        throw 'Run this probe after the other editor proof has closed.'
    }
    if ((Test-Path -LiteralPath $store) -and @(Get-ChildItem -LiteralPath $store -File -Filter '*.history').Count -ge 24) {
        throw 'Use the Windows proof profile with room for a test entry. A full history store would prune an existing version.'
    }
    $hadSettings = Test-Path -LiteralPath $preferences
    if ($hadSettings) { $originalSettings = [IO.File]::ReadAllBytes($preferences) }
    $null = [IO.Directory]::CreateDirectory($probeDir)
    [IO.File]::WriteAllBytes($document, [Convert]::FromBase64String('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'))
    $before = (Get-FileHash -LiteralPath $document).Hash
    $app = Start-RhwpProbe $exe $document
    $launched = $true
    $main = Wait-RhwpState $app 'temporary two-page document opens' { param($w) BodyParagraph $w 'Rhwp history proof first page' }

    Click-Ui (Ready 'FileMenu')
    Invoke-Ui (Ready 'EditorSettings')
    Select-Ui (Ready 'SettingsFilesTab')
    $setting = Ready 'AutoSaveOriginal'
    $toggle = $setting.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if ($toggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) { $toggle.Toggle() }
    $interval = Ready 'AutoSaveIntervalMinutes'
    $range = $null
    if ($interval.TryGetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern, [ref]$range) -and -not $range.Current.IsReadOnly) {
        $range.SetValue(1)
    } else { Set-Text $interval '1'; $setting.SetFocus() }
    Invoke-Ui (Ready 'PropertyApply')
    $null = Wait-For 'saved one-minute original autosave setting' {
        if (-not (Get-Control 'AutoSaveOriginal') -and (Test-Path -LiteralPath $preferences)) {
            $s = [IO.File]::ReadAllText($preferences) | ConvertFrom-Json
            $s.AutoSaveOriginal -eq $true -and $s.AutoSaveIntervalMinutes -eq 1
        }
    }
    $result.oneMinutePreference = $true

    $result.stage = 'record a named version from the Edit menu'
    Set-Text (Open-History $false) $label
    $result.stage = 'save the named history entry'
    Invoke-Ui (Ready 'HistorySave')
    $null = Wait-For 'named version persisted and listed' {
        $list = Get-Control 'HistoryEntries'
        $list -and (Item $list $label) -and @(Own-HistoryFiles).Count -eq 1
    }
    Invoke-Ui (Ready 'PropertyClose')
    $main = Wait-RhwpState $app 'the original editor regains its document surface' {
        param($w) -not (Get-Control 'HistoryLabel') -and (BodyParagraph $w 'Rhwp history proof first page')
    }
    Set-RhwpForeground $app
    $result.stage = 'focus the first page paragraph'
    Click-Ui (BodyParagraph $main 'Rhwp history proof first page')
    $null = Wait-RhwpState $app 'the clicked paragraph accepts text' { Test-RhwpFocus $app 'DirectEditorInput' }
    Send-RhwpKeys $app @(0x23)
    $digits = (Get-Random -Minimum 1000000 -Maximum 9999999).ToString([Globalization.CultureInfo]::InvariantCulture)
    Send-RhwpDigits $app $digits
    $main = Wait-RhwpState $app 'document exposes the committed edit' { param($w) BodyParagraph $w $digits }
    $result.uniqueLabelRecorded = $true

    $scroll = Page-Scroll $main
    if (-not $scroll) { throw 'The two-page editor did not expose a vertically scrollable document.' }
    $scroll.SetScrollPercent(-1.0, 100.0)
    $main = Wait-RhwpState $app 'document is at the second-page end before comparison' {
        param($w) $sp = Page-Scroll $w; $sp -and $sp.Current.VerticalScrollPercent -gt 90
    }
    $result.scrollBefore = (Page-Scroll $main).Current.VerticalScrollPercent
    $result.stage = 'reopen history via the shortcut for comparison'
    $null = Open-History $true
    $row = Wait-For 'specific saved version available' { $list = Get-Control 'HistoryEntries'; if ($list) { Item $list $label } }
    Select-Ui $row
    Invoke-Ui (Ready 'HistoryCompare')
    $diff = Wait-For 'a real comparison result contains the edited text' {
        $list = Get-Control 'HistoryDifferences'; if ($list) { Item $list $digits }
    }
    $result.stage = 'activate the matching change'
    Click-Ui $diff
    $main = Wait-RhwpState $app 'comparison scrolls back to the changed first page' {
        param($w) $sp = Page-Scroll $w; $sp -and $sp.Current.VerticalScrollPercent -lt 60
    }
    $result.scrollAfter = (Page-Scroll $main).Current.VerticalScrollPercent
    $result.comparisonAndNavigation = $true
    $list = Ready 'HistoryEntries'
    $row = Item $list $label
    if (-not $row) { throw 'The specifically named test entry is no longer selected.' }
    Select-Ui $row
    Invoke-Ui (Ready 'HistoryDelete')
    $null = Wait-For 'only the named history entry was removed from disk and the list' {
        $list = Get-Control 'HistoryEntries'; $list -and -not (Item $list $label) -and @(Own-HistoryFiles).Count -eq 0
    }
    Invoke-Ui (Ready 'PropertyClose')
    $result.singleVersionDeleted = $true

    $null = Wait-For 'automatic save writes the edited original and preserves its previous bytes in .bak' {
        if (Test-Path -LiteralPath $backup -PathType Leaf) {
            try { (Get-FileHash -LiteralPath $backup).Hash -eq $before -and
                (Get-FileHash -LiteralPath $document).Hash -ne $before -and (ArchiveText $document).Contains($digits) }
            catch [IO.IOException] { $false }
        }
    } 105
    $result.originalSha256 = $before
    $result.backupSha256 = (Get-FileHash -LiteralPath $backup).Hash
    $result.autoSavedSha256 = (Get-FileHash -LiteralPath $document).Hash
    $result.status = 'passed'
} catch {
    $result.error = $_.Exception.Message
    throw
} finally {
    try { $result.cleanExit = Stop-RhwpProbe $app }
    finally {
        if ($launched) {
            if ($hadSettings) { [IO.File]::WriteAllBytes($preferences, $originalSettings) }
            elseif (Test-Path -LiteralPath $preferences) { [IO.File]::Delete($preferences) }
            foreach ($file in @(Own-HistoryFiles)) { [IO.File]::Delete($file) }
        }
        if (Test-Path -LiteralPath $probeDir) { Remove-Item -LiteralPath $probeDir -Recurse -Force }
        Write-RhwpEvidence $Evidence $result
    }
}
