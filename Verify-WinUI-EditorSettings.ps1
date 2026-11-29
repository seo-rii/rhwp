[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Evidence,
    [string] $Helpers
)

$ErrorActionPreference = 'Stop'
if (-not $Helpers) { $Helpers = Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1' }
. $Helpers

function Test-SettingsControl($control) {
    return $control -and -not $control.Current.IsOffscreen
}

function Invoke-SettingsControl($control) {
    if (-not (Test-SettingsControl $control) -or -not $control.Current.IsEnabled) {
        throw 'The requested settings control is unavailable.'
    }
    $pattern = $null
    if ($control.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) {
        $pattern.Invoke()
    }
    elseif ($control.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) {
        $pattern.Select()
    }
    else {
        if (-not [RhwpAcceptanceInput]::IsForegroundProcess($app.Id)) {
            throw 'The editor does not own the foreground window. Input was withheld.'
        }
        $rect = $control.Current.BoundingRectangle
        [RhwpAcceptanceInput]::Click([int]($rect.Left + $rect.Width / 2),
            [int]($rect.Top + $rect.Height / 2), $app.Id)
    }
}

function Wait-SettingsDialog([string] $description, [scriptblock] $condition) {
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        $app.Refresh()
        if ($app.HasExited) { throw "The app exited while checking $description." }
        $handle = [RhwpAcceptanceInput]::GetForegroundWindow()
        if ($handle -ne [IntPtr]::Zero -and $handle -ne $app.MainWindowHandle) {
            try {
                $dialog = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
                if ($dialog.Current.ProcessId -eq $app.Id -and $dialog.Current.Name -ceq '설정' -and
                    (& $condition $dialog)) { return $dialog }
            }
            catch [System.Windows.Automation.ElementNotAvailableException] {}
        }
        Start-Sleep -Milliseconds 125
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out checking $description."
}

function Open-EditorSettings {
    Set-RhwpForeground $app
    $window = Wait-RhwpState $app 'the editor File menu is visible' {
        param($w) Test-SettingsControl (Find-RhwpId $w 'FileMenu')
    }
    $menu = Find-RhwpId $window 'FileMenu'
    $rect = $menu.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($rect.Left + $rect.Width / 2),
        [int]($rect.Top + $rect.Height / 2), $app.Id)
    $window = Wait-RhwpState $app 'the Settings command is available' {
        param($w)
        $command = Find-RhwpId $w 'EditorSettings'
        (Test-SettingsControl $command) -and $command.Current.IsEnabled
    }
    Invoke-SettingsControl (Find-RhwpId $window 'EditorSettings')
    return Wait-SettingsDialog 'the tabbed Settings dialog' {
        param($dialog) Test-SettingsControl (Find-RhwpId $dialog 'SettingsGeneralTab')
    }
}

function Show-SettingsTab($dialog, [string] $tabId, [string] $contentId) {
    Invoke-SettingsControl (Find-RhwpId $dialog $tabId)
    return Wait-SettingsDialog "the $tabId tab displays $contentId" {
        param($window) Test-SettingsControl (Find-RhwpId $window $contentId)
    }
}

function Read-ShortcutList($dialog) {
    $list = Find-RhwpId $dialog 'ShortcutList'
    if ($list) {
        $list.Current.Name
        $list.FindAll([System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.Condition]::TrueCondition) |
            Where-Object { -not $_.Current.IsOffscreen } | ForEach-Object { $_.Current.Name }
    }
}

function Get-RecoveryToggle($dialog) {
    $control = Find-RhwpId $dialog 'RecoveryEnabled'
    if (-not (Test-SettingsControl $control)) { throw 'Recovery settings are unavailable.' }
    return $control.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
}

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$settingsPath = Join-Path $env:LOCALAPPDATA 'rhwp/WinUI/settings.json'
$originalSettings = if (Test-Path -LiteralPath $settingsPath) { [IO.File]::ReadAllBytes($settingsPath) }
$settingsChanged = $false
$app = $null
$result = [ordered]@{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
}

try {
    $result.stage = 'open general and font settings'
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($settingsPath))
    $settingsChanged = $true
    [IO.File]::WriteAllText($settingsPath, '{}')
    $app = Start-RhwpProbe $exe
    $null = Wait-RhwpState $app 'the blank document receives editor focus' { Test-RhwpFocus $app 'DirectEditorInput' } 35
    $dialog = Open-EditorSettings
    foreach ($id in @('EditorTheme', 'DefaultLocalAgent')) {
        if (-not (Test-SettingsControl (Find-RhwpId $dialog $id))) { throw "$id is unavailable." }
    }
    $smooth = (Find-RhwpId $dialog 'SmoothKeyboardNavigation').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if ($smooth.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) {
        throw 'Smooth caret-follow and keyboard scrolling must be on in a fresh profile.'
    }
    $tabPosition = (Find-RhwpId $dialog 'DocumentTabPlacement').GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern)
    $result.defaultTabPlacement = $tabPosition.Current.GetSelection()[0].Current.Name
    if ($result.defaultTabPlacement -cne '상단 메뉴 옆') { throw 'New profiles must place tabs beside the top menu.' }
    $result.defaultSmoothKeyboardNavigation = $true
    $dialog = Show-SettingsTab $dialog 'SettingsFontsTab' 'ShowRecentFonts'
    foreach ($id in @('RecentFontCount', 'FontSetList', 'AddFontSet', 'InstalledFontList')) {
        if (-not (Find-RhwpId $dialog $id)) { throw "$id is unavailable." }
    }
    $result.fontControlsPresent = $true

    $result.stage = 'search the keyboard shortcuts table'
    $dialog = Show-SettingsTab $dialog 'SettingsShortcutsTab' 'ShortcutSearch'
    $search = Find-RhwpId $dialog 'ShortcutSearch'
    $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('Ctrl+F')
    $dialog = Wait-SettingsDialog 'finding Ctrl+F on the shortcuts tab' {
        param($w)
        $rows = (Read-ShortcutList $w) -join ' '
        $rows -match '찾기' -and $rows -match 'Ctrl\s*\+\s*F(?!\d)' -and
            $rows -notmatch 'Ctrl\s*\+\s*P\b'
    }
    $result.shortcutMatches = @(Read-ShortcutList $dialog)
    Invoke-SettingsControl (Find-RhwpId $dialog 'PropertyClose')
    $null = Wait-RhwpState $app 'the settings dialog returns focus to the editor' {
        Test-RhwpFocus $app 'DirectEditorInput'
    } 15
    Send-RhwpKeys $app @(0x11, 0x46)
    $window = Wait-RhwpState $app 'the advertised Ctrl+F opens Find' {
        param($w) Test-SettingsControl (Find-RhwpId $w 'SearchQuery')
    } 15
    Send-RhwpKeys $app @(0x37)
    $null = Wait-RhwpState $app 'keyboard input reaches the newly opened Find box' {
        param($w)
        $query = Find-RhwpId $w 'SearchQuery'
        $null -ne $query -and $query.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value -eq '7'
    } 10
    $result.findShortcutExecuted = $true
    Send-RhwpKeys $app @(0x1B)

    $result.stage = 'change and persist a file recovery preference'
    $dialog = Open-EditorSettings
    $smooth = (Find-RhwpId $dialog 'SmoothKeyboardNavigation').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $smooth.Toggle()
    if ($smooth.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) { throw 'Navigation toggle failed.' }
    $dialog = Show-SettingsTab $dialog 'SettingsFilesTab' 'RecoveryEnabled'
    foreach ($id in @('RecoveryIntervalMinutes', 'IdleSaveEnabled', 'IdleDelaySeconds')) {
        if (-not (Find-RhwpId $dialog $id)) { throw "$id is unavailable." }
    }
    $toggle = Get-RecoveryToggle $dialog
    $result.originalRecovery = $toggle.Current.ToggleState.ToString()
    $desired = $toggle.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::Off
    $toggle.Toggle()
    $settingsChanged = $true
    Invoke-SettingsControl (Find-RhwpId $dialog 'PropertyApply')
    $null = Wait-RhwpState $app 'the updated recovery setting was written' {
        if (Test-Path -LiteralPath $settingsPath) {
            $saved = Get-Content -Raw -LiteralPath $settingsPath | ConvertFrom-Json
            $saved.RecoveryEnabled -is [bool] -and $saved.RecoveryEnabled -eq $desired
        }
    } 15
    $result.savedRecovery = $desired

    $result.stage = 'reopen the persisted preference after a clean restart'
    if (-not (Stop-RhwpProbe $app)) { throw 'The editor did not close before reloading Settings.' }
    $app = Start-RhwpProbe $exe
    $null = Wait-RhwpState $app 'the restarted editor is ready' { Test-RhwpFocus $app 'DirectEditorInput' } 35
    $dialog = Open-EditorSettings
    $smooth = (Find-RhwpId $dialog 'SmoothKeyboardNavigation').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if ($smooth.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) {
        throw 'The restarted editor forgot the reduced-navigation preference.'
    }
    $result.reloadedSmoothKeyboardNavigation = $false
    $dialog = Show-SettingsTab $dialog 'SettingsFilesTab' 'RecoveryEnabled'
    $reloaded = (Get-RecoveryToggle $dialog).Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On
    if ($reloaded -ne $desired) { throw 'The restarted editor did not load the saved recovery setting.' }
    $result.reloadedRecovery = $reloaded
    Invoke-SettingsControl (Find-RhwpId $dialog 'PropertyClose')
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    try { $result.cleanExit = Stop-RhwpProbe $app }
    finally {
        try {
            if ($settingsChanged) {
                if ($null -eq $originalSettings) {
                    Remove-Item -LiteralPath $settingsPath -ErrorAction SilentlyContinue
                }
                else { [IO.File]::WriteAllBytes($settingsPath, [byte[]]$originalSettings) }
            }
        }
        finally { Write-RhwpEvidence $Evidence $result }
    }
}
