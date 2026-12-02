[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppPath,
    [Parameter(Mandatory)][string]$Helpers,
    [Parameter(Mandatory)][string]$Evidence
)
$ErrorActionPreference = 'Stop'
. $Helpers
. (Join-Path $PSScriptRoot 'PhysicalProbeForeground.ps1')
Add-Type -AssemblyName System.Drawing,System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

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
}
'@

$exe = (Resolve-Path -LiteralPath $AppPath).ProviderPath
$profilePath = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'rhwp\WinUI'
$manifest = Join-Path $profilePath 'workspace\workspace.json'
if (@(Get-Process -Name 'Rhwp.WinUI' -ErrorAction SilentlyContinue).Count -or
    ((Test-Path -LiteralPath $profilePath) -and @(Get-ChildItem -LiteralPath $profilePath -Force).Count)) {
    throw 'This test requires an empty, isolated editor profile.'
}
$report = [ordered]@{
    status='failed'; stage='cold launch'; executableSha256=(Get-FileHash -LiteralPath $exe).Hash
    os=(Get-CimInstance Win32_OperatingSystem).Caption; version=[Environment]::OSVersion.VersionString
    logicalProcessors=[Environment]::ProcessorCount; displays=[Windows.Forms.Screen]::AllScreens.Count; launches=@()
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
            if (!$canvas -or $canvas.Current.IsOffscreen -or $page.Current.Name -notmatch '^1\s*/\s*1(?!\d)' -or
                $status.Current.Name) { return $false }
            $bounds = $canvas.Current.BoundingRectangle
            if ($bounds.IsEmpty) { return $false }
            $pageRect = [Drawing.Rectangle]::FromLTRB([int]$bounds.Left, [int]$bounds.Top,
                [int]$bounds.Right, [int]$bounds.Bottom)
            $work = [Windows.Forms.Screen]::FromHandle($app.MainWindowHandle).WorkingArea
            $visible = [Drawing.Rectangle]::Intersect($work, $pageRect)
            return $visible.Width -ge 100 -and $visible.Height -ge 100
        } 45
        $observation = [ordered]@{
            stage=$stage; title=$app.MainWindowTitle; readyMs=$timer.ElapsedMilliseconds
            bounds=$window.Current.BoundingRectangle.ToString()
            workArea=[Windows.Forms.Screen]::FromHandle($app.MainWindowHandle).WorkingArea.ToString()
            idleCorePercent=@()
        }
        $report.launches += $observation
        # One saturated logical core is 100 here, irrespective of the runner's processor count.
        for ($sample = 0; $sample -lt 3; $sample++) {
            $app.Refresh()
            $startCpu = $app.TotalProcessorTime
            $timer.Restart()
            Start-Sleep -Seconds 3
            $app.Refresh()
            $percent = 100 * ($app.TotalProcessorTime - $startCpu).TotalMilliseconds / $timer.Elapsed.TotalMilliseconds
            $observation.idleCorePercent += [Math]::Round($percent, 2)
            if (![RhwpStartupWindow]::Responds($app.MainWindowHandle)) { throw "Unresponsive editor after $stage." }
            if ($percent -lt 50) { break }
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
    $report.status = 'passed'
    $report.stage = 'complete'
}
catch { $report.error = $_.Exception.Message; throw }
finally {
    if ($app) { $null = Stop-RhwpProbe $app; $app.Dispose() }
    if ($dpi -ne [IntPtr]::Zero) { $null = [RhwpPhysicalProbeWindow]::SetThreadDpiAwarenessContext($dpi) }
    [IO.File]::WriteAllText($Evidence, ($report | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
}
