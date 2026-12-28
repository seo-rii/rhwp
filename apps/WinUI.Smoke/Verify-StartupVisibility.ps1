[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppPath,
    [Parameter(Mandatory)][string]$Helpers,
    [Parameter(Mandatory)][string]$Evidence,
    [ValidateRange(3, 120)][int]$IdleObservationSeconds = 3
)
$ErrorActionPreference = 'Stop'
. $Helpers
. (Join-Path $PSScriptRoot 'PhysicalProbeForeground.ps1')
Add-Type -AssemblyName System.Drawing,System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class RhwpStartupWindow
{
    [DllImport("user32.dll", EntryPoint="SendMessageTimeoutW", ExactSpelling=true)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam,
        IntPtr lParam, uint flags, uint milliseconds, out IntPtr result);

    public static bool Responds(IntPtr window)
    {
        IntPtr result;
        return SendMessageTimeout(window, 0, IntPtr.Zero, IntPtr.Zero, 2, 1500, out result) != IntPtr.Zero;
    }

    public sealed class DispatcherHold : IDisposable
    {
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("kernel32.dll", SetLastError=true)]
        private static extern SafeWaitHandle OpenThread(uint access, bool inherit, uint thread);
        [DllImport("kernel32.dll", SetLastError=true)]
        private static extern uint GetProcessIdOfThread(SafeWaitHandle thread);
        [DllImport("kernel32.dll", SetLastError=true)]
        private static extern uint SuspendThread(SafeWaitHandle thread);
        [DllImport("kernel32.dll", SetLastError=true)]
        private static extern uint ResumeThread(SafeWaitHandle thread);

        private SafeWaitHandle handle;
        public readonly uint ThreadId;
        public DispatcherHold(Process owner, IntPtr window)
        {
            owner.Refresh();
            uint process;
            ThreadId = GetWindowThreadProcessId(window, out process);
            if (owner.HasExited || owner.ProcessName != "Rhwp.WinUI" || window == IntPtr.Zero ||
                window != owner.MainWindowHandle || ThreadId == 0 || process != owner.Id)
                throw new InvalidOperationException("Expected the started editor and its own ready main window.");
            // THREAD_SUSPEND_RESUME | THREAD_QUERY_LIMITED_INFORMATION. The pipe listener stays runnable.
            handle = OpenThread(0x0002 | 0x0800, false, ThreadId);
            try
            {
                if (handle.IsInvalid || GetProcessIdOfThread(handle) != process)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                uint previous = SuspendThread(handle);
                if (previous == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
                if (previous != 0)
                {
                    Dispose();
                    throw new InvalidOperationException("The editor dispatcher was already suspended.");
                }
            }
            catch { if (handle != null) handle.Dispose(); throw; }
        }
        public void Dispose()
        {
            if (handle == null) return;
            try
            {
                if (ResumeThread(handle) == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { handle.Dispose(); handle = null; }
        }
    }
}
'@

function Get-LaunchTabNames($window) {
    $view = Find-RhwpId $window 'DocumentTabs'
    if (!$view) { return }
    $byId = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'DocumentTab')
    foreach ($tab in $view.FindAll([System.Windows.Automation.TreeScope]::Descendants, $byId)) {
        $tab.Current.Name
    }
}

function Test-VisibleCanvas($canvas, [IntPtr]$window) {
    if (!$canvas -or $canvas.Current.IsOffscreen) { return $false }
    $bounds = $canvas.Current.BoundingRectangle
    if ($bounds.IsEmpty) { return $false }
    $paper = [Drawing.Rectangle]::FromLTRB([int]$bounds.Left, [int]$bounds.Top, [int]$bounds.Right, [int]$bounds.Bottom)
    $work = [Windows.Forms.Screen]::FromHandle($window).WorkingArea
    $visible = [Drawing.Rectangle]::Intersect($work, $paper)
    return $visible.Width -ge 100 -and $visible.Height -ge 100
}

function Test-LaunchFilePage($window) {
    $page = Find-RhwpId $window 'PagePosition'
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if (!(Test-VisibleCanvas $canvas ([IntPtr]$window.Current.NativeWindowHandle)) -or
        $page.Current.Name -notmatch '^1\s*/\s*1(?!\d)') { return $false }
    foreach ($paragraph in (Find-RhwpClass $canvas 'DocumentParagraph')) {
        if (!$paragraph.Current.IsOffscreen -and !$paragraph.Current.BoundingRectangle.IsEmpty -and
            $paragraph.Current.Name -ceq '안녕 Hello 123') { return $true }
    }
    return $false
}

function Get-LaunchDocumentWindows($process) {
    $ae = [System.Windows.Automation.AutomationElement]
    $own = [System.Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty, $process.Id)
    foreach ($candidate in $ae::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $own)) {
        if (!$candidate.Current.IsOffscreen -and [RhwpPhysicalProbeWindow]::Cloak([IntPtr]$candidate.Current.NativeWindowHandle) -eq 0 -and
            (Find-RhwpId $candidate 'DocumentTabs')) { $candidate }
    }
}

function Read-LaunchWorkspace {
    try { return [IO.File]::ReadAllText($manifest) | ConvertFrom-Json }
    catch [IO.IOException] { return $null }
}

function Test-UnresponsiveOwner([string]$executable, [string]$savedWindowId, [string]$savedTabId) {
    $source = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../samples/hwpx/ref/ref_text.hwpx')).ProviderPath
    $sample = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-실행-'+[Guid]::NewGuid().ToString('N')+'.hwpx')
    $sampleName = [IO.Path]::GetFileName($sample)
    $sourceName = [IO.Path]::GetFileName($source)
    $marker = (Get-Random -Minimum 10000000 -Maximum 99999999).ToString()
    $owner = $null
    $fallback = $null
    $forwarder = $null
    $attempt = [ordered]@{readyLimitMs=30000; workspaceWindow=$savedWindowId; workspaceTab=$savedTabId}
    $report.relaunch = $attempt
    try {
        Copy-Item -LiteralPath $source -Destination $sample
        $report.stage = 'checkpoint a live document before stalling its window'
        $owner = Start-RhwpProbe $executable
        $window = Wait-RhwpState $owner 'restored blank editor' { param($root)
            $tabs = @(Get-LaunchTabNames $root)
            $tabs.Count -eq 1 -and $tabs[0] -ceq '새 문서' -and (Find-RhwpId $root 'DocumentCanvas')
        }
        $original = [IntPtr]$window.Current.NativeWindowHandle
        $attempt.ownerPid = $owner.Id
        $attempt.ownerWindow = $original.ToInt64()
        Set-RhwpForeground $owner
        if (!(Test-RhwpFocus $owner 'DirectEditorInput')) {
            $canvas = (Find-RhwpId $window 'DocumentCanvas').Current.BoundingRectangle
            $view = (Find-RhwpId $window 'DocumentViewport').Current.BoundingRectangle
            $area = [System.Windows.Rect]::Intersect($canvas, $view)
            if ($area.IsEmpty) { throw 'The restored document has no clickable canvas.' }
            $x = [int]($area.Left + [Math]::Min(80, $area.Width/2))
            $y = [int]($area.Top + [Math]::Min(110, $area.Height/2))
            if (![RhwpPhysicalProbeWindow]::CanHit($original, $x, $y)) { throw 'The owned canvas is covered.' }
            [RhwpAcceptanceInput]::Click($x, $y, $owner.Id)
            $null = Wait-RhwpState $owner 'owned editing focus' { Test-RhwpFocus $owner 'DirectEditorInput' }
        }
        Send-RhwpDigits $owner $marker
        $null = Wait-RhwpState $owner 'unsaved edit and matching checkpoint' { param($root)
            $state = Read-LaunchWorkspace
            if (!$state -or @($state.Windows).Count -ne 1 -or @($state.Windows[0].Tabs).Count -ne 1) { return $false }
            $tab = $state.Windows[0].Tabs[0]
            $state.Windows[0].Id -eq $savedWindowId -and $tab.Id -eq $savedTabId -and $tab.Dirty -and
                $tab.Snapshot.ByteLength -gt 0 -and @(Read-RhwpParagraphs $root) -contains $marker
        }
        $checkpoint = (Read-LaunchWorkspace).Windows[0].Tabs[0].Snapshot
        $snapshot = Join-Path (Split-Path -Parent $manifest) $checkpoint.File
        $attempt.checkpointSha256 = $checkpoint.Sha256
        if ((Get-FileHash -LiteralPath $snapshot).Hash -ne $checkpoint.Sha256) { throw 'Invalid original checkpoint.' }

        $report.stage = 'launch an HWPX while its elected owner cannot dispatch'
        if (!$owner.WaitForInputIdle(2500) -or ![RhwpStartupWindow]::Responds($original)) {
            throw 'The original editor was unresponsive before the hold.'
        }
        $hold = [RhwpStartupWindow+DispatcherHold]::new($owner, $original)
        try {
            $attempt.dispatcherThread = $hold.ThreadId
            if ([RhwpStartupWindow]::Responds($original)) { throw 'The held editor window still dispatched messages.' }
            # The single-instance pipe accepts the second connection only after servicing the first.
            for ($i=0; $i -lt 2; $i++) {
                $client = [IO.Pipes.NamedPipeClientStream]::new('.', "rhwp.winui.launch.$($owner.Id)", [IO.Pipes.PipeDirection]::InOut)
                try { $client.Connect(3000) } finally { $client.Dispose() }
            }
            $attempt.listenerResponded = $true
            $journalHash = (Get-FileHash -LiteralPath $manifest).Hash
            $timer = [Diagnostics.Stopwatch]::StartNew()
            $fallback = Start-RhwpProbe $executable $sample
            $attempt.fallbackPid = $fallback.Id
            $window = Wait-RhwpState $fallback 'independent named 1/1 HWPX page with visible sample text' { param($root)
                $tabs = @(Get-LaunchTabNames $root)
                $tabs.Count -eq 1 -and $tabs[0] -ceq $sampleName -and $fallback.MainWindowTitle.Contains($sampleName) -and (Test-LaunchFilePage $root)
            } ($attempt.readyLimitMs/1000)
            $attempt.readyMs = $timer.ElapsedMilliseconds
            $other = [IntPtr]$window.Current.NativeWindowHandle
            $attempt.fallbackWindow = $other.ToInt64()
            $attempt.fileTab = $sampleName
            $attempt.page = (Find-RhwpId $window 'PagePosition').Current.Name
            if ($attempt.readyMs -gt $attempt.readyLimitMs -or $fallback.Id -eq $owner.Id -or $other -eq $original -or
                [RhwpPhysicalProbeWindow]::Owner($other) -ne $fallback.Id -or [RhwpPhysicalProbeWindow]::Cloak($other) -ne 0 -or
                ![RhwpStartupWindow]::Responds($other) -or [RhwpStartupWindow]::Responds($original)) {
                throw 'The named document did not surface independently within its launch budget.'
            }
            if ((Get-FileHash -LiteralPath $manifest).Hash -ne $journalHash -or
                (Get-FileHash -LiteralPath $snapshot).Hash -ne $checkpoint.Sha256) {
                throw 'Launching the independent editor replaced the original workspace or checkpoint.'
            }
        } finally { $hold.Dispose() }

        $report.stage = 'drain earlier requests and check the recovered owner'
        # A different HWPX reaches the same owner's serial launch queue behind any delayed requests.
        $forwarder = Start-RhwpProbe $executable $source
        if (!$forwarder.WaitForExit(15000) -or $forwarder.ExitCode -ne 0) { throw 'The recovered owner did not accept the next launch.' }
        $window = Wait-RhwpState $owner 'exactly the original tab and the subsequent healthy file activation' { param($root)
            $state = Read-LaunchWorkspace
            if (!$state -or @($state.Windows).Count -ne 1 -or $state.Windows[0].Id -ne $savedWindowId) { return $false }
            $tabs = @($state.Windows[0].Tabs)
            $names = @(Get-LaunchTabNames $root)
            $tabs.Count -eq 2 -and $tabs[0].Id -eq $savedTabId -and $tabs[0].Snapshot.Sha256 -eq $checkpoint.Sha256 -and
                $tabs[1].Location.Path -eq $source -and $state.Windows[0].ActiveTab -eq $tabs[1].Id -and
                $names.Count -eq 2 -and $names[0].Contains('새 문서') -and $names[1] -ceq $sourceName -and
                $owner.MainWindowTitle.Contains($sourceName) -and (Test-LaunchFilePage $root)
        }
        $windows = @(Get-LaunchDocumentWindows $owner)
        $independent = @(Get-LaunchDocumentWindows $fallback)
        if ($windows.Count -ne 1 -or [IntPtr]$windows[0].Current.NativeWindowHandle -ne $original -or
            $independent.Count -ne 1 -or [IntPtr]$independent[0].Current.NativeWindowHandle -ne $other -or
            (@(Get-LaunchTabNames $independent[0]) -join '|') -cne $sampleName -or !(Test-LaunchFilePage $independent[0])) {
            throw 'Unexpected document window or tab after the original dispatcher resumed.'
        }
        $attempt.recoveredTabs = @(Get-LaunchTabNames $window)
        $attempt.recoveredWindows = $windows.Count
        if (!$fallback.CloseMainWindow() -or !$fallback.WaitForExit(10000) -or $fallback.ExitCode -ne 0) {
            throw 'The independent editor did not close normally while the original owned the workspace.'
        }
        $attempt.fallbackExitCode = $fallback.ExitCode
        $state = Read-LaunchWorkspace
        $tabs = @($state.Windows[0].Tabs)
        if (@($state.Windows).Count -ne 1 -or $state.Windows[0].Id -ne $savedWindowId -or $tabs.Count -ne 2 -or
            $tabs[0].Id -ne $savedTabId -or $tabs[0].Snapshot.Sha256 -ne $checkpoint.Sha256 -or
            $tabs[1].Location.Path -ne $source -or (Get-FileHash -LiteralPath $snapshot).Hash -ne $checkpoint.Sha256) {
            throw 'Closing the independent editor lost the original workspace or checkpoint.'
        }
        $attempt.isolatedWorkspace = $true
    } finally {
        # A failed assertion can leave a stalled launcher or a dirty-document prompt.
        # These handles refer only to children started by this test.
        $cleanupErrors = @()
        foreach ($process in @($forwarder, $fallback, $owner)) {
            if (!$process) { continue }
            try {
                if (!$process.HasExited) {
                    $process.Kill()
                    if (!$process.WaitForExit(5000)) { throw "Editor PID $($process.Id) survived cleanup." }
                }
            } catch { $cleanupErrors += $_.Exception.Message }
            finally { $process.Dispose() }
        }
        if (Test-Path -LiteralPath $sample) { Remove-Item -LiteralPath $sample }
        if ($cleanupErrors.Count) { throw ($cleanupErrors -join ' ') }
    }
}

$exe = (Resolve-Path -LiteralPath $AppPath).ProviderPath
$profilePath = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'rhwp\WinUI'
$manifest = Join-Path $profilePath 'workspace\workspace.json'
if (@(Get-Process -Name 'Rhwp.WinUI' -ErrorAction SilentlyContinue).Count -or
    ((Test-Path -LiteralPath $profilePath) -and @(Get-ChildItem -LiteralPath $profilePath -Force).Count)) {
    throw 'This test requires an empty, isolated editor profile.'
}
$machineLogicalProcessors = (Get-CimInstance Win32_ComputerSystem).NumberOfLogicalProcessors
if ($machineLogicalProcessors -lt 1) { throw 'The machine logical processor count is unavailable.' }
$report = [ordered]@{
    status='failed'; stage='cold launch'; executableSha256=(Get-FileHash -LiteralPath $exe).Hash
    os=(Get-CimInstance Win32_OperatingSystem).Caption; version=[Environment]::OSVersion.VersionString
    logicalProcessors=[Environment]::ProcessorCount; machineLogicalProcessors=$machineLogicalProcessors
    displays=[Windows.Forms.Screen]::AllScreens.Count; launches=@()
}
$app = $null
$dpi = [RhwpPhysicalProbeWindow]::SetThreadDpiAwarenessContext([IntPtr](-4))
try {
    foreach ($stage in @('cold launch', 'restore from a disconnected display')) {
        $report.stage = $stage
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $app = Start-RhwpProbe $exe
        # Moving, maximizing or activating the window here would conceal a failed startup.
        $window = Wait-RhwpState $app $stage { param($root)
            if (!$app.MainWindowTitle.Contains('새 문서') -or
                [RhwpPhysicalProbeWindow]::Cloak($app.MainWindowHandle) -ne 0 -or
                ![RhwpStartupWindow]::Responds($app.MainWindowHandle)) { return $false }
            $canvas = Find-RhwpId $root 'DocumentCanvas'
            $page = Find-RhwpId $root 'PagePosition'
            $status = Find-RhwpId $root 'DocumentStatus'
            return $page.Current.Name -match '^1\s*/\s*1(?!\d)' -and !$status.Current.Name -and
                (Test-VisibleCanvas $canvas $app.MainWindowHandle)
        } 45
        $readyMs = $timer.ElapsedMilliseconds
        $app.Refresh()
        $launchCpuMs = $app.TotalProcessorTime.TotalMilliseconds
        $cpuObservedMs = $timer.Elapsed.TotalMilliseconds
        $observation = [ordered]@{
            stage=$stage; title=$app.MainWindowTitle; readyMs=$readyMs
            bounds=$window.Current.BoundingRectangle.ToString()
            workArea=[Windows.Forms.Screen]::FromHandle($app.MainWindowHandle).WorkingArea.ToString()
            launchCpuMs=[Math]::Round($launchCpuMs, 2)
            launchCpuObservedMs=[Math]::Round($cpuObservedMs, 2)
            launchMachinePercent=[Math]::Round(100 * $launchCpuMs / $cpuObservedMs / $machineLogicalProcessors, 2)
            readyWorkingSetBytes=$app.WorkingSet64; readyPrivateBytes=$app.PrivateMemorySize64
            idleCorePercent=@(); idleMachinePercent=@(); idleElapsedMs=@()
        }
        $report.launches += $observation
        # One saturated logical core is 100 here, irrespective of the runner's processor count.
        # Always observe the requested idle window. Keep the original three-sample retry budget
        # when the process is still busy at the end of that window.
        $idleClock = [Diagnostics.Stopwatch]::StartNew()
        $minimumSamples = [int][Math]::Ceiling($IdleObservationSeconds / 3.0)
        for ($sample = 1; $sample -le $minimumSamples + 2; $sample++) {
            $app.Refresh()
            $startCpu = $app.TotalProcessorTime
            $timer.Restart()
            Start-Sleep -Seconds 3
            $app.Refresh()
            $percent = 100 * ($app.TotalProcessorTime - $startCpu).TotalMilliseconds / $timer.Elapsed.TotalMilliseconds
            $observation.idleCorePercent += [Math]::Round($percent, 2)
            $observation.idleMachinePercent += [Math]::Round($percent / $machineLogicalProcessors, 2)
            $observation.idleElapsedMs += $idleClock.ElapsedMilliseconds
            if (![RhwpStartupWindow]::Responds($app.MainWindowHandle)) { throw "Unresponsive editor after $stage." }
            if ($sample -ge $minimumSamples -and $percent -lt 50) { break }
        }
        if ($percent -ge 50) { throw "The idle editor kept at least half of one logical core busy after $stage." }
        if ([RhwpAcceptanceInput]::IsForegroundProcess($app.Id)) {
            $suffix = 'launch' + $report.launches.Count + '.png'
            $observation.capture = Save-RhwpWindowCapture $app $window ([IO.Path]::ChangeExtension($Evidence, $suffix))
        }
        if (!$app.CloseMainWindow() -or !$app.WaitForExit(15000) -or $app.ExitCode -ne 0) {
            throw "The unmodified blank document did not close normally after $stage."
        }
        $app.Dispose()
        $app = $null

        $state = Get-Content -Raw -LiteralPath $manifest -Encoding UTF8 | ConvertFrom-Json
        if (@($state.Windows).Count -ne 1 -or @($state.Windows[0].Tabs).Count -ne 1) {
            throw 'Expected one window with one blank document in the session journal.'
        }
        $saved = $state.Windows[0]
        if ($stage -eq 'cold launch') {
            $windowId = $saved.Id
            $tabId = $saved.Tabs[0].Id
            $desktop = [Windows.Forms.SystemInformation]::VirtualScreen
            $saved.X = $desktop.Left - 8000
            $saved.Y = $desktop.Bottom + 8000
            $saved.Presentation = 'normal'
            [IO.File]::WriteAllText($manifest, ($state | ConvertTo-Json -Depth 30), [Text.UTF8Encoding]::new($false))
        }
        elseif ($saved.Id -ne $windowId -or $saved.Tabs[0].Id -ne $tabId) {
            throw 'The restored window or blank tab was replaced.'
        }
    }
    Test-UnresponsiveOwner $exe $windowId $tabId
    $report.status = 'passed'
    $report.stage = 'complete'
}
catch { $report.error = $_.Exception.Message; throw }
finally {
    if ($app) { $null = Stop-RhwpProbe $app; $app.Dispose() }
    if ($dpi -ne [IntPtr]::Zero) { $null = [RhwpPhysicalProbeWindow]::SetThreadDpiAwarenessContext($dpi) }
    [IO.File]::WriteAllText($Evidence, ($report | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
}
