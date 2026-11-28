[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Run the physical print probe on the disposable Windows desktop.'
}

Add-Type -TypeDefinition @'
using System;
using Accessibility;
using System.Runtime.InteropServices;
using System.Text;
public static class RhwpPrintProbeWindow
{
    private const uint ObjIdClient = 0xFFFFFFFC;
    private const int TakeSelection = 2;
    private const int StateSelected = 2;
    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(IntPtr window, uint objectId, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible accessible);

    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
    public static extern IntPtr SetEditText(IntPtr window, uint message, IntPtr unused, string text);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
    public static extern IntPtr GetEditText(IntPtr window, uint message, IntPtr capacity, StringBuilder text);

    public static string VerifyPrinter(IntPtr window, string name, bool select)
    {
        var iid = typeof(IAccessible).GUID;
        IAccessible printers;
        var result = AccessibleObjectFromWindow(window, ObjIdClient, ref iid, out printers);
        if (result != 0 || printers == null) return "MSAA access failed: " + result.ToString("X8");
        try
        {
            var childCount = printers.accChildCount;
            for (int child = 1; child <= childCount; ++child)
            {
                var candidate = printers.get_accName(child);
                if (!string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase)) continue;
                if (select) printers.accSelect(TakeSelection, child);
                return (Convert.ToInt32(printers.get_accState(child)) & StateSelected) != 0
                    ? "selected" : "verified queue was not selected";
            }
            return "verified queue not available in the native list (" + childCount + " items)";
        }
        catch (COMException error)
        {
            return "MSAA queue check failed: " + error.ErrorCode.ToString("X8");
        }
        finally
        {
            Marshal.ReleaseComObject(printers);
        }
    }
}
'@ -ReferencedAssemblies 'Accessibility.dll'

function Test-Visible($element) {
    return $element -and -not $element.Current.IsOffscreen -and -not $element.Current.BoundingRectangle.IsEmpty
}

function Find-Controls($root, $type) {
    $property = [System.Windows.Automation.AutomationElement]::ControlTypeProperty
    $condition = [System.Windows.Automation.PropertyCondition]::new($property, $type)
    return $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { Test-Visible $_ }
}

function Find-Named($root, $type, [string] $name) {
    $named = Find-Controls $root $type | Where-Object { ($_.Current.Name.Trim().TrimEnd(':').Trim().Replace('&', '')) -eq $name } |
        Select-Object -First 1
    if ($named) { return $named }

    # Hosted Server can expose every real Win32 child as a Pane. Restrict the
    # fallback to known control IDs inside the already identified native dialog.
    $ids = @{ Print = '1'; Cancel = '2'; Pages = '1059'; 'Current Page' = '1058'; Save = '1' }
    if ($root.Current.ClassName -ne '#32770' -or -not $ids.ContainsKey($name)) { return }
    return $root.FindAll([System.Windows.Automation.TreeScope]::Descendants,
        [System.Windows.Automation.Condition]::TrueCondition) | Where-Object {
        $_.Current.AutomationId -eq $ids[$name] -and
            ($_.Current.Name.Trim().TrimEnd(':').Trim().Replace('&', '')) -eq $name -and (Test-Visible $_)
    } | Select-Object -First 1
}

function Wait-Value([string] $description, [scriptblock] $probe, [int] $seconds = 12) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    do {
        try {
            $value = & $probe
            if ($value) { return $value }
        }
        catch [System.Windows.Automation.ElementNotAvailableException] {}
        Start-Sleep -Milliseconds 120
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out checking $description."
}

function Get-ForegroundElement {
    $handle = [RhwpAcceptanceInput]::GetForegroundWindow()
    if ($handle -ne [IntPtr]::Zero) {
        return [System.Windows.Automation.AutomationElement]::FromHandle($handle)
    }
}

function Test-OwnedDialog($window) {
    if (-not $window -or -not $app -or $window.Current.ProcessId -ne $app.Id) { return $false }
    $handle = [IntPtr]$window.Current.NativeWindowHandle
    if ($handle -eq [IntPtr]::Zero -or $handle -eq $editorHandle) { return $false }
    return [RhwpPrintProbeWindow]::GetWindow($handle, 4) -eq $editorHandle -or
        [RhwpPrintProbeWindow]::GetAncestor($handle, 3) -eq $editorHandle
}

function Get-PrintDialog {
    $window = Get-ForegroundElement
    if ((Test-OwnedDialog $window) -and $window.Current.Name -match '^Print(?:ing)?$') {
        $cancel = Find-Named $window ([System.Windows.Automation.ControlType]::Button) 'Cancel'
        $print = Find-Named $window ([System.Windows.Automation.ControlType]::Button) 'Print'
        if ($cancel -and $print) { return $window }
    }
}

function Read-PrintWindowDiagnostic {
    $window = Get-ForegroundElement
    if (-not $window) { return }
    $handle = [IntPtr]$window.Current.NativeWindowHandle
    $ownerTarget = 0L
    if ($editorHandle) { $ownerTarget = $editorHandle.ToInt64() }
    $info = [ordered]@{
        className = $window.Current.ClassName
        process = $window.Current.ProcessId
        matchesEditorProcess = ($app -and $window.Current.ProcessId -eq $app.Id)
        foregroundHandle = $handle.ToInt64()
        editorHandle = $ownerTarget
        ownerHandle = [RhwpPrintProbeWindow]::GetWindow($handle, 4).ToInt64()
        rootOwner = [RhwpPrintProbeWindow]::GetAncestor($handle, 3).ToInt64()
        ownedByEditor = Test-OwnedDialog $window
    }
    if ($info.matchesEditorProcess) {
        $info.name = $window.Current.Name
        $info.controls = @($window.FindAll([System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.Condition]::TrueCondition) | Select-Object -First 75 | ForEach-Object {
            [PSCustomObject]@{ name = $_.Current.Name; id = $_.Current.AutomationId; type = $_.Current.ControlType.ProgrammaticName; className = $_.Current.ClassName; hwnd = $_.Current.NativeWindowHandle }
        })
    }
    if ($app -and $editorHandle) {
        $editor = [System.Windows.Automation.AutomationElement]::FromHandle($editorHandle)
        $info.documentStatus = (Find-RhwpId $editor 'DocumentStatus').Current.Name
    }
    return $info
}

function Click-Expected($control, [int] $processId) {
    if (-not (Test-Visible $control) -or -not $control.Current.IsEnabled -or $control.Current.ProcessId -ne $processId) {
        throw 'The expected clickable control is unavailable.'
    }
    $bounds = $control.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($bounds.Left + $bounds.Width / 2), [int]($bounds.Top + $bounds.Height / 2), $processId)
}

function Is-EditControl($control) {
    return $control -and ($control.Current.ControlType -eq [System.Windows.Automation.ControlType]::Edit -or
        $control.Current.ClassName -eq 'Edit')
}

function Set-ExactValue($control, [string] $value) {
    $pattern = $null
    if (-not (Is-EditControl $control) -or -not $control.Current.IsEnabled) { throw 'A verified Edit input is unavailable.' }
    if ($control.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$pattern)) {
        $pattern.SetValue($value)
        if ($pattern.Current.Value -cne $value) { throw 'The dialog did not retain the exact requested value.' }
        return
    }
    $handle = [IntPtr]$control.Current.NativeWindowHandle
    if ($handle -eq [IntPtr]::Zero) { throw 'The native Edit peer has no verified HWND.' }
    $null = [RhwpPrintProbeWindow]::SetEditText($handle, 0x000C, [IntPtr]::Zero, $value)
    $text = [Text.StringBuilder]::new(1024)
    $null = [RhwpPrintProbeWindow]::GetEditText($handle, 0x000D, [IntPtr]1024, $text)
    if ($text.ToString() -cne $value) { throw 'The native dialog did not retain the exact requested value.' }
}

function Get-PrintSaveDialog {
    $window = Get-ForegroundElement
    if (-not $window -or $window.Current.Name -ne 'Save Print Output As') { return }
    if ($window.Current.ProcessId -ne $app.Id) {
        $process = Get-Process -Id $window.Current.ProcessId -ErrorAction SilentlyContinue
        if (-not $process -or $process.ProcessName -notin @('splwow64', 'spoolsv', 'PrintIsolationHost', 'PrintDialog', 'PrintFilterPipelineSvc') -or
            (Split-Path -Parent $process.Path) -notin @("$env:WINDIR\System32", "$env:WINDIR\SysWOW64", $env:WINDIR)) { return }
        $signature = Get-AuthenticodeSignature -LiteralPath $process.Path
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'Microsoft') { return }
    }
    $filename = Find-RhwpId $window '1001'
    $save = Find-Named $window ([System.Windows.Automation.ControlType]::Button) 'Save'
    if ((Is-EditControl $filename) -and $save) {
        return $window
    }
}

$app = $null
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$document = (Resolve-Path -LiteralPath $Fixture).Path
$result = [ordered] @{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    applicationSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    fixtureSha256 = (Get-FileHash -LiteralPath $document -Algorithm SHA256).Hash.ToLowerInvariant()
    ctrlP = $false
    fileMenu = $false
    menuCancelLeftDocumentClean = $false
    virtualOutput = 'unavailable'
}

try {
    $queue = $null
    try {
        $result.spooler = (Get-Service -Name Spooler).Status.ToString()
        if ($result.spooler -eq 'Running') {
            $queue = Get-CimInstance -ClassName Win32_Printer -Filter "Name = 'Microsoft Print to PDF'" |
                Where-Object { $_.DriverName -eq 'Microsoft Print To PDF' -and $_.Local -and -not $_.Network -and
                    $_.PortName -in @('PORTPROMPT:', 'FILE:') } | Select-Object -First 1
        }
    }
    catch { $result.spoolerQueryError = $_.Exception.Message }
    if ($queue) { $result.virtualQueue = @{ name = $queue.Name; driver = $queue.DriverName; port = $queue.PortName } }

    $app = Start-RhwpProbe $exe $document
    $window = Wait-RhwpState $app 'the two-page print fixture first paint' {
        param($w)
        $status = Find-RhwpId $w 'DocumentStatus'
        $page = Find-RhwpId $w 'PagePosition'
        $app.MainWindowTitle.Contains([IO.Path]::GetFileName($document)) -and $status -and
            [string]::IsNullOrEmpty($status.Current.Name) -and $page -and $page.Current.Name -match '/\s*2'
    } 35
    $editorHandle = $app.MainWindowHandle
    $cleanTitle = $app.MainWindowTitle
    $buttonType = [System.Windows.Automation.ControlType]::Button
    $radioType = [System.Windows.Automation.ControlType]::RadioButton
    $editType = [System.Windows.Automation.ControlType]::Edit
    Set-RhwpForeground $app
    Send-RhwpKeys $app @(0x11, 0x50)
    $dialog = Wait-Value 'Ctrl+P opens the owned Windows Print property sheet with a page range' { Get-PrintDialog }
    $result.ctrlP = $true
    $result.initialDialog = Read-PrintWindowDiagnostic
    $result.dialogClass = $dialog.Current.ClassName
    $result.nativeCurrentPage = [bool](Find-Named $dialog $radioType 'Current Page')
    Click-Expected (Find-Named $dialog $buttonType 'Cancel') $app.Id
    $null = Wait-Value 'the keyboard-opened print dialog closed' {
        [RhwpAcceptanceInput]::GetForegroundWindow() -eq $editorHandle
    }

    Click-Expected (Find-RhwpId $window 'FileMenu') $app.Id
    $command = Wait-Value 'File > Print is visible and enabled' {
        $item = Find-RhwpId $window 'PrintDocumentMenu'
        if ((Test-Visible $item) -and $item.Current.IsEnabled) { $item }
    }
    Click-Expected $command $app.Id
    $dialog = Wait-Value 'File > Print opens the owned Windows print property sheet' { Get-PrintDialog }
    $result.fileMenu = $true

    if (-not $queue -or -not (Find-Named $dialog $radioType 'Pages')) {
        if ($queue) { $result.virtualOutput = 'page range control unavailable' }
        Click-Expected (Find-Named $dialog $buttonType 'Cancel') $app.Id
    }
    else {
        $printer = Find-Named $dialog ([System.Windows.Automation.ControlType]::ListItem) $queue.Name
        $selected = $null
        $printerList = $null
        if ($printer -and $printer.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$selected)) {
            $selected.Select()
            if (-not $selected.Current.IsSelected) { throw 'The virtual queue was not positively selected.' }
            $result.printerSelection = 'UI Automation selected the exact virtual queue'
        }
        else {
            $printerList = $dialog.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                [System.Windows.Automation.Condition]::TrueCondition) | Where-Object {
                $_.Current.ClassName -eq 'SysListView32' -and $_.Current.AutomationId -eq '1' -and
                    $_.Current.ProcessId -eq $app.Id -and $_.Current.NativeWindowHandle -ne 0 -and (Test-Visible $_)
            } | Select-Object -First 1
            if ($printerList) {
                $result.printerSelection = [RhwpPrintProbeWindow]::VerifyPrinter(
                    [IntPtr]$printerList.Current.NativeWindowHandle, $queue.Name, $true)
                if ($result.printerSelection -ne 'selected') { $printerList = $null }
            }
        }
        if (-not $selected -and -not $printerList) {
            $result.virtualOutput = 'exact virtual queue selection unavailable'
            Click-Expected (Find-Named $dialog $buttonType 'Cancel') $app.Id
        }
        else {
            $pages = Find-Named $dialog $radioType 'Pages'
            Click-Expected $pages $app.Id
            $pageRange = Wait-Value 'the enabled page range field' {
                $field = Find-RhwpId $dialog '1152'
                if ((Is-EditControl $field) -and $field.Current.IsEnabled) { return $field }
                $radioBounds = $pages.Current.BoundingRectangle
                return Find-Controls $dialog $editType | Where-Object {
                    $_.Current.IsEnabled -and $_.Current.BoundingRectangle.Left -ge $radioBounds.Left -and
                        [Math]::Abs($_.Current.BoundingRectangle.Top - $radioBounds.Top) -le 14
                } | Select-Object -First 1
            }
            Set-ExactValue $pageRange '2'
            if (($selected -and -not $selected.Current.IsSelected) -or
                ($printerList -and [RhwpPrintProbeWindow]::VerifyPrinter(
                    [IntPtr]$printerList.Current.NativeWindowHandle, $queue.Name, $false) -ne 'selected')) {
                throw 'The virtual queue selection changed before submission.'
            }
            $print = Find-Named $dialog $buttonType 'Print'
            if ([RhwpAcceptanceInput]::GetForegroundWindow() -ne [IntPtr]$dialog.Current.NativeWindowHandle) {
                throw 'The previously checked print dialog is no longer in the foreground.'
            }
            Click-Expected $print $app.Id
            $save = Wait-Value 'the output prompt for the exact virtual printer' { Get-PrintSaveDialog } 35
            $outputDir = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Evidence))
            $null = [IO.Directory]::CreateDirectory($outputDir)
            $output = Join-Path $outputDir ('printed-page-2-' + [Guid]::NewGuid().ToString('N') + '.pdf')
            Set-ExactValue (Find-RhwpId $save '1001') $output
            Click-Expected (Find-Named $save $buttonType 'Save') $save.Current.ProcessId
            $null = Wait-RhwpState $app 'the native printer submission completed' {
                param($w)
                $status = Find-RhwpId $w 'DocumentStatus'
                $status -and $status.Current.Name -eq '인쇄 작업을 프린터로 보냈습니다.'
            } 45
            $file = Wait-Value 'the virtual printer produced a complete PDF' {
                if (Test-Path -LiteralPath $output) {
                    $bytes = [IO.File]::ReadAllBytes($output)
                    $content = [Text.Encoding]::GetEncoding(28591).GetString($bytes)
                    if ($content.StartsWith('%PDF-') -and $content.TrimEnd().EndsWith('%%EOF')) { return Get-Item -LiteralPath $output }
                }
            } 20
            $content = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($file.FullName))
            $pageCount = [Regex]::Matches($content, '/Type\s*/Page(?!s)\b').Count
            $result.virtualOutput = 'PDF produced'
            $result.virtualPdf = @{ file = $file.Name; bytes = $file.Length; pageCount = $pageCount;
                sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
            if ($pageCount -ne 1) { throw 'The one-page print range did not produce one PDF page dictionary.' }
        }
    }

    $null = Wait-Value 'the dialog closed and editor returned to the foreground' {
        [RhwpAcceptanceInput]::GetForegroundWindow() -eq $editorHandle
    }
    $app.Refresh()
    $result.menuCancelLeftDocumentClean = $app.MainWindowTitle -ceq $cleanTitle -and
        (Get-FileHash -LiteralPath $document -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $result.fixtureSha256
    if (-not $result.menuCancelLeftDocumentClean) { throw 'Printing or canceling changed the document.' }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    try { $result.foregroundDiagnostic = Read-PrintWindowDiagnostic }
    catch { $result.diagnosticError = $_.Exception.Message }
    throw
}
finally {
    try {
        if ($app -and -not $app.HasExited -and $editorHandle) {
            $dialog = Get-PrintDialog
            if ($dialog) { Click-Expected (Find-Named $dialog ([System.Windows.Automation.ControlType]::Button) 'Cancel') $app.Id }
        }
        $result.cleanExit = Stop-RhwpProbe $app
    }
    finally { Write-RhwpEvidence $Evidence $result }
}
