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

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr window, uint command);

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

function Send-LaunchProbe([uint32] $primaryPid, [Guid] $receipt, [switch]$DropAcknowledgement) {
    $client = [IO.Pipes.NamedPipeClientStream]::new('.', "rhwp.winui.launch.$primaryPid", [IO.Pipes.PipeDirection]::InOut)
    try {
        $client.Connect(5000)
        $header = [byte[]]::new(20)
        [Array]::Copy($receipt.ToByteArray(), $header, 16)
        $client.Write($header, 0, $header.Length)
        $client.Flush()
        if (-not $DropAcknowledgement -and $client.ReadByte() -ne 1) { throw 'Launch request was rejected.' }
    }
    finally { $client.Dispose() }
}

function Invoke-EditorKeys($window, [UInt16[]] $keys) {
    [void][RhwpAcceptanceInput]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle)
    Start-Sleep -Milliseconds 150
    Send-RhwpKeys $app $keys
}

function Open-OwnedTabHistory($ownerWindow) {
    $owner = [IntPtr]$ownerWindow.Current.NativeWindowHandle
    Invoke-EditorKeys $ownerWindow @(0x11, 0x10, 0x48)
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $ownedByProcess = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $app.Id)
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        foreach ($candidate in $root.FindAll([System.Windows.Automation.TreeScope]::Children, $ownedByProcess)) {
            try {
                $handle = [IntPtr]$candidate.Current.NativeWindowHandle
                if ($handle -ne [IntPtr]::Zero -and [RhwpTabProbeWindow]::GetWindow($handle, 4) -eq $owner -and
                    (Find-RhwpId $candidate 'HistoryLabel')) { return $candidate }
            }
            catch [System.Windows.Automation.ElementNotAvailableException] {}
        }
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'The active document did not open its own modeless history window.'
}

function Focus-LastTabCanvas($window) {
    $handle = [IntPtr]$window.Current.NativeWindowHandle
    [void][RhwpAcceptanceInput]::SetForegroundWindow($handle)
    $surface = (Find-RhwpId $window 'DocumentCanvas').Current.BoundingRectangle
    if ($surface.IsEmpty) { throw 'The single-tab window has no visible document canvas.' }
    [RhwpAcceptanceInput]::Click([int]($surface.Left + [Math]::Min(80, $surface.Width / 2)),
        [int]($surface.Top + [Math]::Min(110, $surface.Height / 2)), $app.Id)
    $null = Wait-DocumentWindows 'the intended single-tab document receives keyboard focus' {
        [RhwpAcceptanceInput]::GetForegroundWindow() -eq $handle -and (Test-RhwpFocus $app 'DirectEditorInput')
    }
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
    $result.stage = 'launch the executable a second time into a separate editor window'
    $another = Start-Process -FilePath $exe -PassThru
    $windows = @(Wait-DocumentWindows 'two independent launches have two document windows in one UI process' {
        param($windows)
        $windows.Count -eq 2 -and
            @($windows | Where-Object { $_.Current.NativeWindowHandle -ne $sourceHandle -and @(Get-DocumentTabs $_).Count -eq 1 }).Count -eq 1
    })
    if (-not $another.WaitForExit(10000) -or $another.ExitCode -ne 0 -or $another.Id -eq $app.Id) {
        throw 'The independent launcher did not hand its new window to the original UI process.'
    }
    $source = @($windows | Where-Object { $_.Current.NativeWindowHandle -eq $sourceHandle })[0]
    $other = @($windows | Where-Object { $_.Current.NativeWindowHandle -ne $sourceHandle })[0]
    $otherHandle = $other.Current.NativeWindowHandle
    $pairWidth = [int]($area.Width * .48)
    Position-EditorWindow $source ($area.Left + 6) ($area.Top + 25) $pairWidth $height
    Position-EditorWindow $other ($area.Right - $pairWidth - 6) ($area.Top + 25) $pairWidth $height
    $dirty = @(Get-DocumentTabs $source | Where-Object { $_.Current.Name.Contains('*') })
    if ($dirty.Count -ne 1) { throw 'Expected one dirty movable document in the first independently launched window.' }
    $dirtyTitle = $dirty[0].Current.Name
    $result.independentLauncherPid = $another.Id
    $result.primaryPid = $app.Id
    $result.independentWindow = $otherHandle
    $result.independentMoves = @()
    for ($move = 1; $move -le 4; $move++) {
        $fromHandle, $toHandle = if ($move % 2) { $sourceHandle, $otherHandle } else { $otherHandle, $sourceHandle }
        $from = @(Get-AppWindows | Where-Object { $_.Current.NativeWindowHandle -eq $fromHandle })[0]
        $to = @(Get-AppWindows | Where-Object { $_.Current.NativeWindowHandle -eq $toHandle })[0]
        $fromTabs = @(Get-DocumentTabs $from)
        $toTabs = @(Get-DocumentTabs $to)
        $mover = @($fromTabs | Where-Object { $_.Current.Name -eq $dirtyTitle })[0]
        if ($move -eq 1) {
            if ($fromTabs.Count -lt 2) { throw 'The old history owner must stay open after its tab moves.' }
            $history = Open-OwnedTabHistory $from
            $historyHandle = [IntPtr]$history.Current.NativeWindowHandle
            # Leave the real modeless window open while keeping both tab strips visible to the mouse.
            Position-EditorWindow $history ($area.Left + $area.Width * .24) ($area.Top + $height * .48) $pairWidth $height
        }
        [void][RhwpAcceptanceInput]::SetForegroundWindow([IntPtr]$fromHandle)
        Start-Sleep -Milliseconds 200
        $targetBounds = $toTabs[0].Current.BoundingRectangle
        Drag-DocumentTab $mover ([int]($targetBounds.Left + $targetBounds.Width * .5)) ([int]($targetBounds.Top + $targetBounds.Height / 2))
        $windows = @(Wait-DocumentWindows "transfer $move between independently launched windows" {
            param($windows)
            $src = @($windows | Where-Object { $_.Current.NativeWindowHandle -eq $fromHandle })[0]
            $dst = @($windows | Where-Object { $_.Current.NativeWindowHandle -eq $toHandle })[0]
            $windows.Count -eq 2 -and $src -and $dst -and
                @(Get-DocumentTabs $src).Count -eq ($fromTabs.Count - 1) -and
                @(Get-DocumentTabs $dst).Count -eq ($toTabs.Count + 1) -and
                @(Get-DocumentTabs $dst | Where-Object { $_.Current.Name -eq $dirtyTitle }).Count -eq 1
        })
        $to = @($windows | Where-Object { $_.Current.NativeWindowHandle -eq $toHandle })[0]
        if ($move -eq 1) {
            $null = Wait-DocumentWindows 'moving an editor closes its old history HWND even while its original document window survives' {
                param($windows) $windows.Count -eq 2 -and [RhwpTabProbeWindow]::IsWindow([IntPtr]$fromHandle) -and
                    -not [RhwpTabProbeWindow]::IsWindow($historyHandle)
            }
            $reopened = Open-OwnedTabHistory $to
            $reopenedHandle = [IntPtr]$reopened.Current.NativeWindowHandle
            $close = Find-RhwpId $reopened 'PropertyClose'
            $close.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
            $null = Wait-DocumentWindows 'the history reopened for the moved editor closes normally' {
                -not [RhwpTabProbeWindow]::IsWindow($reopenedHandle)
            }
            $result.historyAfterTabTransfer = [ordered]@{ oldOwner=$fromHandle; oldHistory=$historyHandle.ToInt64();
                oldOwnerSurvived=$true; oldHistoryClosed=$true; newOwner=$toHandle; newHistory=$reopenedHandle.ToInt64() }
            Invoke-EditorKeys $to @(0x34)
        }
        if ($move -eq 2) { Invoke-EditorKeys $to @(0x11, 0x5a) }
        $expectedText = if ($move -eq 1) { '24' } else { '2' }
        $null = Wait-DocumentWindows "unsaved contents and history in target window after transfer $move" {
            param($windows)
            $dst = @($windows | Where-Object { $_.Current.NativeWindowHandle -eq $toHandle })[0]
            $dst -and (Read-RhwpParagraphs $dst) -contains $expectedText
        }
        $result.independentMoves += [ordered]@{ move=$move; source=$fromHandle; destination=$toHandle; text=$expectedText }
    }
    $other = @(Get-AppWindows | Where-Object { $_.Current.NativeWindowHandle -eq $otherHandle })[0]
    $other.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    $null = Wait-DocumentWindows 'close the clean second window and keep the transferred work' {
        param($windows)
        $windows.Count -eq 1 -and $windows[0].Current.NativeWindowHandle -eq $sourceHandle -and
            (Read-RhwpParagraphs $windows[0]) -contains '2'
    }
    $result.stage = 'retry the same accepted launch after deliberately dropping the acknowledgement'
    $receipt = [guid]::NewGuid()
    $permit = [Threading.Semaphore]::new(1, 1, ('Local\rhwp.winui.launch.' + $receipt.ToString('N')))
    try {
        Send-LaunchProbe $app.Id $receipt -DropAcknowledgement
        Send-LaunchProbe $app.Id $receipt
        $windows = @(Wait-DocumentWindows 'one new window for two deliveries of the same receipt' {
            param($windows)
            $windows.Count -eq 2 -and @($windows | Where-Object { $_.Current.NativeWindowHandle -ne $sourceHandle }).Count -eq 1
        })
        $probeWindow = @($windows | Where-Object { $_.Current.NativeWindowHandle -ne $sourceHandle })[0]
        if ($permit.WaitOne(0)) { throw 'The duplicate-safe window did not acquire the delivery permit.' }
        $probeWindow.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
        $null = Wait-DocumentWindows 'the duplicate launch did not leave a second hidden request' {
            param($windows)
            $windows.Count -eq 1 -and $windows[0].Current.NativeWindowHandle -eq $sourceHandle
        }
        $result.replayedLostAcknowledgement = $true
    }
    finally { $permit.Dispose() }
    $result.stage = 'start two independent executables concurrently'
    $launchers = @((Start-Process -FilePath $exe -PassThru), (Start-Process -FilePath $exe -PassThru))
    $windows = @(Wait-DocumentWindows 'both concurrent launchers created exactly two more document windows' {
        param($windows) $windows.Count -eq 3
    })
    foreach ($launcher in $launchers) {
        if (-not $launcher.WaitForExit(10000) -or $launcher.ExitCode -ne 0) { throw 'A concurrent launcher remained alive.' }
    }
    foreach ($window in $windows | Where-Object { $_.Current.NativeWindowHandle -ne $sourceHandle }) {
        $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    }
    $null = Wait-DocumentWindows 'temporary launcher windows close and the original work stays open' {
        param($windows) $windows.Count -eq 1 -and $windows[0].Current.NativeWindowHandle -eq $sourceHandle
    }
    $result.concurrentLauncherPids = @($launchers | ForEach-Object { $_.Id })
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
    $result.stage = 'redirect a relative Unicode file path from a separate working directory'
    $probeDir = Join-Path ([IO.Path]::GetTempPath()) ("rhwp-launch-" + [guid]::NewGuid())
    $null = [IO.Directory]::CreateDirectory($probeDir)
    try {
        $relative = '별도 실행 문서' + [IO.Path]::GetExtension($file)
        Copy-Item -LiteralPath $file -Destination (Join-Path $probeDir $relative)
        $externalFile = Start-Process -FilePath $exe -WorkingDirectory $probeDir -ArgumentList ('"' + $relative + '"') -PassThru
        $null = Wait-DocumentWindows 'a relative path from a new EXE is opened in the existing tabbed window' {
            param($windows)
            $windows.Count -eq 1 -and @(Get-DocumentTabs $windows[0]).Count -eq 4 -and
                @(Get-DocumentTabs $windows[0] | Where-Object { $_.Current.Name.Contains($relative) }).Count -eq 1
        }
        if (-not $externalFile.WaitForExit(10000) -or $externalFile.ExitCode -ne 0) { throw 'File launcher did not exit.' }
        $result.redirectedRelativeFile = $true
    }
    finally { Remove-Item -LiteralPath $probeDir -Recurse -Force -ErrorAction SilentlyContinue }
    $result.stage = 'move the last dirty tab from an independently launched single-tab window'
    $previous = $app
    $app = $null
    if (-not (Stop-RhwpProbe $previous)) { throw 'The previous tab scenarios did not close cleanly.' }
    $app = Start-RhwpProbe $exe
    $destination = @(Wait-DocumentWindows 'the new primary has exactly one blank tab' {
        param($windows) $windows.Count -eq 1 -and @(Get-DocumentTabs $windows[0]).Count -eq 1 -and
            (Find-RhwpId $windows[0] 'DocumentCanvas')
    })[0]
    $destinationHandle = $destination.Current.NativeWindowHandle
    Position-EditorWindow $destination ($area.Left + 6) ($area.Top + 25) $pairWidth $height
    # The destination remains a distinct, editable document after another window's last tab moves in.
    Focus-LastTabCanvas $destination
    Invoke-EditorKeys $destination @(0x35)
    $null = Wait-DocumentWindows 'the destination tab contains its own unsaved text' {
        param($windows) $windows.Count -eq 1 -and (Read-RhwpParagraphs $windows[0]) -contains '5'
    }
    $lastLaunch = Start-Process -FilePath $exe -PassThru
    $windows = @(Wait-DocumentWindows 'independently launched source and destination each contain exactly one tab' {
        param($windows) $windows.Count -eq 2 -and
            @($windows | Where-Object { @(Get-DocumentTabs $_).Count -eq 1 }).Count -eq 2
    })
    if ($lastLaunch.Id -eq $app.Id -or -not $lastLaunch.WaitForExit(10000) -or $lastLaunch.ExitCode -ne 0) {
        throw 'The second executable did not redirect its single-tab window.'
    }
    $senderWindow = @($windows | Where-Object { $_.Current.NativeWindowHandle -ne $destinationHandle })[0]
    $senderHandle = $senderWindow.Current.NativeWindowHandle
    Position-EditorWindow $senderWindow ($area.Right - $pairWidth - 6) ($area.Top + 25) $pairWidth $height
    Focus-LastTabCanvas $senderWindow
    Invoke-EditorKeys $senderWindow @(0x36)
    $null = Wait-DocumentWindows 'the source window committed the first edit into its native Undo history' {
        param($windows) $w = @($windows | Where-Object { $_.Current.NativeWindowHandle -eq $senderHandle })[0]
        $w -and (Read-RhwpParagraphs $w) -contains '6'
    }
    Invoke-EditorKeys $senderWindow @(0x37)
    $windows = @(Wait-DocumentWindows 'each original window still owns one dirty document' {
        param($windows) $sender = @($windows | Where-Object { $_.Current.NativeWindowHandle -eq $senderHandle })[0]
        $windows.Count -eq 2 -and (Read-RhwpParagraphs $sender) -contains '67' -and
            @($windows | Where-Object { @(Get-DocumentTabs $_).Count -eq 1 -and @(Get-DocumentTabs $_)[0].Current.Name.Contains('*') }).Count -eq 2
    })
    $senderWindow = @($windows | Where-Object { $_.Current.NativeWindowHandle -eq $senderHandle })[0]
    $destination = @($windows | Where-Object { $_.Current.NativeWindowHandle -eq $destinationHandle })[0]
    $targetBounds = @(Get-DocumentTabs $destination)[0].Current.BoundingRectangle
    Drag-DocumentTab (@(Get-DocumentTabs $senderWindow)[0]) ([int]($targetBounds.Left + $targetBounds.Width / 2)) ([int]($targetBounds.Top + $targetBounds.Height / 2))
    $destination = @(Wait-DocumentWindows 'the source HWND closes and its dirty document is selected in the remaining window' {
        param($windows) $windows.Count -eq 1 -and $windows[0].Current.NativeWindowHandle -eq $destinationHandle -and
            -not [RhwpTabProbeWindow]::IsWindow([IntPtr]$senderHandle) -and @(Get-DocumentTabs $windows[0]).Count -eq 2 -and
            (Read-RhwpParagraphs $windows[0]) -contains '67'
    })[0]
    Invoke-EditorKeys $destination @(0x11, 0x5a)
    $destination = @(Wait-DocumentWindows 'one Undo in the receiving window restores the moved tab to six' {
        param($windows) $windows.Count -eq 1 -and (Read-RhwpParagraphs $windows[0]) -contains '6'
    })[0]
    foreach ($tab in Get-DocumentTabs $destination) {
        $rect = $tab.Current.BoundingRectangle
        [RhwpAcceptanceInput]::Click([int]($rect.Left + [Math]::Min(35, $rect.Width / 3)),
            [int]($rect.Top + $rect.Height / 2), $app.Id)
        $deadline = [DateTime]::UtcNow.AddSeconds(3)
        do {
            if ((Read-RhwpParagraphs $destination) -contains '5') { break }
            Start-Sleep -Milliseconds 100
        } while ([DateTime]::UtcNow -lt $deadline)
        if ((Read-RhwpParagraphs $destination) -contains '5') { break }
    }
    $null = Wait-DocumentWindows 'the destination still has its original text after Undo in the transferred document' {
        param($windows) $windows.Count -eq 1 -and (Read-RhwpParagraphs $windows[0]) -contains '5'
    }
    $result.lastTabTransfer = [ordered]@{ primaryPid=$app.Id; launcherPid=$lastLaunch.Id; source=$senderHandle;
        destination=$destinationHandle; tabsBefore=@(1,1); tabsAfter=2; originalWindowClosed=$true;
        movedText='67'; afterOneUndo='6'; originalDocumentText='5' }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    try {
        $result.cleanExit = Stop-RhwpProbe $app
        if ($result.status -eq 'passed' -and -not $result.cleanExit) {
            $result.status = 'failed'
            $result.error = 'Closing the final editor did not end its process after the test documents were discarded.'
            throw $result.error
        }
    }
    finally {
        if ($original) { [IO.File]::WriteAllBytes($settingsPath, [byte[]]$original) }
        else { [IO.File]::Delete($settingsPath) }
        Write-RhwpEvidence $Evidence $result
    }
}
