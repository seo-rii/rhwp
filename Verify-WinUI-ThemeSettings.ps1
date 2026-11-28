[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.Drawing

function Invoke-NativeControl($control) {
    if (-not $control -or -not $control.Current.IsEnabled) { throw 'An expected native control is disabled or missing.' }
    $control.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Open-PropertyWindow([string] $menuId, [string] $commandId, [string] $title, [string] $fieldId) {
    Set-RhwpForeground $app
    $owner = $app.MainWindowHandle
    $window = Wait-RhwpState $app "visible $menuId menu" {
        param($w)
        $menu = Find-RhwpId $w $menuId
        $menu -and -not $menu.Current.IsOffscreen
    } 12
    $menu = Find-RhwpId $window $menuId
    $bounds = $menu.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int] ($bounds.Left + $bounds.Width / 2),
        [int] ($bounds.Top + $bounds.Height / 2), $app.Id)
    $window = Wait-RhwpState $app "enabled $commandId command" {
        param($w)
        $command = Find-RhwpId $w $commandId
        $command -and $command.Current.IsEnabled
    } 12
    Invoke-NativeControl (Find-RhwpId $window $commandId)
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $app.Refresh()
        if ($app.HasExited) { throw "Editor exited with code $($app.ExitCode) while opening $title." }
        $handle = [RhwpAcceptanceInput]::GetForegroundWindow()
        if ($handle -ne [IntPtr]::Zero -and $handle -ne $owner) {
            $element = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
            if ($element.Current.ProcessId -eq $app.Id -and $element.Current.Name -ceq $title -and
                (Find-RhwpId $element $fieldId)) { return $element }
        }
        Start-Sleep -Milliseconds 125
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "The owned $title window did not appear."
}

function Select-Theme($combo, [string] $name) {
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
    throw "Theme option unavailable: $name"
}

function Wait-EnabledApply([IntPtr] $handle) {
    $deadline = [DateTime]::UtcNow.AddSeconds(8)
    do {
        $app.Refresh()
        if ($app.HasExited) { throw "Editor exited with code $($app.ExitCode) before applying the theme." }
        try {
            $settings = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
            $apply = Find-RhwpId $settings 'PropertyApply'
            if ($apply -and $apply.Current.IsEnabled -and -not $apply.Current.IsOffscreen) { return $apply }
        }
        catch [System.Windows.Automation.ElementNotAvailableException] {}
        Start-Sleep -Milliseconds 125
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'The Apply button did not become available after closing the theme selector.'
}

function Read-Theme($settings) {
    $combo = Find-RhwpId $settings 'EditorTheme'
    $selection = $combo.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern)
    foreach ($item in $selection.Current.GetSelection()) { $item.Current.Name }
}

function Wait-DocumentFocus([string] $stage) {
    return Wait-RhwpState $app $stage {
        param($w)
        (Find-RhwpId $w 'DocumentViewport') -and (Test-RhwpFocus $app 'DirectEditorInput')
    } 25
}

function Read-Color([int] $x, [int] $y) {
    $sample = [Drawing.Bitmap]::new(1, 1)
    try {
        $graphics = [Drawing.Graphics]::FromImage($sample)
        try { $graphics.CopyFromScreen($x, $y, 0, 0, $sample.Size) }
        finally { $graphics.Dispose() }
        $color = $sample.GetPixel(0, 0)
        [PSCustomObject] @{
            hex = ('#{0:X2}{1:X2}{2:X2}' -f $color.R, $color.G, $color.B)
            brightness = [Math]::Round($color.GetBrightness(), 4)
            x = $x
            y = $y
        }
    }
    finally { $sample.Dispose() }
}

function Read-WorkspaceColor($window) {
    $bounds = (Find-RhwpId $window 'DocumentViewport').Current.BoundingRectangle
    # The page viewport has a 16-DIP margin. Sample the themed workspace
    # outside the rendered white document surface.
    return Read-Color ([int] ($bounds.Left - 8)) ([int] ($bounds.Top + 36))
}

function Read-PageSetupColors {
    $dialog = Open-PropertyWindow 'PageMenu' 'PageSetup' '쪽 설정' 'PaperPreset'
    Start-Sleep -Milliseconds 550
    $preset = (Find-RhwpId $dialog 'PaperPreset').Current.BoundingRectangle
    if ($preset.IsEmpty -or $preset.Height -le 0) { throw 'Page Setup paper preset has no rendered bounds.' }
    # The field container has a 20-DIP margin. Sample the actual dialog fill
    # beside a field, away from text and the translucent title bar.
    $content = Read-Color ([int] ($preset.Left - 8)) ([int] ($preset.Top + $preset.Height / 2))
    $title = Find-RhwpId $dialog 'PropertyTitleBar'
    $header = if ($title -and -not $title.Current.IsOffscreen) {
        $r = $title.Current.BoundingRectangle
        Read-Color ([int] ($r.Left + $r.Width / 2)) ([int] ($r.Top + $r.Height / 2))
    }
    Invoke-NativeControl (Find-RhwpId $dialog 'PropertyClose')
    $null = Wait-RhwpState $app 'Page Setup closes and returns to the owner' {
        [RhwpAcceptanceInput]::GetForegroundWindow() -eq $app.MainWindowHandle
    } 12
    return [PSCustomObject] @{ content = $content; header = $header }
}

$proof = [ordered] @{
    status = 'failed'
    source = $env:RHWP_APP_SOURCE
    transitions = [Collections.Generic.List[object]]::new()
}
$app = $null
$settingsPath = Join-Path $env:LOCALAPPDATA 'rhwp/WinUI/settings.json'
$settingsBefore = $null
$settingsInitialized = $false
$themes = @(
    @{ title = '어둡게'; value = 2 },
    @{ title = '밝게'; value = 1 },
    @{ title = '시스템 설정 따름'; value = 0 }
)
try {
    $exe = (Resolve-Path -LiteralPath $AppPath).Path
    $proof.sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash
    if (Test-Path -LiteralPath $settingsPath) { $settingsBefore = [IO.File]::ReadAllBytes($settingsPath) }
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($settingsPath))
    $settingsInitialized = $true
    [IO.File]::WriteAllText($settingsPath, '{"Theme":0,"DefaultAgent":0}')
    $app = Start-RhwpProbe $exe
    $proof.initialPid = $app.Id
    $window = Wait-DocumentFocus 'initial editable blank document'
    $proof.systemBefore = Read-WorkspaceColor $window
    $proof.systemPageSetupBefore = Read-PageSetupColors
    $previousTheme = $themes[2].title

    foreach ($theme in $themes) {
        $proof.stage = "apply $($theme.title)"
        $settings = Open-PropertyWindow 'FileMenu' 'EditorSettings' '설정' 'EditorTheme'
        if ((Read-Theme $settings) -cne $previousTheme) { throw 'The previous theme selection was lost before restart.' }
        $settingsHandle = [IntPtr] $settings.Current.NativeWindowHandle
        $proof.stage = "select $($theme.title)"
        Select-Theme (Find-RhwpId $settings 'EditorTheme') $theme.title
        $proof.stage = "invoke Apply for $($theme.title)"
        Invoke-NativeControl (Wait-EnabledApply $settingsHandle)
        $null = Wait-RhwpState $app $proof.stage {
            if (Test-Path -LiteralPath $settingsPath) {
                $saved = Get-Content -Raw -LiteralPath $settingsPath | ConvertFrom-Json
                $saved.Theme -eq $theme.value -and $saved.DefaultAgent -eq 0
            }
        } 15
        $window = Wait-DocumentFocus "editor remains active after applying $($theme.title)"
        Start-Sleep -Milliseconds 650
        Assert-RhwpForeground $app
        $workspace = Read-WorkspaceColor $window
        $pageSetup = Read-PageSetupColors
        $proof.transitions.Add([PSCustomObject] @{
            option = $theme.title
            savedValue = $theme.value
            pid = $app.Id
            workspace = $workspace
            pageSetup = $pageSetup
        })
        $previousTheme = $theme.title
    }
    $dark = $proof.transitions[0].workspace.brightness
    $light = $proof.transitions[1].workspace.brightness
    $system = $proof.transitions[2].workspace.brightness
    if ($light - $dark -lt 0.25 -or [Math]::Abs($system - $proof.systemBefore.brightness) -gt 0.1) {
        throw 'The editor survived, but the workspace colors did not track the selected themes.'
    }

    $proof.stage = 'compare rendered Page Setup content across themes'
    $darkDialog = $proof.transitions[0].pageSetup.content.brightness
    $lightDialog = $proof.transitions[1].pageSetup.content.brightness
    $systemDialog = $proof.transitions[2].pageSetup.content.brightness
    if ($darkDialog -ge 0.45 -or $lightDialog -le 0.55 -or
        [Math]::Abs($systemDialog - $proof.systemPageSetupBefore.content.brightness) -gt 0.1) {
        throw 'The themed Page Setup content did not follow the owner window.'
    }

    $proof.stage = 'relaunch the same executable and confirm the final selection'
    if (-not (Stop-RhwpProbe $app)) { throw 'The editor did not close after the theme transitions.' }
    $app = $null
    $app = Start-RhwpProbe $exe
    $proof.restartedPid = $app.Id
    $null = Wait-DocumentFocus $proof.stage
    $settings = Open-PropertyWindow 'FileMenu' 'EditorSettings' '설정' 'EditorTheme'
    $proof.restartedOption = Read-Theme $settings
    if ($proof.restartedOption -cne $previousTheme) { throw 'The restarted editor did not load the saved theme.' }
    Invoke-NativeControl (Find-RhwpId $settings 'PropertyClose')
    $null = Wait-DocumentFocus 'main editor still accepts focus after relaunch'
    $proof.status = 'passed'
}
catch {
    $proof.error = $_.Exception.Message
    if ($app -and $app.HasExited) { $proof.processExitCode = $app.ExitCode }
    throw
}
finally {
    Write-RhwpEvidence $Evidence $proof
    if ($app) { $null = Stop-RhwpProbe $app }
    if ($settingsInitialized) {
        if ($null -eq $settingsBefore) { Remove-Item -LiteralPath $settingsPath -ErrorAction SilentlyContinue }
        else { [IO.File]::WriteAllBytes($settingsPath, $settingsBefore) }
    }
}
