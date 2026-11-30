[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppPath,
    [Parameter(Mandatory)][string]$Fixture,
    [Parameter(Mandatory)][string]$Helpers,
    [Parameter(Mandatory)][string]$Evidence
)
$ErrorActionPreference='Stop'
. $Helpers
. (Join-Path $PSScriptRoot 'PhysicalProbeForeground.ps1')
$exe=(Resolve-Path -LiteralPath $AppPath).Path
$profilePath=Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'rhwp\WinUI'
if (@(Get-Process -Name 'Rhwp.WinUI' -ErrorAction SilentlyContinue).Count -or
    ((Test-Path -LiteralPath $profilePath) -and @(Get-ChildItem -LiteralPath $profilePath -Force).Count)) {
    throw 'Use the isolated interactive test profile. This test restarts the editor with unsaved sample documents.'
}
$manifest=Join-Path $profilePath 'workspace\workspace.json'
$sample=Join-Path ([IO.Path]::GetTempPath()) ('rhwp-restart-'+[Guid]::NewGuid().ToString('N')+[IO.Path]::GetExtension($Fixture))
$label='복원 '+[Guid]::NewGuid().ToString('N').Substring(0,8)
$marker=(Get-Random -Minimum 10000000 -Maximum 99999999).ToString()
$app=$null
$report=[ordered]@{status='failed';stage='open';executableSha256=(Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash}

function Visible($root,[string]$id) {
    $ae=[System.Windows.Automation.AutomationElement]
    $condition=[System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty,$id),
        [System.Windows.Automation.PropertyCondition]::new($ae::IsOffscreenProperty,$false))
    foreach ($element in $root.FindAll([System.Windows.Automation.TreeScope]::Descendants,$condition)) {
        $bounds=$element.Current.BoundingRectangle
        if (!$bounds.IsEmpty -and $bounds.Width -gt 0 -and $bounds.Height -gt 0) { return $element }
    }
}
function Activate-Control($element) {
    if (!$element -or !$element.Current.IsEnabled) { throw 'A requested editor control is unavailable.' }
    $invoke=$null
    if ($element.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern,[ref]$invoke)) { $invoke.Invoke(); return }
    Assert-RhwpForeground $app
    $bounds=$element.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($bounds.Left+$bounds.Width/2),[int]($bounds.Top+$bounds.Height/2),$app.Id)
}
function Open-MenuCommand([string]$menu,[string]$command) {
    $window=Wait-RhwpState $app $menu { param($w) Visible $w $menu }
    $bounds=(Visible $window $menu).Current.BoundingRectangle
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Click([int]($bounds.Left+$bounds.Width/2),[int]($bounds.Top+$bounds.Height/2),$app.Id)
    $window=Wait-RhwpState $app $command { param($w) Visible $w $command }
    Activate-Control (Visible $window $command)
}
function Read-VisibleParagraphs($window) {
    $canvas=Visible $window 'DocumentCanvas'
    if ($canvas) {
        foreach ($paragraph in (Find-RhwpClass $canvas 'DocumentParagraph')) {
            if (!$paragraph.Current.IsOffscreen) { $paragraph.Current.Name }
        }
    }
}
function Focus-Paragraph([string]$contains) {
    $window=Wait-RhwpState $app 'editable document paragraph' { param($w)
        @(Read-VisibleParagraphs $w | Where-Object { $_ -and $_.Contains($contains) }).Count -gt 0
    }
    $paragraph=Find-RhwpClass (Visible $window 'DocumentCanvas') 'DocumentParagraph' |
        Where-Object { !$_.Current.IsOffscreen -and !$_.Current.BoundingRectangle.IsEmpty -and $_.Current.Name -and $_.Current.Name.Contains($contains) } |
        Select-Object -First 1
    if (!$paragraph) { throw 'The sample has no visible paragraph for the caret.' }
    $bounds=$paragraph.Current.BoundingRectangle
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Click([int]($bounds.Left+$bounds.Width/2),[int]($bounds.Top+$bounds.Height/2),$app.Id)
    $null=Wait-RhwpState $app 'native input focus' { Test-RhwpFocus $app 'DirectEditorInput' }
}
function Journal {
    try { return ([IO.File]::ReadAllText($manifest) | ConvertFrom-Json) }
    catch [IO.IOException] { return $null }
}
function Active-Tab($state) {
    if (!$state) { return $null }
    $window=@($state.Windows | Where-Object { $_.Id -eq $state.ActiveWindow }) | Select-Object -First 1
    if ($window) { return @($window.Tabs | Where-Object { $_.Id -eq $window.ActiveTab }) | Select-Object -First 1 }
}
function Visible-TabNames($window) {
    $tabs=Find-RhwpId $window 'DocumentTabs'
    if (!$tabs) { return }
    $ae=[System.Windows.Automation.AutomationElement]
    $condition=[System.Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty,'DocumentTab')
    foreach ($item in $tabs.FindAll([System.Windows.Automation.TreeScope]::Descendants,$condition)) {
        if (!$item.Current.IsOffscreen -and $item.Current.BoundingRectangle.Width -gt 0) { $item.Current.Name }
    }
}
try {
    Copy-Item -LiteralPath $Fixture -Destination $sample
    $originalHash=(Get-FileHash -LiteralPath $sample -Algorithm SHA256).Hash
    $app=Start-RhwpProbe $exe $sample
    $null=Wait-RhwpState $app 'original sample loaded' { param($w)
        $app.MainWindowTitle.Contains([IO.Path]::GetFileName($sample)) -and @(Read-VisibleParagraphs $w | Where-Object { $_ }).Count
    }
    Set-RhwpForeground $app
    Focus-Paragraph ''
    Send-RhwpKeys $app @(0x23)
    Send-RhwpDigits $app $marker
    $null=Wait-RhwpState $app 'unsaved source contents' { param($w) @(Read-VisibleParagraphs $w | Where-Object { $_ -and $_.Contains($marker) }).Count }
    $report.stage='restore a history version into another tab'
    Send-RhwpKeys $app @(0x11,0x10,0x48)
    $null=Wait-RhwpState $app 'owned history window' {
        if ([RhwpAcceptanceInput]::IsForegroundProcess($app.Id)) {
            $root=[System.Windows.Automation.AutomationElement]::FromHandle([RhwpAcceptanceInput]::GetForegroundWindow())
            Visible $root 'HistoryLabel'
        }
    }
    $history=[System.Windows.Automation.AutomationElement]::FromHandle([RhwpAcceptanceInput]::GetForegroundWindow())
    (Visible $history 'HistoryLabel').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($label)
    Activate-Control (Visible $history 'HistorySave')
    $null=Wait-RhwpState $app 'captured history revision available' { (Visible $history 'HistoryRestore').Current.IsEnabled }
    Activate-Control (Visible $history 'HistoryRestore')
    $null=Wait-RhwpState $app 'independently restored history tab' { param($w)
        $report.historyTabs=@(Visible-TabNames $w)
        $report.historyMarkerVisible=@(Read-VisibleParagraphs $w | Where-Object { $_ -and $_.Contains($marker) }).Count -gt 0
        $report.historyTabs.Count -eq 2 -and $report.historyTabs[0].Contains([IO.Path]::GetFileName($sample)) -and
            $report.historyTabs[1].Contains($label) -and $app.MainWindowTitle.Contains($label) -and $report.historyMarkerVisible
    }
    Set-RhwpForeground $app
    Focus-Paragraph $marker
    Send-RhwpKeys $app @(0x23)
    Send-RhwpKeys $app @(0x25)
    $window=Wait-RhwpState $app 'zoom control' { param($w) Visible $w 'ZoomValue' }
    Activate-Control (Visible $window 'ZoomValue')
    $window=Wait-RhwpState $app 'zoom entry' { param($w) Visible $w 'StatusZoomInput' }
    (Visible $window 'StatusZoomInput').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('125')
    Activate-Control (Visible $window 'StatusZoomSubmit')
    Open-MenuCommand 'LocalAgentMenu' 'OpenLocalAgentChat'
    $report.stage='capture active tabs, caret and panel before interruption'
    $null=Wait-RhwpState $app 'published dirty workspace with active chat' { param($w)
        $state=Journal; $tab=Active-Tab $state
        $tab -and @($state.Windows[0].Tabs).Count -eq 2 -and $tab.Dirty -and $tab.Title.Contains($label) -and
            $tab.Snapshot.ByteLength -gt 0 -and $tab.View.Selection.Focus.ScalarOffset -gt 0 -and
            [math]::Abs($tab.View.Zoom-1.25) -lt .001 -and $tab.View.ActivePanel -eq 'Chat' -and (Visible $w 'LocalAgentChat')
    } 45
    $before=Journal; $focus=(Active-Tab $before).View.Selection.Focus
    $tabIds=@($before.Windows[0].Tabs | ForEach-Object { $_.Id })
    $names=@(Visible-TabNames ([System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)))
    if ($names.Count -ne 2) { throw 'The two history/source tabs are not visible.' }
    $published=(Get-Item -LiteralPath $manifest).LastWriteTimeUtc
    $app.Kill()
    if (!$app.WaitForExit(10000)) { throw 'The exact probe process did not exit.' }
    $app.Dispose(); $app=$null
    $report.stage='restart without document arguments'
    $app=Start-RhwpProbe $exe
    $null=Wait-RhwpState $app 'visible restored tab, contents, zoom and chat' { param($w)
        $restoredNames=@(Visible-TabNames $w)
        $app.MainWindowTitle.Contains($label) -and $restoredNames.Count -eq 2 -and
            $restoredNames[0] -ceq $names[0] -and $restoredNames[1] -ceq $names[1] -and
            @(Read-VisibleParagraphs $w | Where-Object { $_ -and $_.Contains($marker) }).Count -gt 0 -and
            (Visible $w 'ZoomValue').Current.Name -match '125' -and (Visible $w 'LocalAgentChat')
    } 45
    $null=Wait-RhwpState $app 'restored process published the same active selection' {
        if ((Get-Item -LiteralPath $manifest).LastWriteTimeUtc -le $published) { return $false }
        $after=Journal; $tab=Active-Tab $after; $position=$tab.View.Selection.Focus
        $tab -and $after.ActiveWindow -eq $before.ActiveWindow -and $after.Windows[0].ActiveTab -eq $before.Windows[0].ActiveTab -and
            $after.Windows[0].Tabs[0].Id -eq $tabIds[0] -and $after.Windows[0].Tabs[1].Id -eq $tabIds[1] -and
            $position.Section -eq $focus.Section -and $position.Paragraph -eq $focus.Paragraph -and
            $position.ScalarOffset -eq $focus.ScalarOffset -and $position.InlineAffinity -eq $focus.InlineAffinity
    } 45
    $report.restoredTabs=$names.Count; $report.zoom=1.25; $report.focusScalar=$focus.ScalarOffset; $report.activePanel='Chat'
    $report.stage='close restored tab with default Ctrl+W'
    Set-RhwpForeground $app
    Send-RhwpKeys $app @(0x11,0x57)
    $byName=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty,'저장 안함')
    $window=Wait-RhwpState $app 'discard only the restored copy' { param($w)
        $w.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$byName)
    }
    Activate-Control ($window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$byName))
    $null=Wait-RhwpState $app 'original unsaved tab retained' { param($w)
        @(Visible-TabNames $w).Count -eq 1 -and $app.MainWindowTitle.Contains([IO.Path]::GetFileName($sample)) -and
            @(Read-VisibleParagraphs $w | Where-Object { $_ -and $_.Contains($marker) }).Count
    }
    if ((Get-FileHash -LiteralPath $sample -Algorithm SHA256).Hash -ne $originalHash) { throw 'The sample file changed without a save.' }
    $report.ctrlWRetainedOriginal=$true; $report.sourceFilePreserved=$true; $report.status='passed'; $report.stage='complete'
}
catch { $report.error=$_.Exception.Message; throw }
finally {
    if ($app) { $null=Stop-RhwpProbe $app; $app.Dispose() }
    Remove-Item -LiteralPath $sample -Force -ErrorAction SilentlyContinue
    [IO.File]::WriteAllText($Evidence,($report | ConvertTo-Json -Depth 5),(New-Object Text.UTF8Encoding($false)))
}
