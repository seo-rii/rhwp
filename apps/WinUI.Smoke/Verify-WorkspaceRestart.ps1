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
$copyMarker=(Get-Random -Minimum 100000000 -Maximum 999999999).ToString()
$sourceName=[IO.Path]::GetFileName($sample)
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
function Test-HistoryTabPair($state) {
    if (!$state -or @($state.Windows).Count -ne 1) { return $false }
    $window=$state.Windows[0]
    if ($window.Id -ne $state.ActiveWindow -or @($window.Tabs).Count -ne 2) { return $false }
    $source,$copy=$window.Tabs
    return $source.Id -and $copy.Id -and $source.Id -ne $copy.Id -and $window.ActiveTab -eq $copy.Id -and
        $source.Title -ceq $sourceName -and [IO.Path]::GetFileName($source.Location.Path) -ceq $sourceName -and
        $source.Dirty -and $source.Snapshot.ByteLength -gt 0 -and $copy.Dirty -and $copy.Snapshot.ByteLength -gt 0 -and
        $null -eq $copy.Location -and $copy.Title.Contains($label)
}
function Test-VisibleDocument($window,[string]$title,[string]$text) {
    if (!$app.MainWindowTitle.Contains($title)) { return $false }
    $tab=@(Visible-TabNames $window | Where-Object { $_ -and $_.Contains($title) })
    $ink=@(Read-VisibleParagraphs $window | Where-Object { $_ -and $_.Contains($text) })
    return $tab.Count -gt 0 -and $ink.Count -gt 0
}
function Read-RestartView($window) {
    $headers=@(Visible-TabNames $window)
    $paragraphs=@(Read-VisibleParagraphs $window | Where-Object { $_ })
    $tab=Active-Tab (Journal)
    [pscustomobject][ordered]@{
        title=$app.MainWindowTitle
        visibleHeaders=$headers
        copyHeaderVisible=@($headers | Where-Object { $_ -and $_.Contains($label) }).Count -gt 0
        visibleParagraphCount=$paragraphs.Count
        sourceTextVisible=@($paragraphs | Where-Object { $_.Contains($marker) }).Count -gt 0
        copyTextVisible=@($paragraphs | Where-Object { $_.Contains($copyMarker) }).Count -gt 0
        zoomLabel=[string](Visible $window 'ZoomValue').Current.Name
        chatVisible=[bool](Visible $window 'LocalAgentChat')
        retryVisible=[bool](Visible $window 'RetryWorkspaceRestore')
        savedTab=$tab.Id
        savedSnapshot=$tab.Snapshot.Sha256
        savedZoom=$tab.View.Zoom
        savedPanel=$tab.View.ActivePanel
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
    # A narrow tab strip scrolls inactive headers out of view. The journal records every document.
    $null=Wait-RhwpState $app 'independently restored history tab' { param($w)
        $state=Journal
        $report.historyTabs=@($state.Windows | ForEach-Object { $_.Tabs | ForEach-Object { $_.Title } })
        $report.visibleHeaders=@(Visible-TabNames $w)
        $report.historyMarkerVisible=Test-VisibleDocument $w $label $marker
        (Test-HistoryTabPair $state) -and $report.historyMarkerVisible
    } 45
    Set-RhwpForeground $app
    Focus-Paragraph $marker
    Send-RhwpKeys $app @(0x23)
    Send-RhwpDigits $app $copyMarker
    $null=Wait-RhwpState $app 'independent edit in the history copy' { param($w)
        Test-VisibleDocument $w $label $copyMarker
    }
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
        (Test-HistoryTabPair $state) -and $state.Windows[0].Tabs[0].Snapshot.Sha256 -ne $tab.Snapshot.Sha256 -and
            $tab.View.Selection.Focus.ScalarOffset -gt 0 -and
            [math]::Abs($tab.View.Zoom-1.25) -lt .001 -and $tab.View.ActivePanel -eq 'Chat' -and
            (Visible $w 'ZoomValue').Current.Name -eq '125%' -and (Visible $w 'LocalAgentChat')
    } 45
    $before=Journal; $focus=(Active-Tab $before).View.Selection.Focus
    $tabIds=@($before.Windows[0].Tabs | ForEach-Object { $_.Id })
    $names=@($before.Windows[0].Tabs | ForEach-Object { $_.Title })
    $published=(Get-Item -LiteralPath $manifest).LastWriteTimeUtc
    $app.Kill()
    if (!$app.WaitForExit(10000)) { throw 'The exact probe process did not exit.' }
    $app.Dispose(); $app=$null
    $report.stage='restart without document arguments'
    $app=Start-RhwpProbe $exe
    $null=Wait-RhwpState $app 'visible restored tab, contents, zoom and chat' { param($w)
        $view=Read-RestartView $w
        $report.restartedView=$view
        $view.title.Contains($label) -and $view.copyHeaderVisible -and $view.sourceTextVisible -and
            $view.copyTextVisible -and $view.zoomLabel -eq '125%' -and $view.chatVisible
    } 45
    $null=Wait-RhwpState $app 'restored process published the same active selection' {
        if ((Get-Item -LiteralPath $manifest).LastWriteTimeUtc -le $published) { return $false }
        $after=Journal; $tab=Active-Tab $after; $position=$tab.View.Selection.Focus
        (Test-HistoryTabPair $after) -and $after.ActiveWindow -eq $before.ActiveWindow -and
            $after.Windows[0].Tabs[0].Title -ceq $names[0] -and $tab.Title -ceq $names[1] -and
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
        $state=Journal
        @($state.Windows).Count -eq 1 -and @($state.Windows[0].Tabs).Count -eq 1 -and
            $state.Windows[0].ActiveTab -eq $tabIds[0] -and $state.Windows[0].Tabs[0].Id -eq $tabIds[0] -and
            (Test-VisibleDocument $w $sourceName $marker) -and
            @(Read-VisibleParagraphs $w | Where-Object { $_ -and $_.Contains($copyMarker) }).Count -eq 0
    }
    $remaining=(Journal).Windows[0].Tabs[0]
    $snapshotPath=Join-Path (Split-Path -Parent $manifest) $remaining.Snapshot.File
    $sourceSnapshot=Get-Item -LiteralPath $snapshotPath
    if ($sourceSnapshot.Length -ne $remaining.Snapshot.ByteLength -or
        (Get-FileHash -LiteralPath $snapshotPath -Algorithm SHA256).Hash -ne $remaining.Snapshot.Sha256) {
        throw 'The last source tab has no matching recovery bytes.'
    }
    $report.ctrlWRetainedOriginal=$true
    $report.stage='restart the original tab after closing the history copy'
    $app.Kill()
    if (!$app.WaitForExit(10000)) { throw 'The second probe process did not exit.' }
    $app.Dispose(); $app=$null
    $published=(Get-Item -LiteralPath $manifest).LastWriteTimeUtc
    $lock=[IO.File]::Open($snapshotPath,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    try {
        $app=Start-RhwpProbe $exe
        $null=Wait-RhwpState $app 'unavailable original can be retried' { param($w)
            (Visible $w 'RetryWorkspaceRestore') -and $app.MainWindowTitle.Contains($sourceName)
        } 45
        $null=Wait-RhwpState $app 'a normal checkpoint retains the locked original' { param($w)
            if ((Get-Item -LiteralPath $manifest).LastWriteTimeUtc -le $published) { return $false }
            $saved=Active-Tab (Journal)
            (Visible $w 'RetryWorkspaceRestore') -and $saved.Id -eq $remaining.Id -and
                $saved.Dirty -and $saved.Snapshot.File -ceq $remaining.Snapshot.File -and
                $saved.Snapshot.Sha256 -ceq $remaining.Snapshot.Sha256
        } 45
        $report.lockedSnapshotRetained=$true
    } finally { $lock.Dispose() }
    Set-RhwpForeground $app
    $window=Wait-RhwpState $app 'retry original after releasing its file' { param($w) Visible $w 'RetryWorkspaceRestore' }
    Activate-Control (Visible $window 'RetryWorkspaceRestore')
    $null=Wait-RhwpState $app 'original edit recovered from its surviving snapshot' { param($w)
        (Test-VisibleDocument $w $sourceName $marker) -and
            @(Read-VisibleParagraphs $w | Where-Object { $_ -and $_.Contains($copyMarker) }).Count -eq 0
    } 45
    $report.sourceSnapshotReopened=$true
    $report.stage='edit the recovered original and reopen its new checkpoint'
    $retryMarker='7'+$marker+'3'
    Focus-Paragraph $marker
    Send-RhwpKeys $app @(0x23)
    Send-RhwpDigits $app $retryMarker
    $null=Wait-RhwpState $app 'recovered original accepts a new edit and snapshot' { param($w)
        $saved=Active-Tab (Journal)
        (Test-VisibleDocument $w $sourceName $retryMarker) -and $saved.Id -eq $remaining.Id -and
            $saved.Dirty -and $saved.Snapshot.ByteLength -gt 0 -and $saved.Snapshot.Sha256 -ne $remaining.Snapshot.Sha256
    } 45
    $app.Kill()
    if (!$app.WaitForExit(10000)) { throw 'The edited original probe did not exit.' }
    $app.Dispose(); $app=Start-RhwpProbe $exe
    $null=Wait-RhwpState $app 'edit after retry survives another restart' { param($w)
        (Test-VisibleDocument $w $sourceName $retryMarker) -and !(Visible $w 'RetryWorkspaceRestore')
    } 45
    if ((Get-FileHash -LiteralPath $sample -Algorithm SHA256).Hash -ne $originalHash) { throw 'The sample file changed without a save.' }
    $report.editedAfterRetry=$true; $report.sourceFilePreserved=$true; $report.status='passed'; $report.stage='complete'
}
catch {
    $report.error=$_.Exception.Message
    if ($app -and !$app.HasExited -and $app.MainWindowHandle -ne [IntPtr]::Zero) {
        try {
            $window=[System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            $report.failureView=Read-RestartView $window
        } catch { $report.observationError=$_.Exception.Message }
    }
    throw
}
finally {
    if ($app) { $null=Stop-RhwpProbe $app; $app.Dispose() }
    Remove-Item -LiteralPath $sample -Force -ErrorAction SilentlyContinue
    [IO.File]::WriteAllText($Evidence,($report | ConvertTo-Json -Depth 5),(New-Object Text.UTF8Encoding($false)))
}
