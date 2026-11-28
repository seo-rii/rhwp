[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type -Path (Join-Path $PSScriptRoot 'RhwpShellFileDrop.cs') `
    -ReferencedAssemblies @('System.dll', 'System.Windows.Forms.dll', 'System.Drawing.dll')

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class RhwpTabProbeWindow
{
    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y,
        int width, int height, uint flags);
}
'@

function Get-DocumentTabs($window) {
    $view = Find-RhwpId $window 'DocumentTabs'
    if (-not $view -or $view.Current.IsOffscreen) { return }
    $element = [System.Windows.Automation.AutomationElement]
    $condition = [System.Windows.Automation.PropertyCondition]::new($element::AutomationIdProperty, 'DocumentTab')
    $view.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Get-AppWindows {
    $element = [System.Windows.Automation.AutomationElement]
    $root = $element::RootElement
    $condition = [System.Windows.Automation.PropertyCondition]::new($element::ProcessIdProperty, $app.Id)
    $root.FindAll([System.Windows.Automation.TreeScope]::Children, $condition) | Where-Object {
        -not $_.Current.IsOffscreen -and (Find-RhwpId $_ 'DocumentTabs') -and (Get-DocumentTabs $_)
    }
}

function Wait-DocumentWindows([string] $description, [scriptblock] $condition) {
    $deadline = [DateTime]::UtcNow.AddSeconds(25)
    do {
        $app.Refresh()
        if ($app.HasExited) { throw "WinUI exited while checking $description." }
        try {
            $windows = @(Get-AppWindows)
            if (& $condition $windows) { return $windows }
        }
        catch [System.Windows.Automation.ElementNotAvailableException] {}
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $deadline)
    $reported = @(Get-AppWindows | ForEach-Object {
        $visible = $_
        [ordered]@{
            handle = $visible.Current.NativeWindowHandle
            bounds = $visible.Current.BoundingRectangle.ToString()
            tabs = @(Get-DocumentTabs $visible | ForEach-Object { $_.Current.Name })
        }
    })
    $result.lastVisibleWindows = $reported
    throw "Timed out while checking $description."
}

function Position-EditorWindow($window, [double] $x, [double] $y, [double] $width, [double] $height) {
    $handle = [IntPtr]$window.Current.NativeWindowHandle
    if ($handle -eq [IntPtr]::Zero -or $window.Current.ProcessId -ne $app.Id) {
        throw 'Could not identify the editor window to position.'
    }
    [void][RhwpTabProbeWindow]::ShowWindow($handle, 9) # SW_RESTORE
    if (-not [RhwpTabProbeWindow]::SetWindowPos($handle, [IntPtr]::Zero, [int]$x, [int]$y,
        [int]$width, [int]$height, 0x14)) { # SWP_NOZORDER | SWP_NOACTIVATE
        throw [ComponentModel.Win32Exception]::new([Runtime.InteropServices.Marshal]::GetLastWin32Error())
    }
    Start-Sleep -Milliseconds 200
}

function Drag-DocumentTab($tab, [int] $endX, [int] $endY) {
    $bounds = $tab.Current.BoundingRectangle
    $x = [int]($bounds.Left + [Math]::Min($bounds.Width / 3, 35))
    $y = [int]($bounds.Top + $bounds.Height / 2)
    [RhwpAcceptanceInput]::Drag($x, $y, $app.Id, $endX - $x, $endY - $y)
}

function Invoke-EditorKeys($window, [UInt16[]] $keys) {
    [void][RhwpAcceptanceInput]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle)
    Start-Sleep -Milliseconds 150
    Send-RhwpKeys $app $keys
}

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$app = $null
$settingsPath = Join-Path $env:LOCALAPPDATA 'rhwp/WinUI/settings.json'
$original = if (Test-Path -LiteralPath $settingsPath) { [IO.File]::ReadAllBytes($settingsPath) }
$result = [ordered]@{
    status = 'failed'
    executableSha256 = (Get-FileHash -LiteralPath $exe).Hash
}

try {
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($settingsPath))
    [IO.File]::WriteAllText($settingsPath, '{"Theme":0,"DefaultAgent":0}')
    $app = Start-RhwpProbe $exe
    $source = @(Wait-DocumentWindows 'one default document tab' {
        param($windows) $windows.Count -eq 1 -and @(Get-DocumentTabs $windows[0]).Count -eq 1
    })[0]
    $area = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
    $width = [Math]::Min(810, $area.Width * 0.66)
    $height = [Math]::Min(620, $area.Height * 0.78)
    Position-EditorWindow $source ($area.Left + 12) ($area.Top + 32) $width $height
    Invoke-EditorKeys $source @(0x11, 0x4e)
    $source = @(Wait-DocumentWindows 'Ctrl+N creates a second tab in the original window' {
        param($windows) $windows.Count -eq 1 -and @(Get-DocumentTabs $windows[0]).Count -eq 2 -and
            (Test-RhwpFocus $app 'DirectEditorInput')
    })[0]
    Send-RhwpKeys $app @(0x32)
    Send-RhwpKeys $app @(0x33)
    $source = @(Wait-DocumentWindows 'the second tab contains unsaved text' {
        param($windows) $windows.Count -eq 1 -and (Read-RhwpParagraphs $windows[0]) -contains '23'
    })[0]
    $sourceHandle = $source.Current.NativeWindowHandle
    $tabs = @(Get-DocumentTabs $source)
    $result.sourceWindow = $sourceHandle
    $result.stage = 'tear the dirty editor out of the original window'
    Drag-DocumentTab $tabs[1] ($area.Right - 40) ([int]($area.Top + $height * 0.75))
    $windows = @(Wait-DocumentWindows 'two live windows with one tab each and unsaved text in the moved tab' {
        param($windows)
        $moved = @($windows | Where-Object { $_.Current.NativeWindowHandle -ne $sourceHandle })
        $windows.Count -eq 2 -and $moved.Count -eq 1 -and
            (Read-RhwpParagraphs $moved[0]) -contains '23' -and
            @($windows | Where-Object { @(Get-DocumentTabs $_).Count -eq 1 }).Count -eq 2
    })
    $source = @($windows | Where-Object { $_.Current.NativeWindowHandle -eq $sourceHandle })[0]
    $moved = @($windows | Where-Object { $_.Current.NativeWindowHandle -ne $sourceHandle })[0]
    $result.tornOutWindow = $moved.Current.NativeWindowHandle
    $result.stage = 'undo in the moved document and drag it onto the original strip'
    $canvas = (Find-RhwpId $moved 'DocumentCanvas').Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($canvas.Left + 80), [int]($canvas.Top + 110), $app.Id)
    Invoke-EditorKeys $moved @(0x11, 0x5a)
    $windows = @(Wait-DocumentWindows 'undo history remains available in the moved tab' {
        param($windows) @($windows | Where-Object { (Read-RhwpParagraphs $_) -contains '2' }).Count -eq 1
    })
    $moved = @($windows | Where-Object { (Read-RhwpParagraphs $_) -contains '2' })[0]
    $source = @($windows | Where-Object { $_.Current.NativeWindowHandle -eq $sourceHandle })[0]
    Position-EditorWindow $source ($area.Left + 12) ($area.Top + 25) $width $height
    Position-EditorWindow $moved ($area.Left + $area.Width * 0.36) ($area.Top + $area.Height * 0.36) $width $height
    $null = [RhwpAcceptanceInput]::SetForegroundWindow([IntPtr]$moved.Current.NativeWindowHandle)
    Start-Sleep -Milliseconds 300
    $destination = @(Get-DocumentTabs $source)[0].Current.BoundingRectangle
    Drag-DocumentTab (@(Get-DocumentTabs $moved)[0]) ([int]($destination.Left + $destination.Width * 0.60)) ([int]($destination.Top + $destination.Height / 2))
    $source = @(Wait-DocumentWindows 'both document tabs are back in the original window' {
        param($windows) $windows.Count -eq 1 -and $windows[0].Current.NativeWindowHandle -eq $sourceHandle -and
            @(Get-DocumentTabs $windows[0]).Count -eq 2
    })[0]
    $result.bothTabsReturned = $true
    if ((Read-RhwpParagraphs $source) -notcontains '2') {
        foreach ($tab in Get-DocumentTabs $source) {
            $selection = $null
            if ($tab.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$selection)) {
                $selection.Select()
            }
            else {
                $bounds = $tab.Current.BoundingRectangle
                [RhwpAcceptanceInput]::Click([int]($bounds.Left + [Math]::Min($bounds.Width / 3, 35)),
                    [int]($bounds.Top + $bounds.Height / 2), $app.Id)
            }
            $deadline = [DateTime]::UtcNow.AddSeconds(3)
            do {
                if ((Read-RhwpParagraphs $source) -contains '2') { break }
                Start-Sleep -Milliseconds 100
            } while ([DateTime]::UtcNow -lt $deadline)
            if ((Read-RhwpParagraphs $source) -contains '2') { break }
        }
    }
    $null = Wait-DocumentWindows 'the returned document keeps its undo result after selecting its tab' {
        param($windows) $windows.Count -eq 1 -and (Read-RhwpParagraphs $windows[0]) -contains '2'
    }
    $result.testedRoundTripAndUndo = $true
    $result.stage = 'open a file in a third tab through the shell drop'
    $source = @(Get-AppWindows)[0]
    $viewport = (Find-RhwpId $source 'DocumentViewport').Current.BoundingRectangle
    $x = [int]($viewport.Left + $viewport.Width * 0.6)
    $y = [int]($viewport.Top + $viewport.Height * 0.45)
    $file = (Resolve-Path -LiteralPath $Fixture).Path
    $expected = [IO.Path]::GetFileName($file)
    [void][RhwpShellFileDrop]::Drop([IntPtr]$sourceHandle, $app.Id, $x, $y, [string[]]@($file))
    $null = Wait-DocumentWindows 'an HWPX file opens as a tab alongside unsaved work' {
        param($windows)
        $windows.Count -eq 1 -and @(Get-DocumentTabs $windows[0]).Count -eq 3 -and
            @((Get-DocumentTabs $windows[0]) | Where-Object { $_.Current.Name.Contains($expected) }).Count -eq 1
    }
    $result.openedInNewTab = $true
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    try { $result.cleanExit = Stop-RhwpProbe $app }
    finally {
        if ($original) { [IO.File]::WriteAllBytes($settingsPath, [byte[]]$original) }
        else { [IO.File]::Delete($settingsPath) }
        Write-RhwpEvidence $Evidence $result
    }
}
