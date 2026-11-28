[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $AppPath,

    [Parameter(Mandatory)]
    [string] $Fixture,

    [Parameter(Mandatory)]
    [string] $Evidence,

    [switch] $VerifyFormatting
)

$ErrorActionPreference = 'Stop'
$result = [ordered] @{
    sourceRevision = $env:RHWP_APP_SOURCE
    status = 'in-progress'
    lastCheck = 'interactive Windows desktop'
}
$app = $null

function Find-AutomationId($element, [string] $id) {
    $property = [System.Windows.Automation.AutomationElement]::AutomationIdProperty
    $condition = [System.Windows.Automation.PropertyCondition]::new($property, $id)
    $element.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Wait-AppState($app, [string] $check, [scriptblock] $probe, [int] $timeout = 30) {
    $result.lastCheck = $check
    $deadline = [DateTime]::UtcNow.AddSeconds($timeout)
    while ([DateTime]::UtcNow -lt $deadline) {
        $app.Refresh()
        if ($app.HasExited) { throw "WinUI exited with code $($app.ExitCode) while waiting for $check." }
        if ($app.MainWindowHandle -ne [IntPtr]::Zero) {
            try {
                $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
                if (& $probe $window) { return }
            }
            catch [System.Windows.Automation.ElementNotAvailableException] {
                # Page rendering can replace the native accessibility tree.
            }
        }
        Start-Sleep -Milliseconds 200
    }
    throw "Timed out waiting for $check. Window title: $($app.MainWindowTitle)"
}

function Find-DocumentParagraphs($window) {
    $canvas = Find-AutomationId $window 'DocumentCanvas'
    if ($canvas) {
        $class = [System.Windows.Automation.AutomationElement]::ClassNameProperty
        $condition = [System.Windows.Automation.PropertyCondition]::new($class, 'DocumentParagraph')
        foreach ($paragraph in $canvas.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)) {
            $paragraph.Current.Name
        }
    }
}

function Test-ParagraphToken($window, [string] $token) {
    foreach ($text in (Find-DocumentParagraphs $window)) {
        if ($text.IndexOf($token, [StringComparison]::Ordinal) -ge 0) { return $true }
    }
    return $false
}

function Test-FocusedId($app, [string] $id) {
    $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
    return $focused -and $focused.Current.ProcessId -eq $app.Id -and
        $focused.Current.AutomationId -eq $id -and $focused.Current.HasKeyboardFocus
}

function Send-AppKeys($app, [UInt16[]] $keys) {
    if ([RhwpSmokeKeyboard]::GetForegroundWindow() -ne $app.MainWindowHandle) {
        throw 'The native editor is not foreground. Keyboard input was withheld.'
    }
    [RhwpSmokeKeyboard]::Press($keys)
}

function Send-AppDigits($app, [string] $digits) {
    foreach ($digit in $digits.ToCharArray()) {
        Send-AppKeys $app @([UInt16]$digit)
        Start-Sleep -Milliseconds 90
    }
}

function Start-Editor([string] $path) {
    Start-Process -FilePath $exe -ArgumentList ('"{0}"' -f $path) -WorkingDirectory $workingDirectory -PassThru
}

function Stop-Editor($app) {
    if ($app) {
        if (-not $app.HasExited) {
            $null = $app.CloseMainWindow()
            if (-not $app.WaitForExit(5000)) { $app.Kill() }
        }
        $app.Dispose()
    }
}

function Confirm-RunnerKeyboard() {
    $result.lastCheck = 'same-desktop WinForms keyboard control'
    Add-Type -AssemblyName 'System.Windows.Forms'
    $form = [System.Windows.Forms.Form]::new()
    $box = [System.Windows.Forms.TextBox]::new()
    try {
        $form.Text = 'RHWP keyboard input probe'
        $form.TopMost = $true
        $form.Controls.Add($box)
        $form.Show()
        $form.Activate()
        [void]$box.Focus()
        [System.Windows.Forms.Application]::DoEvents()
        [void][RhwpSmokeKeyboard]::SetForegroundWindow($form.Handle)
        [System.Windows.Forms.Application]::DoEvents()
        if ([RhwpSmokeKeyboard]::GetForegroundWindow() -ne $form.Handle -or -not $box.Focused) {
            throw 'The reference keyboard editor could not get foreground focus.'
        }
        [RhwpSmokeKeyboard]::Press([UInt16[]]@(0x35))
        [RhwpSmokeKeyboard]::Press([UInt16[]]@(0x38))
        $deadline = [DateTime]::UtcNow.AddSeconds(3)
        while ($box.Text -ne '58' -and [DateTime]::UtcNow -lt $deadline) {
            [System.Windows.Forms.Application]::DoEvents()
            Start-Sleep -Milliseconds 40
        }
        $result.runnerKeyboardControl = $box.Text
        if ($box.Text -ne '58') { throw 'The reference TextBox did not receive the physical digit scan codes.' }
    }
    finally {
        $form.Close()
        $form.Dispose()
    }
}

function Test-RangeProtected([string] $status) {
    $koreanProtected = [string][char]0xBCF4 + [char]0xD638
    return $status -match 'protect|read.?only|lock' -or $status.Contains($koreanProtected)
}

function Find-BodyParagraphPoint($window, [string] $token = '') {
    $canvas = Find-AutomationId $window 'DocumentCanvas'
    if (-not $canvas) { return }
    $class = [System.Windows.Automation.AutomationElement]::ClassNameProperty
    $condition = [System.Windows.Automation.PropertyCondition]::new($class, 'DocumentParagraph')
    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    foreach ($candidate in $canvas.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)) {
        $bounds = $candidate.Current.BoundingRectangle
        if ($candidate.Current.IsOffscreen -or $bounds.IsEmpty -or $bounds.Width -lt 4 -or
            $bounds.Height -lt 4 -or -not $candidate.Current.Name -or
            ($token -and -not $candidate.Current.Name.Contains($token))) {
            continue
        }
        $insideCell = $false
        $parent = $walker.GetParent($candidate)
        while ($parent -and $parent.Current.AutomationId -ne 'DocumentCanvas') {
            if ($parent.Current.ClassName -eq 'DocumentCell') {
                $insideCell = $true
                break
            }
            $parent = $walker.GetParent($parent)
        }
        if (-not $insideCell) {
            return [PSCustomObject]@{
                X = [int]($bounds.Left + [Math]::Min(6, $bounds.Width / 3))
                Y = [int]($bounds.Top + [Math]::Min(8, $bounds.Height / 2))
                Left = [int]$bounds.Left
                Right = [int]$bounds.Right
            }
        }
    }
}

function Collect-InputDiagnostic($app, [string] $typed) {
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
    $status = Find-AutomationId $window 'DocumentStatus'
    $inputBox = Find-AutomationId $window 'DirectEditorInput'
    $result.diagnostic = [ordered] @{
        title = $app.MainWindowTitle
        tokenInNativeDocumentUIA = Test-ParagraphToken $window $typed
        documentStatus = if ($status) { $status.Current.Name } else { '' }
        focusedUIAId = if ($focused) { $focused.Current.AutomationId } else { '' }
        focusedUIAProcessId = if ($focused) { $focused.Current.ProcessId } else { 0 }
        foregroundHwnd = [RhwpSmokeKeyboard]::GetForegroundWindow().ToInt64()
        nativeFocusHwnd = [RhwpSmokeKeyboard]::NativeFocus().ToInt64()
        appHwnd = $app.MainWindowHandle.ToInt64()
    }

    $pattern = $null
    if ($inputBox -and $inputBox.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$pattern)) {
        $result.diagnostic.fieldIsReadOnly = $pattern.Current.IsReadOnly
        $result.diagnostic.fieldValue = $pattern.Current.Value
    }

    if ($result.diagnostic.tokenInNativeDocumentUIA -and -not $app.MainWindowTitle.Contains(' * ')) {
        try {
            Send-AppKeys $app @(0x20) # Space can commit an input method's pending text.
            Wait-AppState $app 'commit visible preedit through Space' {
                param($w)
                return $app.MainWindowTitle.Contains(' * ') -and (Test-ParagraphToken $w $typed)
            } 6
            $result.diagnostic.spaceCommittedVisibleToken = $true
        }
        catch { $result.diagnostic.spaceError = $_.Exception.Message }
    }

    if (Test-RangeProtected $result.diagnostic.documentStatus) {
        $point = Find-BodyParagraphPoint $window
        if ($point -and [RhwpSmokeKeyboard]::GetForegroundWindow() -eq $app.MainWindowHandle) {
            try {
                [RhwpSmokeKeyboard]::Click($point.X, $point.Y, $app.Id)
                Wait-AppState $app 'native text focus after body paragraph click' {
                    Test-FocusedId $app 'DirectEditorInput'
                } 5
                $probe = '6370582'
                Send-AppDigits $app $probe
                Wait-AppState $app 'typed digits at clicked visible body paragraph' {
                    param($w)
                    return $app.MainWindowTitle.Contains(' * ') -and (Test-ParagraphToken $w $probe)
                } 8
                $result.diagnostic.bodyParagraphClickTypingWorked = $true
            }
            catch { $result.diagnostic.bodyClickError = $_.Exception.Message }
        }
    }

    if ($pattern -and -not $pattern.Current.IsReadOnly -and -not $result.diagnostic.bodyParagraphClickTypingWorked) {
        try {
            $probe = '8734156'
            $pattern.SetValue($probe)
            Wait-AppState $app 'diagnostic UIA SetValue reached native document' {
                param($w)
                return $app.MainWindowTitle.Contains(' * ') -and (Test-ParagraphToken $w $probe)
            } 8
            $result.diagnostic.uiaSetValueReachedDocument = $true
        }
        catch { $result.diagnostic.uiaSetValueError = $_.Exception.Message }
    }
}

try {
    if ($PSVersionTable.PSEdition -ne 'Desktop' -or -not [Environment]::UserInteractive) {
        throw 'The keyboard smoke requires interactive Windows PowerShell.'
    }
    Add-Type -AssemblyName 'UIAutomationTypes'
    Add-Type -AssemblyName 'UIAutomationClient'
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

public static class RhwpSmokeKeyboard
{
    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] events, int size);

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW", ExactSpelling = true)]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int CaretLeft, CaretTop, CaretRight, CaretBottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    // MouseInput sizes the Win32 INPUT union even for a keyboard-only packet.
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint MouseData, Flags, Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort Key, Scan;
        public uint Flags, Time;
        public UIntPtr ExtraInfo;
    }

    public static void Press(ushort[] chord)
    {
        var events = new Input[chord.Length * 2];
        for (int i = 0; i < chord.Length; i++)
        {
            events[i] = Key(chord[i], 0);
            events[events.Length - i - 1] = Key(chord[i], 2);
        }
        Send(events);
    }

    private static Input Key(ushort key, uint flags)
    {
        uint mapped = MapVirtualKey(key, 4);
        ushort scan = (ushort)(mapped & 0xFF);
        uint extended = (mapped & 0xFF00) == 0xE000 ? 1u : 0u;
        if (scan == 0) throw new InvalidOperationException("No scan code for virtual key " + key);
        return new Input { Type = 1, Data = new InputData { Keyboard = new KeyboardInput { Scan = scan, Flags = flags | 8 | extended } } };
    }

    private static void Send(Input[] events)
    {
        if (SendInput((uint)events.Length, events, Marshal.SizeOf(typeof(Input))) != (uint)events.Length)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SendInput did not deliver the input packets");
    }

    public static IntPtr NativeFocus()
    {
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf(typeof(GuiThreadInfo)) };
        return GetGUIThreadInfo(0, ref info) ? info.Focus : IntPtr.Zero;
    }

    public static void Click(int x, int y, int process)
    {
        MovePointer(x, y, process);
        Send(new[] { MouseButton(2), MouseButton(4) });
    }

    public static void Drag(int left, int right, int y, int process)
    {
        MovePointer(left, y, process);
        Send(new[] { MouseButton(2) });
        try
        {
            for (int step = 1; step <= 6; step++)
            {
                Thread.Sleep(65);
                MovePointer(left + (right - left) * step / 6, y, process);
            }
            Thread.Sleep(150);
        }
        finally { Send(new[] { MouseButton(4) }); }
    }

    public static bool SelectLeft(int length)
    {
        Send(new[] { Key(0x10, 0) });
        try
        {
            Thread.Sleep(75);
            bool held = GetAsyncKeyState(0x10) < 0;
            for (int index = 0; index < length; index++)
            {
                Press(new ushort[] { 0x25 });
                Thread.Sleep(90);
            }
            Thread.Sleep(150);
            return held;
        }
        finally { Send(new[] { Key(0x10, 2) }); }
    }

    private static void MovePointer(int x, int y, int process)
    {
        uint owner;
        GetWindowThreadProcessId(WindowFromPoint(new Point { X = x, Y = y }), out owner);
        if (owner != (uint)process || !SetCursorPos(x, y))
            throw new InvalidOperationException("The candidate rectangle is not hittable in the native editor.");
    }

    private static Input MouseButton(uint flags)
    {
        return new Input { Data = new InputData { Mouse = new MouseInput { Flags = flags } } };
    }
}
'@
    try { Confirm-RunnerKeyboard }
    catch { $result.runnerKeyboardControlError = $_.Exception.Message }

    if ($VerifyFormatting) {
        . (Join-Path $PSScriptRoot 'verify-native-formatting.ps1')
        try { $result.runnerKoreanLayouts = Read-RunnerKoreanLayouts }
        catch { $result.runnerKoreanLayoutsError = $_.Exception.Message }
    }

    $exe = (Resolve-Path -LiteralPath $AppPath).Path
    $workingDirectory = Split-Path -LiteralPath $exe
    $original = (Resolve-Path -LiteralPath $Fixture).Path
    $originalHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $original).Hash
    $scratch = (New-Item -ItemType Directory -Path (Join-Path $env:RUNNER_TEMP 'rhwp-direct-edit-smoke')).FullName
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $env:RUNNER_TEMP 'rhwp-native-launch/bundle'
    $env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER = Join-Path $scratch 'nonexistent-browser-runtime'
    $copy = Join-Path $scratch 'native-direct-edit-smoke.hwpx'
    Copy-Item -LiteralPath $original -Destination $copy
    $name = Split-Path -Leaf $copy
    $typed = '58391276'
    $persisted = '194063'
    $f2 = 0x71
    $control = 0x11

    $app = Start-Editor $copy
    Wait-AppState $app 'fixture page and native text' {
        param($window)
        return $app.MainWindowTitle.Contains($name) -and (Find-DocumentParagraphs $window)
    } 90

    $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    if ((Test-ParagraphToken $window $typed) -or (Test-ParagraphToken $window $persisted)) {
        throw 'A keyboard smoke token is already present in the fixture.'
    }
    [void][RhwpSmokeKeyboard]::SetForegroundWindow($app.MainWindowHandle)
    (Find-AutomationId $window 'DocumentCanvas').SetFocus()
    Wait-AppState $app 'DocumentCanvas focus' { Test-FocusedId $app 'DocumentCanvas' }
    Send-AppKeys $app @($f2)
    Wait-AppState $app 'F2 and DirectEditorInput focus' { Test-FocusedId $app 'DirectEditorInput' }
    $result.focusWithF2 = $true
    Send-AppDigits $app $typed
    Wait-AppState $app 'typed digits in dirty native document' {
        param($window)
        return $app.MainWindowTitle.Contains(' * ') -and (Test-ParagraphToken $window $typed)
    }
    $result.asciiInputInDocumentUIA = $true

    Send-AppKeys $app @($control, 0x5A) # Ctrl+Z
    Wait-AppState $app 'undo removed the complete first token' {
        param($window)
        return (Find-DocumentParagraphs $window) -and -not (Test-ParagraphToken $window $typed)
    }
    $result.undoFromDirectInput = $true
    Wait-AppState $app 'native input focus after undo' { Test-FocusedId $app 'DirectEditorInput' }
    Send-AppDigits $app $persisted
    Wait-AppState $app 'second token before saving' {
        param($window)
        return $app.MainWindowTitle.Contains(' * ') -and (Test-ParagraphToken $window $persisted)
    }
    Send-AppKeys $app @($control, 0x53) # Ctrl+S
    Wait-AppState $app 'clean title and changed test copy after Ctrl+S' {
        return -not $app.MainWindowTitle.Contains(' * ') -and
            (Get-FileHash -Algorithm SHA256 -LiteralPath $copy).Hash -ne $originalHash
    }
    $result.ctrlSSavedCopy = $true

    Stop-Editor $app
    $app = $null
    $app = Start-Editor $copy
    Wait-AppState $app 'saved token in reopened native document' {
        param($window)
        return $app.MainWindowTitle.Contains($name) -and -not $app.MainWindowTitle.Contains(' * ') -and
            (Test-ParagraphToken $window $persisted) -and -not (Test-ParagraphToken $window $typed)
    } 90
    $result.reopenExposedSavedText = $true
    $result.originalFixtureUnchanged = (Get-FileHash -Algorithm SHA256 -LiteralPath $original).Hash -eq $originalHash
    if (-not $result.originalFixtureUnchanged) { throw 'The original fixture changed during the copy-only smoke.' }
    $result.status = 'passed'
    Write-Output 'Windows direct-input smoke passed F2, ASCII keys, undo, Ctrl+S and reopened UI Automation text.'

    if ($VerifyFormatting) {
        try {
            $root = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            $pattern = $null
            if ($root.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern, [ref]$pattern) -and
                $pattern.Current.CanMaximize) {
                $pattern.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
                Start-Sleep -Milliseconds 550
            }
            Wait-NativeRaster $app
            $result.preview = Save-NativeEditorPreview $app (Join-Path (Split-Path -Parent $Evidence) 'native-editor-window.png')
        }
        catch { $result.previewError = $_.Exception.Message }
        try { Confirm-NativeFormatting $app $copy $persisted }
        catch {
            $result.formatting = [ordered]@{ Status = 'failed'; Error = $_.Exception.Message }
            try { $result.formattingFailureUi = Read-FormattingUi $app }
            catch { $result.formattingFailureUiError = $_.Exception.Message }
        }
    }
}
catch {
    $result.status = 'failed'
    $result.error = $_.Exception.Message
    if ($result.lastCheck -eq 'typed digits in dirty native document') {
        $failedCheck = $result.lastCheck
        try { Collect-InputDiagnostic $app $typed }
        catch { $result.diagnosticError = $_.Exception.Message }
        finally { $result.lastCheck = $failedCheck }
    }
    throw
}
finally {
    try { Stop-Editor $app }
    finally {
        $result.koreanIMETested = $false
        $result | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $Evidence -Encoding utf8
    }
}
