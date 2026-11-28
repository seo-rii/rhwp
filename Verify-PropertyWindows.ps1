[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $PageFixture,
    [Parameter(Mandatory)][string] $TableFixture,
    [Parameter(Mandatory)][string] $Evidence,
    [switch] $VerifyPersistence,
    [switch] $VerifyTitleBar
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

function Invoke-PageSetupShortcut($process, $editor) {
    $null = Wait-ProbeValue $process 'the Page menu is available for its native F7 shortcut' {
        Test-Command (Find-RhwpId $editor 'PageMenu') $process.Id
    }
    Set-RhwpForeground $process
    Send-RhwpKeys $process @(0x76)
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

function Verify-PropertyTitleDrag($process, $dialog, [string] $title) {
    $before = $dialog.element.Current.BoundingRectangle
    $dx = 65
    $dy = 30
    [RhwpAcceptanceInput]::Drag([int]($before.Left + $before.Width * 0.55), [int]($before.Top + 18), $process.Id, $dx, $dy)
    $after = Wait-ProbeValue $process "the $title window follows its title bar drag" {
        $bounds = $dialog.element.Current.BoundingRectangle
        if ([Math]::Abs($bounds.Left - $before.Left - $dx) -le 5 -and
            [Math]::Abs($bounds.Top - $before.Top - $dy) -le 5) { $bounds }
    }
    return [ordered]@{
        deltaX = $after.Left - $before.Left
        deltaY = $after.Top - $before.Top
        sameOwner = [RhwpPropertyProbeWindow]::Owner($dialog.handle).ToInt64()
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

        if ($VerifyTitleBar -and $attempt -eq 1) {
            $drag = Verify-PropertyTitleDrag $process $dialog $title
            if ($drag.sameOwner -ne $editorHandle.ToInt64()) { throw 'The property window lost its owner.' }
            $proof[-1] | Add-Member -NotePropertyName titleBarDrag -NotePropertyValue $drag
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

function Wait-FixtureEditor($process, [string] $copy) {
    Wait-RhwpState $process 'fixture first paint and document UIA text' {
        param($w)
        $process.MainWindowTitle.Contains([IO.Path]::GetFileName($copy)) -and
            (Find-RhwpId $w 'PagePosition').Current.Name -match '^1\s*/' -and @(Read-RhwpParagraphs $w).Count -gt 0
    }
}

function Open-EditableProperty($process, $editor, [IntPtr] $editorHandle, [string] $kind) {
    if ($kind -eq 'page') {
        Invoke-PageSetupShortcut $process $editor
        return Wait-ProbeValue $process 'owned editable page setup' {
            Find-PropertyWindow $process $editorHandle '쪽 설정' @('PaperOrientation', 'PaperWidth', 'PaperHeight', 'MarginLeft', 'PropertyApply', 'PropertyClose')
        }
    }
    Invoke-TableCommand $process $editor 'ContextResizeTableObject'
    return Wait-ProbeValue $process 'owned editable table size' {
        Find-PropertyWindow $process $editorHandle '표 크기' @('TableObjectWidth', 'TableObjectHeight', 'PropertyApply', 'PropertyClose')
    }
}

function Find-PropertyNumberEdit($window, [string] $id) {
    $box = Find-RhwpId $window $id
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
    return $box.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Read-PropertyNumber($window, [string] $id) {
    $box = Find-RhwpId $window $id
    $range = $null
    if ($box.TryGetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern, [ref]$range)) {
        return $range.Current.Value
    }
    $edit = Find-PropertyNumberEdit $window $id
    $number = $edit.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
    return [double]::Parse($number, [Globalization.CultureInfo]::CurrentCulture)
}

function Read-Orientation($window) {
    $orientation = Find-RhwpId $window 'PaperOrientation'
    $items = $orientation.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
    if ($items.Count -eq 1) { return $items[0].Current.Name }
}

function Focus-PropertyField($process, $dialog, $field) {
    if (-not $field -or -not $field.Current.IsEnabled -or $field.Current.ProcessId -ne $process.Id) {
        throw 'The expected field is not editable on the owned property window.'
    }
    $null = Wait-ProbeValue $process 'the owned property window is in the foreground' {
        [RhwpAcceptanceInput]::GetForegroundWindow() -eq $dialog.handle
    }
    $field.SetFocus()
    $null = Wait-ProbeValue $process 'the requested native property field has keyboard focus' {
        $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
        $focused -and [System.Windows.Automation.Automation]::Compare($focused, $field) -and
            [RhwpAcceptanceInput]::GetForegroundWindow() -eq $dialog.handle
    }
}

function Send-PropertyKeys($dialog, [UInt16[]] $keys) {
    if ([RhwpAcceptanceInput]::GetForegroundWindow() -ne $dialog.handle) {
        throw 'The owned property HWND lost the foreground before input.'
    }
    [RhwpAcceptanceInput]::Press($keys)
    Start-Sleep -Milliseconds 90
}

function Enter-PropertyMillimeters($process, $dialog, [string] $id, [int] $millimeters) {
    Focus-PropertyField $process $dialog (Find-PropertyNumberEdit $dialog.element $id)
    Send-PropertyKeys $dialog @(0x11, 0x41)
    foreach ($digit in ([string]$millimeters).ToCharArray()) { Send-PropertyKeys $dialog @([UInt16]$digit) }
    Send-PropertyKeys $dialog @(0x09)
    $null = Wait-ProbeValue $process "$id accepted $millimeters millimeters" {
        [Math]::Abs((Read-PropertyNumber $dialog.element $id) - $millimeters) -lt 0.011
    }
}

function Read-PropertyPackage([string] $file, [string] $kind) {
    $zip = [IO.Compression.ZipFile]::OpenRead($file)
    try {
        $entry = $zip.GetEntry('Contents/section0.xml')
        if (-not $entry) { throw 'The saved package is missing section0.xml.' }
        $stream = $entry.Open()
        try {
            $xml = [System.Xml.XmlDocument]::new()
            $xml.XmlResolver = $null
            $xml.PreserveWhitespace = $true
            $xml.Load($stream)
        }
        finally { $stream.Dispose() }
        if ($kind -eq 'page') {
            $page = $xml.SelectSingleNode("//*[local-name()='pagePr']")
            $margin = $page.SelectSingleNode("./*[local-name()='margin']")
            return [PSCustomObject]@{
                orientation = $page.GetAttribute('landscape')
                width = [int]$page.GetAttribute('width')
                height = [int]$page.GetAttribute('height')
                left = [int]$margin.GetAttribute('left')
                right = [int]$margin.GetAttribute('right')
                bodyText = ($xml.SelectNodes("//*[local-name()='t']") | ForEach-Object { $_.InnerText }) -join ''
            }
        }
        $table = $xml.SelectSingleNode("//*[local-name()='tbl']")
        $size = $table.SelectSingleNode("./*[local-name()='sz']")
        return [PSCustomObject]@{
            width = [int]$size.GetAttribute('width')
            height = [int]$size.GetAttribute('height')
            rows = [int]$table.GetAttribute('rowCnt')
            columns = [int]$table.GetAttribute('colCnt')
            cells = @($table.SelectNodes(".//*[local-name()='t']") | ForEach-Object { $_.InnerText })
        }
    }
    finally { $zip.Dispose() }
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
        $editor = Wait-FixtureEditor $app $copy
        $editorHandle = $app.MainWindowHandle
        $cleanTitle = $app.MainWindowTitle
        if ($spec.kind -eq 'page') {
            $result.properties += @(Verify-CancelAndReopen $app $editorHandle '쪽 설정' @('PaperOrientation', 'PaperWidth', 'MarginLeft') {
                Invoke-PageSetupShortcut $app $editor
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

    if ($VerifyPersistence) {
        Add-Type -AssemblyName System.IO.Compression
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $result.persistence = [ordered]@{}
        foreach ($kind in @('page', 'table')) {
            $copy = Join-Path $temp ($kind + '.hwpx')
            $before = Read-PropertyPackage $copy $kind
            $app = Start-RhwpProbe $exe $copy
            $editor = Wait-FixtureEditor $app $copy
            $editorHandle = $app.MainWindowHandle
            $dialog = Open-EditableProperty $app $editor $editorHandle $kind
            $propertyProof = [ordered]@{
                original = $before
                handle = $dialog.handle.ToInt64()
                ownerHandle = $editorHandle.ToInt64()
                saved = $null
                reopened = $false
            }
            $result.persistence[$kind] = $propertyProof
            if ($kind -eq 'page') {
                if ($before.orientation -cne 'WIDELY' -or (Read-Orientation $dialog.element) -cne '세로') {
                    throw 'The original page fixture does not present the expected portrait orientation.'
                }
                Focus-PropertyField $app $dialog (Find-RhwpId $dialog.element 'PaperOrientation')
                Send-PropertyKeys $dialog @(0x20)
                Send-PropertyKeys $dialog @(0x23)
                Send-PropertyKeys $dialog @(0x0D)
                $null = Wait-ProbeValue $app 'the properties window shows landscape paper' {
                    (Read-Orientation $dialog.element) -ceq '가로' -and
                        (Read-PropertyNumber $dialog.element 'PaperWidth') -gt (Read-PropertyNumber $dialog.element 'PaperHeight')
                }
                Enter-PropertyMillimeters $app $dialog 'MarginLeft' 23
            }
            else {
                $widthMm = [int][Math]::Floor($before.width * 25.4 / 7200.0) - 5
                if ($widthMm -le 0) { throw 'The fixture table is too small for the width reduction.' }
                Enter-PropertyMillimeters $app $dialog 'TableObjectWidth' $widthMm
            }
            Invoke-EditorCommand $app $dialog.element 'PropertyApply'
            $editor = Wait-RhwpState $app 'Apply destroys the owned HWND and commits a dirty document' {
                param($w)
                -not [RhwpPropertyProbeWindow]::IsWindow($dialog.handle) -and $app.MainWindowHandle -eq $editorHandle -and
                    $app.MainWindowTitle.Contains(' * ') -and (Find-RhwpId $w 'SaveDocument').Current.IsEnabled
            } 18
            Invoke-EditorCommand $app $editor 'SaveDocument'
            $null = Wait-RhwpState $app 'the owned-window edit is saved in the scratch HWPX' {
                -not $app.MainWindowTitle.Contains(' * ') -and
                    (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash.ToLowerInvariant() -cne $result.fixtures[$kind]
            } 18
            $saved = Read-PropertyPackage $copy $kind
            $propertyProof.saved = $saved
            if ($kind -eq 'page') {
                if ($saved.orientation -cne 'NARROWLY' -or $saved.left -ne 6520 -or $saved.right -ne $before.right -or
                    $saved.width -ne $before.width -or $saved.height -ne $before.height -or $saved.bodyText -cne $before.bodyText) {
                    throw 'Saved HWPX did not preserve the expected page orientation, 23 mm margin, and original paper and text.'
                }
            }
            elseif ($saved.width -ne [Math]::Round($widthMm * 7200.0 / 25.4, [MidpointRounding]::AwayFromZero) -or
                $saved.height -ne $before.height -or $saved.rows -ne $before.rows -or $saved.columns -ne $before.columns -or
                ($saved.cells -join "`n") -cne ($before.cells -join "`n")) {
                throw 'Saved HWPX did not preserve the expected table width and original height, grid, and cell text.'
            }
            if (-not (Stop-RhwpProbe $app)) { throw "The saved $kind fixture did not close cleanly." }
            $app = $null
            $app = Start-RhwpProbe $exe $copy
            $editor = Wait-FixtureEditor $app $copy
            $dialog = Open-EditableProperty $app $editor $app.MainWindowHandle $kind
            if ($kind -eq 'page') {
                if ((Read-Orientation $dialog.element) -cne '가로' -or
                    [Math]::Abs((Read-PropertyNumber $dialog.element 'MarginLeft') - 23) -ge 0.011) {
                    throw 'Reopened page properties do not report the saved orientation and margin.'
                }
            }
            elseif ([Math]::Abs((Read-PropertyNumber $dialog.element 'TableObjectWidth') - $widthMm) -ge 0.011) {
                throw 'Reopened table size does not report the saved width.'
            }
            Invoke-EditorCommand $app $dialog.element 'PropertyClose'
            $null = Wait-ProbeValue $app 'the reopened owned property window closed' {
                -not [RhwpPropertyProbeWindow]::IsWindow($dialog.handle)
            }
            $propertyProof.reopened = $true
            if (-not (Stop-RhwpProbe $app)) { throw "The reopened $kind fixture did not close cleanly." }
            $app = $null
        }
        foreach ($spec in @(@{ fixture = $PageFixture; kind = 'page' }, @{ fixture = $TableFixture; kind = 'table' })) {
            $hash = (Get-FileHash -LiteralPath $spec.fixture -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($hash -cne $result.fixtures[$spec.kind]) { throw "The original $($spec.kind) fixture changed." }
        }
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
