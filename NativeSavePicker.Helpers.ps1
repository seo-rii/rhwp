Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class RhwpFileExportPicker
{
    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
    public static extern IntPtr GetEditText(IntPtr window, uint message, IntPtr capacity, StringBuilder text);
}
'@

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

function Get-OwnedForeground([IntPtr] $editorWindow) {
    $handle = [RhwpAcceptanceInput]::GetForegroundWindow()
    if ($handle -eq [IntPtr]::Zero -or $handle -eq $editorWindow) { return }

    # GW_OWNER restricts input to the dialog opened by the exact editor window.
    $owner = [RhwpFileExportPicker]::GetWindow($handle, 4)
    for ($depth = 0; $depth -lt 8 -and $owner -ne [IntPtr]::Zero -and $owner -ne $editorWindow; $depth++) {
        $owner = [RhwpFileExportPicker]::GetWindow($owner, 4)
    }
    if ($owner -eq $editorWindow) {
        return @{ Handle = $handle; Dialog = [System.Windows.Automation.AutomationElement]::FromHandle($handle) }
    }
}

function Get-NativeSavePicker([IntPtr] $editorWindow) {
    $owned = Get-OwnedForeground $editorWindow
    if (-not $owned) { return }
    $dialog = $owned.Dialog
    if ($dialog.Current.ClassName -ne '#32770' -or -not (Test-Visible $dialog)) { return }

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
        return @{ Handle = $owned.Handle; Dialog = $dialog; FileName = $filename }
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
                    $null = [RhwpFileExportPicker]::GetEditText($handle, 0x000D, [IntPtr]$text.Capacity, $text)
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

