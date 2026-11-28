[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $PageFixture,
    [Parameter(Mandatory)][string] $TableFixture,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public static class RhwpPropertyProbeWindow
{
    private const uint GwOwner = 4;
    private const uint GaRoot = 2;
    private delegate bool WindowVisitor(IntPtr window, IntPtr context);

    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor visitor, IntPtr context);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr window);

    public static IntPtr Owner(IntPtr window) { return GetWindow(window, GwOwner); }
    public static IntPtr Root(IntPtr window) { return GetAncestor(window, GaRoot); }

    public static IntPtr[] VisibleWindows(int process)
    {
        var handles = new List<IntPtr>();
        EnumWindows(delegate(IntPtr window, IntPtr context)
        {
            uint candidate;
            GetWindowThreadProcessId(window, out candidate);
            if (candidate == (uint)process && IsWindowVisible(window)) handles.Add(window);
            return true;
        }, IntPtr.Zero);
        return handles.ToArray();
    }
}
'@

function Wait-ProbeValue($process, [string] $description, [scriptblock] $probe) {
    $deadline = [DateTime]::UtcNow.AddSeconds(12)
    do {
        if ($process.HasExited) { throw "RHWP exited while checking $description." }
        try {
            $value = & $probe
            if ($value) { return $value }
        }
        catch [System.Windows.Automation.ElementNotAvailableException] {}
        Start-Sleep -Milliseconds 120
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out checking $description."
}

function Test-Command($element, [int] $processId) {
    return $element -and $element.Current.ProcessId -eq $processId -and $element.Current.IsEnabled -and
        -not $element.Current.IsOffscreen -and -not $element.Current.BoundingRectangle.IsEmpty
}

function Click-Command($element, [int] $processId) {
    if (-not (Test-Command $element $processId)) { throw 'The expected physical control is unavailable.' }
    $bounds = $element.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($bounds.Left + $bounds.Width / 2), [int]($bounds.Top + $bounds.Height / 2), $processId)
}

function Invoke-EditorCommand($process, $editor, [string] $id) {
    $command = Wait-ProbeValue $process $id {
        $control = Find-RhwpId $editor $id
        if (Test-Command $control $process.Id) { $control }
    }
    $command.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Find-FirstTableCell($editor) {
    $canvas = Find-RhwpId $editor 'DocumentCanvas'
    if ($canvas) {
        Find-RhwpClass $canvas 'DocumentParagraph' | Where-Object {
            $_.Current.AutomationId -match '^paragraph:r[0-9]+:s[0-9]+:p[0-9]+:t[0-9]+:c0:p0$' -and
                $_.Current.Name -ceq '1' -and -not $_.Current.IsOffscreen -and -not $_.Current.BoundingRectangle.IsEmpty
        } | Select-Object -First 1
    }
}

function Invoke-TableCommand($process, $editor, [string] $id) {
    Set-RhwpForeground $process
    $cell = Wait-ProbeValue $process 'the first published table cell' { Find-FirstTableCell $editor }
    $bounds = $cell.Current.BoundingRectangle
    [RhwpAcceptanceInput]::RightClick([int]($bounds.Left + $bounds.Width / 2), [int]($bounds.Top + $bounds.Height / 2), $process.Id)
    Invoke-EditorCommand $process $editor $id
}

function Find-PropertyWindow($process, [IntPtr] $editorHandle, [string] $title, [string[]] $expectedControls) {
    foreach ($handle in [RhwpPropertyProbeWindow]::VisibleWindows($process.Id)) {
        if ($handle -eq $editorHandle -or [RhwpPropertyProbeWindow]::Owner($handle) -ne $editorHandle -or
            [RhwpPropertyProbeWindow]::Root($handle) -ne $handle) { continue }
        $element = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
        if ($element.Current.ProcessId -ne $process.Id -or $element.Current.Name -cne $title) { continue }
        $missing = @($expectedControls | Where-Object { -not (Find-RhwpId $element $_) })
        if ($missing.Count -eq 0) { return [PSCustomObject]@{ handle = $handle; element = $element } }
    }
}

function Verify-CancelAndReopen($process, [IntPtr] $editorHandle, [string] $title,
        [string[]] $fields, [scriptblock] $open) {
    $expectedControls = @($fields) + @('PropertyApply', 'PropertyClose')
    $proof = @()
    foreach ($attempt in 1..2) {
        & $open
        $dialog = Wait-ProbeValue $process "the distinct owned $title window with its property controls" {
            Find-PropertyWindow $process $editorHandle $title $expectedControls
        }
        $proof += [PSCustomObject]@{
            open = $attempt
            title = $dialog.element.Current.Name
            handle = $dialog.handle.ToInt64()
            ownerHandle = [RhwpPropertyProbeWindow]::Owner($dialog.handle).ToInt64()
            controls = $expectedControls
        }

        $close = Find-RhwpId $dialog.element 'PropertyClose'
        if (-not (Test-Command $close $process.Id)) { throw "The cancel button in $title is unavailable." }
        $close.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $null = Wait-ProbeValue $process "destruction of the canceled $title HWND and re-enabled editor" {
            if ([RhwpPropertyProbeWindow]::IsWindow($dialog.handle)) { return $false }
            $editorWindow = [System.Windows.Automation.AutomationElement]::FromHandle($editorHandle)
            $newDocument = Find-RhwpId $editorWindow 'NewDocument'
            return $newDocument -and $newDocument.Current.IsEnabled
        }
        $proof[-1] | Add-Member -NotePropertyName canceledHwndDestroyed -NotePropertyValue $true
    }
    return $proof
}

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$result = [ordered]@{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    appSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    fixtures = [ordered]@{}
    properties = @()
}
$app = $null
$temp = $null
try {
    $temp = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-properties-' + [Guid]::NewGuid().ToString('N'))
    $null = [IO.Directory]::CreateDirectory($temp)
    foreach ($spec in @(@{ fixture = $PageFixture; kind = 'page' }, @{ fixture = $TableFixture; kind = 'table' })) {
        $original = (Resolve-Path -LiteralPath $spec.fixture).Path
        $originalHash = (Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash.ToLowerInvariant()
        $result.fixtures[$spec.kind] = $originalHash
        $copy = Join-Path $temp ($spec.kind + '.hwpx')
        Copy-Item -LiteralPath $original -Destination $copy
        $app = Start-RhwpProbe $exe $copy
        $editor = Wait-RhwpState $app 'fixture first paint and document UIA text' {
            param($w)
            $app.MainWindowTitle.Contains([IO.Path]::GetFileName($copy)) -and
                (Find-RhwpId $w 'PagePosition').Current.Name -match '^1\s*/' -and @(Read-RhwpParagraphs $w).Count -gt 0
        }
        $editorHandle = $app.MainWindowHandle
        $cleanTitle = $app.MainWindowTitle
        if ($spec.kind -eq 'page') {
            $result.properties += @(Verify-CancelAndReopen $app $editorHandle '쪽 설정' @('PaperOrientation', 'PaperWidth', 'MarginLeft') {
                Set-RhwpForeground $app
                Click-Command (Find-RhwpId $editor 'PageMenu') $app.Id
                Invoke-EditorCommand $app $editor 'PageSetup'
            })
        }
        else {
            $result.properties += @(Verify-CancelAndReopen $app $editorHandle '표 속성' @('TableObjectPageBreak', 'TableObjectRepeatHeader') {
                Invoke-TableCommand $app $editor 'ContextTableObjectProperties'
            })
            $result.properties += @(Verify-CancelAndReopen $app $editorHandle '표 크기' @('TableObjectWidth', 'TableObjectHeight') {
                Invoke-TableCommand $app $editor 'ContextResizeTableObject'
            })
        }
        $app.Refresh()
        if ($app.MainWindowTitle -cne $cleanTitle -or
            (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash.ToLowerInvariant() -cne $originalHash) {
            throw "Cancellation changed the $($spec.kind) document or marked it dirty."
        }
        if (-not (Stop-RhwpProbe $app)) { throw "The $($spec.kind) fixture process did not close cleanly." }
        $app = $null
    }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    if ($app) { try { $null = Stop-RhwpProbe $app } catch {} }
    Write-RhwpEvidence $Evidence $result
    if ($temp -and [IO.Directory]::Exists($temp)) { [IO.Directory]::Delete($temp, $true) }
}
