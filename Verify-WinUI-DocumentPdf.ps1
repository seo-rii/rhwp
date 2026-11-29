[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence,
    [ValidateRange(0, 2147483647)][int] $ExpectedPageCount = 0,
    [string] $ExpectedNativeSha256
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')

Add-Type -AssemblyName System.Runtime.WindowsRuntime
Add-Type -AssemblyName System.Windows.Forms
$storageFileType = [Windows.Storage.StorageFile, Windows.Storage, ContentType = WindowsRuntime]
$pdfDocumentType = [Windows.Data.Pdf.PdfDocument, Windows.Data.Pdf, ContentType = WindowsRuntime]
$asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.IsGenericMethodDefinition -and
        $_.GetParameters().Count -eq 1 -and
        $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
} | Select-Object -First 1
if (-not $asTask) { throw 'Windows Runtime task bridging is unavailable.' }

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class RhwpDocumentPdfPicker
{
    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
    public static extern IntPtr GetEditText(IntPtr window, uint message, IntPtr capacity, StringBuilder text);
}
'@

function Receive-WindowsOperation($operation, [Type] $type) {
    $task = $asTask.MakeGenericMethod($type).Invoke($null, @($operation))
    if (-not $task.Wait(15000)) { throw "Windows timed out returning $($type.Name)." }
    return $task.Result
}

function Test-Visible($element) {
    return $element -and -not $element.Current.IsOffscreen -and -not $element.Current.BoundingRectangle.IsEmpty
}

function Click-Control($element, [int] $processId) {
    if (-not (Test-Visible $element) -or -not $element.Current.IsEnabled -or
        $element.Current.ProcessId -ne $processId -or
        -not [RhwpAcceptanceInput]::IsForegroundProcess($processId)) {
        throw 'The expected foreground control is unavailable.'
    }
    $box = $element.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($box.Left + $box.Width / 2), [int]($box.Top + $box.Height / 2), $processId)
}

function Find-PageNavigation($window) {
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, '다음 쪽')
    return $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { (Test-Visible $_) -and $_.Current.IsEnabled -and
            $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::MenuItem } | Select-Object -First 1
}

function Get-PdfSavePicker([IntPtr] $editorWindow) {
    $handle = [RhwpAcceptanceInput]::GetForegroundWindow()
    if ($handle -eq [IntPtr]::Zero -or $handle -eq $editorWindow) { return }
    $dialog = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
    if ($dialog.Current.ClassName -ne '#32770' -or -not (Test-Visible $dialog)) { return }

    # GW_OWNER restricts input to the file picker opened by the exact editor window.
    $owner = [RhwpDocumentPdfPicker]::GetWindow($handle, 4)
    for ($depth = 0; $depth -lt 8 -and $owner -ne [IntPtr]::Zero -and $owner -ne $editorWindow; $depth++) {
        $owner = [RhwpDocumentPdfPicker]::GetWindow($owner, 4)
    }
    if ($owner -ne $editorWindow) { return }

    $condition = [System.Windows.Automation.OrCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Edit),
        [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::ClassNameProperty, 'Edit'))
    $filename = $dialog.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { (Test-Visible $_) -and $_.Current.IsEnabled -and
            ($_.Current.AutomationId -in @('1001', '1148') -or
                $_.Current.Name.Trim().TrimEnd(':').Replace('&', '').Trim() -in @('File name', '파일 이름')) } |
        Select-Object -First 1
    $save = Find-RhwpId $dialog '1'
    if (-not (Test-Visible $save) -or $save.Current.Name.Replace('&', '') -notin @('Save', '저장')) {
        $button = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Button)
        $save = $dialog.FindAll([System.Windows.Automation.TreeScope]::Descendants, $button) |
            Where-Object { (Test-Visible $_) -and $_.Current.Name.Replace('&', '') -in @('Save', '저장') } |
            Select-Object -First 1
    }
    if ($filename -and $save -and $save.Current.IsEnabled) {
        return @{ Handle = $handle; Dialog = $dialog; FileName = $filename; Save = $save }
    }
}

function Submit-PickerFileName($currentPicker, [string] $path) {
    $field = $currentPicker.FileName
    $handle = [IntPtr]$field.Current.NativeWindowHandle
    $pickerProcess = $currentPicker.Dialog.Current.ProcessId
    Click-Control $field $pickerProcess
    $priorClipboard = [System.Windows.Forms.Clipboard]::GetDataObject()
    try {
        [System.Windows.Forms.Clipboard]::SetText($path)
        $deadline = [DateTime]::UtcNow.AddSeconds(8)
        $pasted = $false
        do {
            $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
            $nativeFocus = [RhwpAcceptanceInput]::NativeFocus()
            if ([RhwpAcceptanceInput]::GetForegroundWindow() -ne $currentPicker.Handle) {
                throw 'The save picker lost foreground focus.'
            }
            if ($field.Equals($focused) -or ($handle -ne [IntPtr]::Zero -and $handle -eq $nativeFocus)) {
                if (-not $pasted) {
                    # Native key input updates the shell filename model as well as the Edit text.
                    [RhwpAcceptanceInput]::Press([UInt16[]]@(0x11, 0x41))
                    [RhwpAcceptanceInput]::Press([UInt16[]]@(0x11, 0x56))
                    $pasted = $true
                }
                if ($handle -ne [IntPtr]::Zero) {
                    $text = [Text.StringBuilder]::new($path.Length + 32)
                    $null = [RhwpDocumentPdfPicker]::GetEditText($handle, 0x000D, [IntPtr]$text.Capacity, $text)
                    $readBack = $text.ToString()
                }
                else {
                    $readBack = $field.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
                }
                if ($readBack -ceq $path) {
                    [RhwpAcceptanceInput]::Press([UInt16[]]@(0x0D))
                    return $readBack
                }
            }
            Start-Sleep -Milliseconds 100
        } while ([DateTime]::UtcNow -lt $deadline)
        throw 'The save picker filename field did not receive the typed destination.'
    }
    finally {
        if ($priorClipboard) { [System.Windows.Forms.Clipboard]::SetDataObject($priorClipboard, $true) }
        else { [System.Windows.Forms.Clipboard]::Clear() }
    }
}

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$document = (Resolve-Path -LiteralPath $Fixture).Path
$evidencePath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Evidence)
$directory = [IO.Path]::GetDirectoryName($evidencePath)
$null = [IO.Directory]::CreateDirectory($directory)
$pdfPath = Join-Path $directory ([IO.Path]::GetFileNameWithoutExtension($evidencePath) + '.pdf')
if ($pdfPath -ieq $evidencePath -or (Test-Path -LiteralPath $pdfPath)) {
    throw 'Use a new evidence path with a separate PDF destination.'
}
$app = $null
$result = [ordered]@{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    fixtureSha256 = (Get-FileHash -LiteralPath $document -Algorithm SHA256).Hash.ToLowerInvariant()
    cleanExit = $false
}

try {
    $app = Start-RhwpProbe $exe $document
    $window = Wait-RhwpState $app 'the multipage fixture to finish opening' {
        param($w)
        $status = Find-RhwpId $w 'DocumentStatus'
        $page = Find-RhwpId $w 'PagePosition'
        $app.MainWindowTitle.Contains([IO.Path]::GetFileName($document)) -and $status -and
            [string]::IsNullOrEmpty($status.Current.Name) -and $page -and
            $page.Current.Name -match '^1\s*/\s*[0-9]+쪽$'
    } 35
    $cleanTitle = $app.MainWindowTitle
    $editorWindow = $app.MainWindowHandle
    $pageCount = [int]([regex]::Match((Find-RhwpId $window 'PagePosition').Current.Name, '/\s*([0-9]+)').Groups[1].Value)
    if ($pageCount -lt 2 -or ($ExpectedPageCount -gt 0 -and $ExpectedPageCount -ne $pageCount)) {
        throw "The fixture opened with an unexpected page count: $pageCount."
    }
    $result.editorPages = $pageCount
    $native = $app.Modules | Where-Object { $_.ModuleName -ieq 'rhwp_native_ffi.dll' } | Select-Object -First 1
    if (-not $native) { throw 'The running app has no loaded Native DLL.' }
    $result.nativeSha256 = (Get-FileHash -LiteralPath $native.FileName -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($ExpectedNativeSha256 -and $result.nativeSha256 -ine $ExpectedNativeSha256) {
        throw 'The running app used a different Native DLL.'
    }

    Set-RhwpForeground $app
    Click-Control (Find-RhwpId $window 'ViewMenu') $app.Id
    $window = Wait-RhwpState $app 'the next-page menu item' { param($w) Find-PageNavigation $w } 10
    Click-Control (Find-PageNavigation $window) $app.Id
    $window = Wait-RhwpState $app 'page 2 selected before export' {
        param($w)
        (Find-RhwpId $w 'PagePosition').Current.Name -ceq "2 / ${pageCount}쪽"
    } 15
    $result.activePageAtExport = 2

    Click-Control (Find-RhwpId $window 'FileMenu') $app.Id
    $window = Wait-RhwpState $app 'the Export submenu of File' {
        param($w) Test-Visible (Find-RhwpId $w 'FileExportMenu')
    } 10
    $group = Find-RhwpId $window 'FileExportMenu'
    $expand = $null
    if ($group.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$expand)) {
        $expand.Expand()
    } else { Click-Control $group $app.Id }
    $window = Wait-RhwpState $app 'the whole-document PDF File menu command' {
        param($w)
        $item = Find-RhwpId $w 'ExportDocumentPdf'
        (Test-Visible $item) -and $item.Current.IsEnabled -and $item.Current.Name -ceq '문서 전체 PDF…'
    } 10
    Click-Control (Find-RhwpId $window 'ExportDocumentPdf') $app.Id

    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    $picker = $null
    do {
        try { $picker = Get-PdfSavePicker $editorWindow }
        catch [System.Windows.Automation.ElementNotAvailableException] {}
        if (-not $picker) { Start-Sleep -Milliseconds 150 }
    } while (-not $picker -and [DateTime]::UtcNow -lt $deadline)
    if (-not $picker) { throw 'The editor did not open an identifiable native PDF save picker.' }
    $result.savePicker = $picker.Dialog.Current.Name
    $result.pickerFileName = Submit-PickerFileName $picker $pdfPath

    $expectedSaveStatus = "PDF를 저장했습니다. $([IO.Path]::GetFileName($pdfPath))"
    $null = Wait-RhwpState $app 'the published PDF and save confirmation' {
        param($w)
        $status = Find-RhwpId $w 'DocumentStatus'
        if (-not $status) { return $false }
        $message = $status.Current.Name
        if ($message.StartsWith('PDF를 저장했습니다.') -and $message -cne $expectedSaveStatus) {
            throw "The picker confirmed a different filename. Editor status [$message]."
        }
        if ($message.StartsWith('PDF 작업을 완료할 수 없습니다.')) { throw $message }
        $message -ceq $expectedSaveStatus -and (Test-Path -LiteralPath $pdfPath -PathType Leaf)
    } 45
    $file = Receive-WindowsOperation ($storageFileType::GetFileFromPathAsync($pdfPath)) $storageFileType
    $pdf = Receive-WindowsOperation ($pdfDocumentType::LoadFromFileAsync($file)) $pdfDocumentType
    $result.pdfPages = [int]$pdf.PageCount
    if ($result.pdfPages -ne $pageCount) {
        throw "Windows parsed $($result.pdfPages) PDF pages for a $pageCount-page document."
    }
    $result.pdfFile = [IO.Path]::GetFileName($pdfPath)
    $result.pdfSha256 = (Get-FileHash -LiteralPath $pdfPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($app.MainWindowTitle -cne $cleanTitle -or
        (Get-FileHash -LiteralPath $document -Algorithm SHA256).Hash -ine $result.fixtureSha256) {
        throw 'PDF export changed the source document or its editor title.'
    }
    if (-not $app.CloseMainWindow() -or -not $app.WaitForExit(15000) -or $app.ExitCode -ne 0) {
        throw 'The editor did not exit normally after export.'
    }
    $result.cleanExit = $true
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    try {
        if ($app) {
            if ($result.cleanExit) { $app.Dispose() }
            else { $result.cleanupClosed = Stop-RhwpProbe $app }
        }
    }
    finally { Write-RhwpEvidence $evidencePath $result }
}
