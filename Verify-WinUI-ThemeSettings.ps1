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

function Open-Settings {
    Set-RhwpForeground $app
    $owner = $app.MainWindowHandle
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($owner)
    $menu = Find-RhwpId $window 'FileMenu'
    $bounds = $menu.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int] ($bounds.Left + $bounds.Width / 2),
        [int] ($bounds.Top + $bounds.Height / 2), $app.Id)
    $window = Wait-RhwpState $app 'Settings is present in the File menu' { param($w) Find-RhwpId $w 'EditorSettings' }
    Invoke-NativeControl (Find-RhwpId $window 'EditorSettings')
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $app.Refresh()
        if ($app.HasExited) { throw "Editor exited with code $($app.ExitCode) while opening Settings." }
        $handle = [RhwpAcceptanceInput]::GetForegroundWindow()
        if ($handle -ne [IntPtr]::Zero -and $handle -ne $owner) {
            $element = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
            if ($element.Current.ProcessId -eq $app.Id -and $element.Current.Name -ceq '설정' -and
                (Find-RhwpId $element 'EditorTheme')) { return $element }
        }
        Start-Sleep -Milliseconds 125
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'The owned Settings window did not appear.'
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

function Read-WorkspaceColor($window) {
    $bounds = (Find-RhwpId $window 'DocumentViewport').Current.BoundingRectangle
    # The page viewport has a 16-DIP margin. The surrounding workspace uses
    # a theme resource and lies outside the rendered white document surface.
    $x = [int] ($bounds.Left - 8)
    $y = [int] ($bounds.Top + 36)
    $sample = [Drawing.Bitmap]::new(1, 1)
    try {
        $graphics = [Drawing.Graphics]::FromImage($sample)
        try { $graphics.CopyFromScreen($x, $y, 0, 0, $sample.Size) }
        finally { $graphics.Dispose() }
        $color = $sample.GetPixel(0, 0)
        [PSCustomObject] @{
            hex = ('#{0:X2}{1:X2}{2:X2}' -f $color.R, $color.G, $color.B)
            brightness = [Math]::Round($color.GetBrightness(), 4)
        }
    }
    finally { $sample.Dispose() }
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
    $previousTheme = $themes[2].title

    foreach ($theme in $themes) {
        $proof.stage = "apply $($theme.title)"
        $settings = Open-Settings
        if ((Read-Theme $settings) -cne $previousTheme) { throw 'The previous theme selection was lost before restart.' }
        Select-Theme (Find-RhwpId $settings 'EditorTheme') $theme.title
        Invoke-NativeControl (Find-RhwpId $settings 'PropertyApply')
        $null = Wait-RhwpState $app $proof.stage {
            if (Test-Path -LiteralPath $settingsPath) {
                $saved = Get-Content -Raw -LiteralPath $settingsPath | ConvertFrom-Json
                $saved.Theme -eq $theme.value -and $saved.DefaultAgent -eq 0
            }
        } 15
        $window = Wait-DocumentFocus "editor remains active after applying $($theme.title)"
        Start-Sleep -Milliseconds 650
        Assert-RhwpForeground $app
        $proof.transitions.Add([PSCustomObject] @{
            option = $theme.title
            savedValue = $theme.value
            pid = $app.Id
            workspace = (Read-WorkspaceColor $window)
        })
        $previousTheme = $theme.title
    }
    $dark = $proof.transitions[0].workspace.brightness
    $light = $proof.transitions[1].workspace.brightness
    $system = $proof.transitions[2].workspace.brightness
    if ($light - $dark -lt 0.25 -or [Math]::Abs($system - $proof.systemBefore.brightness) -gt 0.1) {
        throw 'The editor survived, but the workspace colors did not track the selected themes.'
    }

    $proof.stage = 'relaunch the same executable and confirm the final selection'
    if (-not (Stop-RhwpProbe $app)) { throw 'The editor did not close after the theme transitions.' }
    $app = $null
    $app = Start-RhwpProbe $exe
    $proof.restartedPid = $app.Id
    $null = Wait-DocumentFocus $proof.stage
    $settings = Open-Settings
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
