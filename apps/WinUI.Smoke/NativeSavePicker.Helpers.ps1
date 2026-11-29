Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Collections.Generic;

public static class RhwpFileExportPicker
{
    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr window, uint command);

    private delegate bool WindowCallback(IntPtr window, IntPtr arg);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr arg);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr dialog, int id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int length);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    public static IntPtr[] Owned(IntPtr editor) {
        var windows=new List<IntPtr>();
        EnumWindows((window, ignored) => {
            if (!IsWindowVisible(window) || window==editor) return true;
            IntPtr owner=GetWindow(window,4);
            for (int n=0; n<16 && owner!=IntPtr.Zero; n++,owner=GetWindow(owner,4)) {
                if (owner==editor) { windows.Add(window); break; }
            }
            return true;
        },IntPtr.Zero);
        return windows.ToArray();
    }
    public static string Describe(IntPtr window) {
        var name=new StringBuilder(128); uint pid;
        GetClassName(window,name,name.Capacity); GetWindowThreadProcessId(window,out pid);
        return String.Format("HWND=0x{0:X}, PID={1}, class={2}, owner=0x{3:X}, enabled={4}",
            window.ToInt64(),pid,name,GetWindow(window,4).ToInt64(),IsWindowEnabled(window));
    }
    public static void CancelOwnedFileDialog(IntPtr editor, uint editorProcess, IntPtr dialog, uint dialogProcess) {
        uint editorPid, dialogPid;
        const uint GW_ENABLEDPOPUP = 6;
        var name = new StringBuilder(128);
        if (GetWindowThreadProcessId(editor,out editorPid) == 0 || editorPid != editorProcess ||
            GetWindowThreadProcessId(dialog,out dialogPid) == 0 || dialogPid != dialogProcess ||
            Array.IndexOf(Owned(editor),dialog) < 0 || GetClassName(dialog,name,name.Capacity) == 0 ||
            name.ToString() != "#32770" || !IsWindowEnabled(dialog) ||
            (GetForegroundWindow() != dialog && (IsWindowEnabled(editor) || GetWindow(editor,GW_ENABLEDPOPUP) != dialog)))
            throw new InvalidOperationException("The confirmed file dialog is no longer active and owned by the editor.");
        // GW_ENABLEDPOPUP also identifies the disabled owner's modal dialog when another application has focus.
        // WM_COMMAND/IDCANCEL goes to this dialog even if the global focus changes after validation.
        const int IDCANCEL = 2;
        if (!PostMessage(dialog,0x0111,new IntPtr(IDCANCEL),GetDlgItem(dialog,IDCANCEL)))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }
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

function Get-NativeSavePicker([IntPtr] $editorWindow) {
    foreach ($handle in [RhwpFileExportPicker]::Owned($editorWindow)) {
        try {
            $dialog=[System.Windows.Automation.AutomationElement]::FromHandle($handle)
            if ($dialog.Current.ClassName -ne '#32770' -or -not (Test-Visible $dialog)) { continue }
            $picker=Find-PickerControls $dialog $handle
            if ($picker) { return $picker }
        } catch [System.Windows.Automation.ElementNotAvailableException] { continue }
    }
}

function Find-PickerControls($dialog,[IntPtr]$handle) {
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
        return @{ Handle = $handle; Dialog = $dialog; FileName = $filename }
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
