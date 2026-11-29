[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence,
    [ValidateSet('All','IndependentLast','RoundTripHistory','ReleaseGuards')][string] $Scenario = 'All',
    [switch] $SkipOwnedHistory
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type -Path (Join-Path $PSScriptRoot 'RhwpShellFileDrop.cs') `
    -ReferencedAssemblies @('System.dll', 'System.Windows.Forms.dll', 'System.Drawing.dll')

Add-Type -ReferencedAssemblies @('System.dll','System.Drawing.dll') -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Drawing;
using System.Text;

public static class RhwpTabProbeWindow
{
    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    private delegate bool EnumProc(IntPtr window, IntPtr arg);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumProc callback, IntPtr arg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder name, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hwnd, StringBuilder name, int count);

    public static string Describe(IntPtr hwnd)
    {
        var title = new StringBuilder(200);
        var kind = new StringBuilder(200);
        GetWindowTextW(hwnd, title, title.Capacity);
        GetClassNameW(hwnd, kind, kind.Capacity);
        return String.Format("{0} owner={1} visible={2} class={3} title={4}",
            hwnd.ToInt64(), GetWindow(hwnd,4).ToInt64(), IsWindowVisible(hwnd), kind, title);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public UIntPtr ExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public MouseInput Mouse; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, ref Input packet, int size);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetCursorPos(int x, int y);

    private static void MoveTo(int x, int y)
    {
        if (!SetCursorPos(x,y)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }
    private static void LeftButton(uint flags)
    {
        var packet = new Input { Mouse = new MouseInput { Flags = flags } };
        if (SendInput(1, ref packet, Marshal.SizeOf(typeof(Input))) != 1)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }
    private static void MoveBetween(int x1, int y1, int x2, int y2, int steps)
    {
        for (int i = 1; i <= steps; i++) {
            MoveTo(x1+(x2-x1)*i/steps, y1+(y2-y1)*i/steps);
            System.Threading.Thread.Sleep(20);
        }
    }
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern IntPtr CreateWindowExW(uint extendedStyle, string kind, string title, uint style,
        int x,int y,int width,int height,IntPtr parent,IntPtr menu,IntPtr instance,IntPtr parameter);
    [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr window,uint message,IntPtr w,IntPtr l);

    public static bool IsCaption(IntPtr window,int x,int y)
    {
        return SendMessageW(window,0x84,IntPtr.Zero,new IntPtr((y<<16)|(x&0xffff))).ToInt32()==2;
    }
    public static IntPtr CoverLanding(int x,int y)
    {
        var window = CreateWindowExW(0x08000088, "BUTTON", "RHWP physical drop boundary",
            0x90000000, x-42,y-20,84,40,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero);
        if (window==IntPtr.Zero || !SetWindowPos(window,new IntPtr(-1),x-42,y-20,84,40,0x50))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return window;
    }
    public static void DragAcrossTabStrips(int x, int y, int endX, int endY)
    {
        DragAcrossTabStrips(x,y,endX,endY,0,false);
    }
    public static string[] DragAcrossTabStrips(int x,int y,int endX,int endY,int process,bool cancel)
    {
        var midway = new List<string>();
        // A multi-tab strip first tears out the document. The move-size loop then
        // detects the destination when the still-held pointer enters its tab strip.
        int below = Math.Max(y, endY) + 70;
        MoveTo(x,y);
        LeftButton(2);
        try {
            System.Threading.Thread.Sleep(80);
            MoveBetween(x,y,x,below,10);
            MoveBetween(x,below,endX,below,20);
            if (process!=0) {
                // Hold beneath both tab strips until a real, visible preview exists. The first
                // native tear-out can be delayed while WinUI initializes the new window.
                for (int attempt=0; attempt<60; attempt++) {
                    midway.Clear();
                    int editors=0;
                    foreach (IntPtr hwnd in VisibleWindows(process)) {
                        string description=Describe(hwnd);
                        midway.Add(description);
                        if (description.Contains("class=WinUIDesktopWin32WindowClass")) editors++;
                    }
                    if (editors>=3) break;
                    MoveTo(endX+(attempt%2==0?2:0),below);
                    System.Threading.Thread.Sleep(60);
                }
            }
            if (cancel) {
                keybd_event(0x1b,1,0,UIntPtr.Zero);
                System.Threading.Thread.Sleep(70);
                keybd_event(0x1b,1,2,UIntPtr.Zero);
                System.Threading.Thread.Sleep(90);
            }
            MoveBetween(endX,below,endX,endY,12);
            for (int i=0; i<6; i++) {
                MoveTo(endX+(i%2==0?2:0),endY);
                System.Threading.Thread.Sleep(40);
            }
        } finally { LeftButton(4); }
        return midway.ToArray();
    }

    public static IntPtr RootAt(int x, int y)
    {
        return GetAncestor(WindowFromPoint(new Point(x, y)), 2);
    }

    public static IntPtr[] VisibleWindows(int process) { return ProcessWindows(process, true); }
    public static IntPtr[] ProcessWindows(int process, bool visibleOnly)
    {
        var result = new List<IntPtr>();
        EnumWindows(delegate(IntPtr hwnd, IntPtr arg) {
            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            if (pid == process && (!visibleOnly || IsWindowVisible(hwnd))) result.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return result.ToArray();
    }

    public static IntPtr[] Owners(IntPtr window)
    {
        var owners = new List<IntPtr>();
        while ((window = GetWindow(window, 4)) != IntPtr.Zero && !owners.Contains(window))
            owners.Add(window);
        return owners.ToArray();
    }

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

function Drag-DocumentTab($tab, [int] $endX, [int] $endY, [IntPtr] $source = [IntPtr]::Zero, [IntPtr] $destination = [IntPtr]::Zero, [switch] $CrossTabStrips) {
    $bounds = $tab.Current.BoundingRectangle
    $x = [int]($bounds.Left + [Math]::Min($bounds.Width / 3, 35))
    $y = [int]($bounds.Top + $bounds.Height / 2)
    if ($source -ne [IntPtr]::Zero -and [RhwpTabProbeWindow]::RootAt($x,$y) -ne $source) {
        throw "The drag source at ($x,$y) is covered by another window; expected $source."
    }
    if ($destination -ne [IntPtr]::Zero -and [RhwpTabProbeWindow]::RootAt($endX,$endY) -ne $destination) {
        throw "The drop point at ($endX,$endY) is covered by another window; expected $destination."
    }
    if ($CrossTabStrips) {
        $result.dragTargets += [ordered]@{source=$source.ToInt64(); destination=$destination.ToInt64();
            start=@($x,$y); landing=@($endX,$endY); sourceTab=$bounds.ToString()}
        [RhwpTabProbeWindow]::DragAcrossTabStrips($x,$y,$endX,$endY)
    } else {
        [RhwpAcceptanceInput]::Drag($x, $y, $app.Id, $endX - $x, $endY - $y)
    }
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

function Set-EditorForeground($window) {
    $handle = [IntPtr]$window.Current.NativeWindowHandle
    for ($attempt = 0; $attempt -lt 5; $attempt++) {
        if ([RhwpAcceptanceInput]::GetForegroundWindow() -eq $handle) { return }
        [void][RhwpAcceptanceInput]::SetForegroundWindow($handle)
        Start-Sleep -Milliseconds 100
    }
    # A background automation process can be refused foreground permission. A real click on
    # the selected tab activates its specific HWND without placing the document caret.
    foreach ($tab in Get-DocumentTabs $window) {
        $selection = $null
        if ($tab.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$selection) -and
            $selection.Current.IsSelected -and -not $tab.Current.IsOffscreen) {
            $b = $tab.Current.BoundingRectangle
            $x = [int]($b.Left + [Math]::Min(30, $b.Width / 3))
            $y = [int]($b.Top + $b.Height / 2)
            if ([RhwpTabProbeWindow]::RootAt($x,$y) -eq $handle) { [RhwpAcceptanceInput]::Click($x,$y,$app.Id) }
            break
        }
    }
    for ($attempt = 0; $attempt -lt 8; $attempt++) {
        if ([RhwpAcceptanceInput]::GetForegroundWindow() -eq $handle) { return }
        Start-Sleep -Milliseconds 100
    }
    throw "Input target HWND $handle is not foreground. Actual HWND: $([RhwpAcceptanceInput]::GetForegroundWindow())."
}

function Invoke-EditorKeys($window, [UInt16[]] $keys) {
    Set-EditorForeground $window
    Send-RhwpKeys $app $keys
}

function Request-TabWindowClose($window) {
    $handle = [IntPtr]$window.Current.NativeWindowHandle
    if ($window.Current.ProcessId -ne $app.Id -or $handle -eq [IntPtr]::Zero -or
        -not [RhwpTabProbeWindow]::PostMessageW($handle, 0x10, [IntPtr]::Zero, [IntPtr]::Zero)) {
        throw "Could not request a close for the specific editor HWND $handle."
    }
}

function Close-DirtyTabSession($window, [int] $expectedPrompts) {
    $handle = [IntPtr]$window.Current.NativeWindowHandle
    $e = [System.Windows.Automation.AutomationElement]
    $matches = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($e::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button),
        [System.Windows.Automation.PropertyCondition]::new($e::NameProperty, '저장 안함'))
    $seen = [Collections.Generic.HashSet[string]]::new()
    $result.finalClose = [ordered]@{ hwnd=$handle.ToInt64(); expectedPrompts=$expectedPrompts; discarded=@() }
    Request-TabWindowClose $window
    $deadline = [DateTime]::UtcNow.AddSeconds(18 + 8 * $expectedPrompts)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($app.HasExited) {
            if ($seen.Count -ne $expectedPrompts) { throw "Expected $expectedPrompts dirty confirmations, observed $($seen.Count)." }
            $result.finalClose.exited=$true
            return
        }
        foreach ($hwnd in [RhwpTabProbeWindow]::VisibleWindows($app.Id)) {
            if ($hwnd -ne $handle -and [RhwpTabProbeWindow]::Owners($hwnd) -notcontains $handle) { continue }
            try {
                $root = $e::FromHandle($hwnd)
                foreach ($button in $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $matches)) {
                    if (-not $button.Current.IsEnabled -or $button.Current.IsOffscreen) { continue }
                    $bounds=$button.Current.BoundingRectangle
                    if ($bounds.IsEmpty) { continue }
                    $runtime=$button.GetRuntimeId() -join '.'
                    if ($seen.Contains($runtime)) { continue }
                    $x=[int]($bounds.Left + $bounds.Width/2)
                    $y=[int]($bounds.Top + $bounds.Height/2)
                    if ([RhwpTabProbeWindow]::RootAt($x,$y) -eq $handle -or
                        [RhwpTabProbeWindow]::Owners([RhwpTabProbeWindow]::RootAt($x,$y)) -contains $handle) {
                        [RhwpAcceptanceInput]::Click($x,$y,$app.Id)
                    } else {
                        $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                    }
                    $null=$seen.Add($runtime)
                    $result.finalClose.discarded+=@($runtime)
                    break
                }
            } catch [System.Windows.Automation.ElementNotAvailableException] {}
        }
        Start-Sleep -Milliseconds 180
    }
    throw "Editor HWND $handle remained open after $($seen.Count) of $expectedPrompts dirty confirmations."
}

function Get-TabWindowState {
    $foreground = [RhwpAcceptanceInput]::GetForegroundWindow()
    $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
    foreach ($candidate in [RhwpTabProbeWindow]::VisibleWindows($app.Id)) {
        try {
            $view = [System.Windows.Automation.AutomationElement]::FromHandle($candidate)
            $names = @(Get-DocumentTabs $view | ForEach-Object {
                $selected=$null
                $supportsSelection=$_.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$selected)
                [ordered]@{name=$_.Current.Name; selected=($supportsSelection -and $selected.Current.IsSelected)}
            })
            [ordered]@{ hwnd=$candidate.ToInt64(); foreground=($candidate -eq $foreground);
                owners=@([RhwpTabProbeWindow]::Owners($candidate) | ForEach-Object { $_.ToInt64() });
                title=$view.Current.Name; className=$view.Current.ClassName; bounds=$view.Current.BoundingRectangle.ToString();
                historyLabel=[bool](Find-RhwpId $view 'HistoryLabel'); tabs=$names;
                paragraphs=@(Read-RhwpParagraphs $view | Select-Object -First 4); focusedId=$focused.Current.AutomationId }
        } catch { [ordered]@{hwnd=$candidate.ToInt64(); inspection=$_.Exception.Message} }
    }
}

function Open-OwnedTabHistory($ownerWindow) {
    $owner = [IntPtr]$ownerWindow.Current.NativeWindowHandle
    Focus-TabCanvas $ownerWindow
    $attempt = [ordered]@{ expectedOwner=$owner.ToInt64(); before=@(Get-TabWindowState) }
    $result.historyAttempts += $attempt
    Invoke-EditorKeys $ownerWindow @(0x11, 0x10, 0x48)
    $deadline = [DateTime]::UtcNow.AddSeconds(12)
    do {
        # An owned WinUI window can sit under its owner in the desktop UIA tree.
        # Enumerate real top-level HWNDs and resolve each candidate's own UIA root.
        foreach ($handle in [RhwpTabProbeWindow]::VisibleWindows($app.Id)) {
            if ([RhwpTabProbeWindow]::Owners($handle) -notcontains $owner) { continue }
            try {
                $candidate = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
                if (Find-RhwpId $candidate 'HistoryLabel') {
                    $attempt.historyHwnd=$handle.ToInt64()
                    $attempt.ownerChain=@([RhwpTabProbeWindow]::Owners($handle) | ForEach-Object { $_.ToInt64() })
                    return $candidate
                }
            } catch [System.Windows.Automation.ElementNotAvailableException] {}
        }
        Start-Sleep -Milliseconds 130
    } while ([DateTime]::UtcNow -lt $deadline)
    $attempt.after=@(Get-TabWindowState)
    throw "The active document in HWND $owner did not open an owned modeless history HWND."
}

function Focus-TabCanvas($window) {
    $handle = [IntPtr]$window.Current.NativeWindowHandle
    Set-EditorForeground $window
    if (Test-RhwpFocus $app 'DirectEditorInput') { return }
    $surface = (Find-RhwpId $window 'DocumentCanvas').Current.BoundingRectangle
    $viewport = (Find-RhwpId $window 'DocumentViewport').Current.BoundingRectangle
    $surface = [System.Windows.Rect]::Intersect($surface,$viewport)
    if ($surface.IsEmpty) { throw "Window $handle has no visible document canvas." }
    $x = [int]($surface.Left + [Math]::Min(80, $surface.Width / 2))
    $y = [int]($surface.Top + [Math]::Min(110, $surface.Height / 2))
    if ([RhwpTabProbeWindow]::RootAt($x,$y) -ne $handle) { throw "The editor input point for HWND $handle is covered." }
    [RhwpAcceptanceInput]::Click($x,$y,$app.Id)
    $null = Wait-DocumentWindows 'the intended document receives keyboard focus' {
        [RhwpAcceptanceInput]::GetForegroundWindow() -eq $handle -and (Test-RhwpFocus $app 'DirectEditorInput')
    }
}

function Test-TabReleaseGuards($exe, $area, [int]$width, [int]$height) {
    $file = (Resolve-Path -LiteralPath $Fixture).Path
    $filename = [IO.Path]::GetFileName($file)
    $result.releaseGuards = [ordered]@{}
    $guardFailures=@()
    foreach ($guard in 'caption','escape','foreignWindow') {
        $record=[ordered]@{}
        $result.releaseGuards[$guard]=$record
        try {
            $result.stage = "physical release guard $guard"
            $script:app = Start-RhwpProbe $exe $file
            $source = @(Wait-DocumentWindows 'the independent control document opens' {
                param($windows) $windows.Count -eq 1 -and @(Get-DocumentTabs $windows[0] | Where-Object {$_.Current.Name.Contains($filename)}).Count -eq 1
            })[0]
            $sourceHandle=[IntPtr]$source.Current.NativeWindowHandle
            Position-EditorWindow $source ($area.Left+6) ($area.Top+25) $width $height
            Invoke-EditorKeys $source @(0x11,0x4e)
            $source = @(Wait-DocumentWindows 'two source tabs exist for the release control' {
                param($windows) $windows.Count -eq 1 -and @(Get-DocumentTabs $windows[0]).Count -eq 2
            })[0]
            $launcher=Start-Process -FilePath $exe -PassThru
            $windows=@(Wait-DocumentWindows 'the distinct release-control destination opened' { param($windows) $windows.Count -eq 2 })
            if (-not $launcher.WaitForExit(10000) -or $launcher.ExitCode -ne 0) { throw 'Release-control independent launcher failed.' }
            $destination=@($windows | Where-Object {$_.Current.NativeWindowHandle -ne $sourceHandle.ToInt64()})[0]
            $destHandle=[IntPtr]$destination.Current.NativeWindowHandle
            Position-EditorWindow $destination ($area.Right-$width-6) ($area.Top+25) $width $height
            Set-EditorForeground $source
            $tab=@(Get-DocumentTabs $source | Where-Object {$_.Current.Name.Contains($filename)})[0]
            $selection=$null
            if ($tab.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern,[ref]$selection)) { $selection.Select() }
            else {
                $selectRect=$tab.Current.BoundingRectangle
                [RhwpAcceptanceInput]::Click([int]($selectRect.Left+[Math]::Min(35,$selectRect.Width/3)),[int]($selectRect.Top+$selectRect.Height/2),$app.Id)
            }
            $source=@(Wait-DocumentWindows 'the source file tab is active before the real drag' {
                param($windows) $s=@($windows | Where-Object {$_.Current.NativeWindowHandle -eq $sourceHandle.ToInt64()})[0]
                $s -and $s.Current.Name.Contains($filename) -and @(Read-RhwpParagraphs $s).Count -gt 0
            } | Where-Object {$_.Current.NativeWindowHandle -eq $sourceHandle.ToInt64()})[0]
            $t=$tab.Current.BoundingRectangle
            $landing=@(Get-DocumentTabs $destination)[0].Current.BoundingRectangle
            $x=[int]($t.Left+[Math]::Min(35,$t.Width/3))
            $y=[int]($t.Top+$t.Height/2)
            $endX=[int]($landing.Left+$landing.Width/2)
            $endY=[int]($landing.Top+$landing.Height/2)
            if ([RhwpTabProbeWindow]::RootAt($endX,$endY) -ne $destHandle) { throw 'The uncovered tab is not in its actual destination.' }
            $record.source=$sourceHandle.ToInt64()
            $record.destination=$destHandle.ToInt64()
            $record.landing=@($endX,$endY)
            $blocker=[IntPtr]::Zero
            try {
                if ($guard -eq 'caption') {
                    $bounds=$source.Current.BoundingRectangle
                    $region=Find-RhwpId $source 'TitleBarMenuDragRegion'
                    if (-not $region -or $region.Current.IsOffscreen) { $region=Find-RhwpId $source 'TitleBarTabDragRegion' }
                    if ($region -and -not $region.Current.IsOffscreen -and -not $region.Current.BoundingRectangle.IsEmpty) {
                        $caption=$region.Current.BoundingRectangle
                        $x=[int]($caption.Left+$caption.Width/2); $y=[int]($caption.Top+$caption.Height/2)
                    } else {
                        $y=[int]($bounds.Top+23)
                        $x=0
                        for ($probeX=[int]($bounds.Right-135); $probeX -gt $bounds.Left+30; $probeX-=4) {
                            if ([RhwpTabProbeWindow]::RootAt($probeX,$y) -eq $sourceHandle -and [RhwpTabProbeWindow]::IsCaption($sourceHandle,$probeX,$y)) { $x=$probeX; break }
                        }
                        if ($x -eq 0) { throw 'No native caption strip point was found.' }
                    }
                    if ([RhwpTabProbeWindow]::RootAt($x,$y) -ne $sourceHandle) { throw 'The actual title bar is covered.' }
                    [RhwpAcceptanceInput]::Drag($x,$y,$app.Id,$endX-$x,$endY-$y)
                    $null=Wait-DocumentWindows 'an ordinary title-bar drag moves the whole source window' {
                        param($windows) $s=@($windows | Where-Object {$_.Current.NativeWindowHandle -eq $sourceHandle.ToInt64()})[0]
                        $windows.Count -eq 2 -and $s -and @(Get-DocumentTabs $s).Count -eq 2 -and [Math]::Abs($s.Current.BoundingRectangle.Left-$bounds.Left) -gt 20
                    }
                    $record.captionMoved=$true
                } else {
                    if ([RhwpTabProbeWindow]::RootAt($x,$y) -ne $sourceHandle) { throw 'The actual source tab is covered.' }
                    if ($guard -eq 'foreignWindow') {
                        $blocker=[RhwpTabProbeWindow]::CoverLanding($endX,$endY)
                        if ([RhwpTabProbeWindow]::RootAt($endX,$endY) -ne $blocker) { throw 'The foreign topmost window does not actually cover the tab.' }
                        $record.foreignPid=$PID
                        $record.coveringHwnd=$blocker.ToInt64()
                    }
                    $midway=@([RhwpTabProbeWindow]::DragAcrossTabStrips($x,$y,$endX,$endY,$app.Id,($guard -eq 'escape')))
                    $record.whileHeld=$midway
                    $record.visiblePreviewWhileHeld=@($midway | Where-Object {$_ -match 'visible=True class=WinUIDesktopWin32WindowClass'}).Count -ge 3
                    $record.escapeBeforeLanding=($guard -eq 'escape')
                }
                $settled=@(Wait-DocumentWindows 'the real tear-out leaves the independent destination unchanged and preserves exactly one original file' {
                    param($windows) $dest=@($windows | Where-Object {$_.Current.NativeWindowHandle -eq $destHandle.ToInt64()})[0]
                    $all=@($windows | ForEach-Object { Get-DocumentTabs $_ })
                    $detached=@($windows | Where-Object {
                        $_.Current.NativeWindowHandle -ne $sourceHandle.ToInt64() -and $_.Current.NativeWindowHandle -ne $destHandle.ToInt64() -and
                        @(Get-DocumentTabs $_ | Where-Object {$_.Current.Name.Contains($filename)}).Count -eq 1
                    })
                    ($guard -eq 'caption' -or $record.visiblePreviewWhileHeld -or $detached.Count -eq 1) -and
                        $dest -and @(Get-DocumentTabs $dest).Count -eq 1 -and -not @(Get-DocumentTabs $dest)[0].Current.Name.Contains($filename) -and
                        $all.Count -eq 3 -and @($all | Where-Object {$_.Current.Name.Contains($filename)}).Count -eq 1
                })
                $record.fileOwnerAfterRelease=@($settled | Where-Object {
                    @(Get-DocumentTabs $_ | Where-Object {$_.Current.Name.Contains($filename)}).Count -eq 1
                })[0].Current.NativeWindowHandle
                $record.destinationTabs=1
            } finally {
                if ($blocker -ne [IntPtr]::Zero) { [void][RhwpTabProbeWindow]::DestroyWindow($blocker) }
            }
            foreach ($window in @(Get-AppWindows)) { Request-TabWindowClose $window }
            if (-not $app.WaitForExit(15000)) { throw "The clean $guard scenario did not exit." }
            $record.cleanExit=$true
            $app.Dispose(); $script:app=$null
        } catch {
            $record.error=$_.Exception.Message
            $guardFailures+=@("$guard $($_.Exception.Message)")
            if ($app -and -not $app.HasExited) {
                try { $record.windowsAtFailure=@(Get-TabWindowState) } catch {}
                try {
                    foreach ($window in @(Get-AppWindows)) { Request-TabWindowClose $window }
                    $null=$app.WaitForExit(6000)
                } catch {}
            }
            try { $record.cleanExit=Stop-RhwpProbe $app } finally { $script:app=$null }
        }
    }
    if ($guardFailures.Count) { throw ($guardFailures -join ' | ') }
}

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$app = $null
$settingsPath = Join-Path $env:LOCALAPPDATA 'rhwp/WinUI/settings.json'
$original = if (Test-Path -LiteralPath $settingsPath) { [IO.File]::ReadAllBytes($settingsPath) }
$result = [ordered]@{
    status = 'failed'
    historyAttempts = @()
    dragTargets = @()
    scenario = $Scenario
    historyOpenedDuringDrag = -not $SkipOwnedHistory
    executableSha256 = (Get-FileHash -LiteralPath $exe).Hash
}

try {
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($settingsPath))
    [IO.File]::WriteAllText($settingsPath, '{"Theme":0,"DefaultAgent":0}')
    $area = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
    $pairWidth = [int]($area.Width * .48)
    $height = [Math]::Min(620, $area.Height * 0.78)
    if ($Scenario -eq 'ReleaseGuards') {
        Test-TabReleaseGuards $exe $area $pairWidth $height
        $result.status='passed'
        return
    }
    if ($Scenario -ne 'RoundTripHistory') {
        $result.stage = 'move the last dirty tab from an independently launched single-tab window'
        $app = Start-RhwpProbe $exe
        $destination = @(Wait-DocumentWindows 'the new primary has exactly one blank tab' {
            param($windows) $windows.Count -eq 1 -and @(Get-DocumentTabs $windows[0]).Count -eq 1 -and
                (Find-RhwpId $windows[0] 'DocumentCanvas')
        })[0]
        $destinationHandle = $destination.Current.NativeWindowHandle
        Position-EditorWindow $destination ($area.Left + 6) ($area.Top + 25) $pairWidth $height
        # The destination remains a distinct, editable document after another window's last tab moves in.
        Focus-TabCanvas $destination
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
        Focus-TabCanvas $senderWindow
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
        Drag-DocumentTab (@(Get-DocumentTabs $senderWindow)[0]) ([int]($targetBounds.Left + $targetBounds.Width / 2)) ([int]($targetBounds.Top + $targetBounds.Height / 2)) -source $senderHandle -destination $destinationHandle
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
        # Both edits belong to generated untitled documents. Undo one in each original editor,
        # then close the exact remaining HWND without any confirmation before starting the next scenario.
        $result.stage = 'return both independent test documents to a clean blank and close their exact window'
        Focus-TabCanvas $destination
        Invoke-EditorKeys $destination @(0x11,0x5a)
        $destination = @(Wait-DocumentWindows 'undo clears only the original 5 document' {
            param($windows) $windows.Count -eq 1 -and @(Get-DocumentTabs $windows[0] | Where-Object {$_.Current.Name.Contains('*')}).Count -eq 1 -and
                (Read-RhwpParagraphs $windows[0]) -notcontains '5'
        })[0]
        $remainingDirty = @(Get-DocumentTabs $destination | Where-Object {$_.Current.Name.Contains('*')})[0]
        $selection=$null
        if ($remainingDirty.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$selection)) {
            $selection.Select()
        } else {
            $bounds=$remainingDirty.Current.BoundingRectangle
            $x=[int]($bounds.Left+[Math]::Min(30,$bounds.Width/3))
            $y=[int]($bounds.Top+$bounds.Height/2)
            if ([RhwpTabProbeWindow]::RootAt($x,$y) -ne [IntPtr]$destinationHandle) { throw 'The remaining dirty tab is covered.' }
            [RhwpAcceptanceInput]::Click($x,$y,$app.Id)
        }
        $destination = @(Wait-DocumentWindows 'the remaining dirty tab is the transferred six' {
            param($windows) $windows.Count -eq 1 -and (Read-RhwpParagraphs $windows[0]) -contains '6'
        })[0]
        Focus-TabCanvas $destination
        Invoke-EditorKeys $destination @(0x11,0x5a)
        $destination = @(Wait-DocumentWindows 'both independently launched editors undo to their own clean blank' {
            param($windows) $windows.Count -eq 1 -and @(Get-DocumentTabs $windows[0]).Count -eq 2 -and
                @(Get-DocumentTabs $windows[0] | Where-Object {$_.Current.Name.Contains('*')}).Count -eq 0 -and
                (Read-RhwpParagraphs $windows[0]) -notcontains '6'
        })[0]
        Request-TabWindowClose $destination
        if (-not $app.WaitForExit(15000)) { throw 'The exact HWND with two clean untitled documents did not exit.' }
        $result.lastTabTransfer.cleanExit = $true
        $app.Dispose()
        $app = $null
        if ($Scenario -eq 'IndependentLast') { $result.status='passed'; return }
    }
    $app = Start-RhwpProbe $exe
    $source = @(Wait-DocumentWindows 'one default document tab' {
        param($windows) $windows.Count -eq 1 -and @(Get-DocumentTabs $windows[0]).Count -eq 1
    })[0]
    $width = [Math]::Min(810, $area.Width * 0.66)
    Position-EditorWindow $source ($area.Left + 12) ($area.Top + 32) $width $height
    $sourceHandle = $source.Current.NativeWindowHandle
    Invoke-EditorKeys $source @(0x11, 0x4e)
    $source = @(Wait-DocumentWindows 'Ctrl+N creates a second tab in the original window' {
        param($windows) $windows.Count -eq 1 -and $windows[0].Current.NativeWindowHandle -eq $sourceHandle -and
            @(Get-DocumentTabs $windows[0]).Count -eq 2
    })[0]
    $result.focusAfterNewTab = [System.Windows.Automation.AutomationElement]::FocusedElement.Current.AutomationId
    Focus-TabCanvas $source
    Invoke-EditorKeys $source @(0x32)
    $source = @(Wait-DocumentWindows 'only the new tab in the exact window has the first undoable native edit' {
        param($windows)
        if ($windows.Count -ne 1 -or $windows[0].Current.NativeWindowHandle -ne $sourceHandle) { return $false }
        $items = @(Get-DocumentTabs $windows[0])
        $items.Count -eq 2 -and -not $items[0].Current.Name.Contains('*') -and $items[1].Current.Name.Contains('*') -and
            (Read-RhwpParagraphs $windows[0]) -contains '2'
    })[0]
    Invoke-EditorKeys $source @(0x33)
    $source = @(Wait-DocumentWindows 'the second tab contains unsaved text' {
        param($windows) $windows.Count -eq 1 -and (Read-RhwpParagraphs $windows[0]) -contains '23'
    })[0]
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
    Focus-TabCanvas $moved
    if ((Read-RhwpParagraphs $moved) -notcontains '23') { throw 'The target editor is not the 23 document before Undo.' }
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
            $result.stage = 'transfer the dirty tab between independently launched windows'
            if ((Read-RhwpParagraphs $from) -notcontains '2') { throw 'The dirty tab is not active in the first window.' }
            if (-not $SkipOwnedHistory) {
                $history = Open-OwnedTabHistory $from
                $historyHandle = [IntPtr]$history.Current.NativeWindowHandle
                # Both tab strips must stay visible beneath the real modeless window.
                Position-EditorWindow $history ($area.Left + $area.Width * .24) ($area.Top + $height * .48) $pairWidth $height
            } else {
                Focus-TabCanvas $from
            }
        }
        [void][RhwpAcceptanceInput]::SetForegroundWindow([IntPtr]$fromHandle)
        Start-Sleep -Milliseconds 200
        $targetBounds = $toTabs[0].Current.BoundingRectangle
        Drag-DocumentTab $mover ([int]($targetBounds.Left + $targetBounds.Width * .5)) ([int]($targetBounds.Top + $targetBounds.Height / 2)) -source $fromHandle -destination $toHandle -CrossTabStrips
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
            if (-not $SkipOwnedHistory) {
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
            }
            Focus-TabCanvas $to
            Invoke-EditorKeys $to @(0x23)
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
    $result.stage = 'close the actual window after separate dirty decisions for two documents'
    $source = @(Get-AppWindows)[0]
    Set-EditorForeground $source
    Invoke-EditorKeys $source @(0x11,0x4e)
    $source = @(Wait-DocumentWindows 'one additional blank tab for the second dirty close decision' {
        param($windows) $windows.Count -eq 1 -and $windows[0].Current.NativeWindowHandle -eq $sourceHandle -and
            @(Get-DocumentTabs $windows[0]).Count -eq 5
    })[0]
    Focus-TabCanvas $source
    Invoke-EditorKeys $source @(0x38)
    $source = @(Wait-DocumentWindows 'the original and temporary eight are the only two dirty documents' {
        param($windows) $windows.Count -eq 1 -and (Read-RhwpParagraphs $windows[0]) -contains '8' -and
            @(Get-DocumentTabs $windows[0] | Where-Object {$_.Current.Name.Contains('*')}).Count -eq 2
    })[0]
    Close-DirtyTabSession $source 2
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    if ($app -and -not $app.HasExited) {
        try {
            $result.nativeWindowsAtFailure = @(Get-TabWindowState)
            $result.allNativeHandles = @([RhwpTabProbeWindow]::ProcessWindows($app.Id,$false) | ForEach-Object {[RhwpTabProbeWindow]::Describe($_)})
            $result.threadStates = @($app.Threads | ForEach-Object { "$($_.Id) $($_.ThreadState)" })
            $testPipe = [IO.Pipes.NamedPipeClientStream]::new('.', "rhwp.winui.launch.$($app.Id)", [IO.Pipes.PipeDirection]::InOut)
            try { $testPipe.Connect(500); $result.launchRouterResponding=$true }
            catch { $result.launchRouterResponding=$false }
            finally { $testPipe.Dispose() }
            if ($env:RHWP_TAB_DIAGNOSTICS -and (Test-Path $env:RHWP_TAB_DIAGNOSTICS)) {
                $result.lifecycleTrace=@(Get-Content $env:RHWP_TAB_DIAGNOSTICS -Tail 100)
            }
        } catch { $result.shutdownInspection = $_.Exception.Message }
    }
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
