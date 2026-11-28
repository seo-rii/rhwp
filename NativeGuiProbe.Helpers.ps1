if ($PSVersionTable.PSEdition -ne 'Desktop' -or -not [Environment]::UserInteractive) {
    throw 'Run this probe in interactive Windows PowerShell.'
}

Add-Type -AssemblyName 'UIAutomationTypes'
Add-Type -AssemblyName 'UIAutomationClient'

# Windows interaction helpers from the successful Native direct-input probe.
# Wheel and input-language lookup use the same process-scoped input path.
if (-not ('RhwpAcceptanceInput' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

public static class RhwpAcceptanceInput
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

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint thread);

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
        uint mapped = key == 0xA5 ? 0xE038u : MapVirtualKey(key, 4);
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

    public static void RightClick(int x, int y, int process)
    {
        MovePointer(x, y, process);
        Send(new[] { MouseButton(0x08), MouseButton(0x10) });
    }

    public static void Drag(int x, int y, int process, int dx, int dy)
    {
        MovePointer(x, y, process);
        Send(new[] { MouseButton(2) });
        try
        {
            Thread.Sleep(100);
            for (int step = 1; step <= 8; step++)
            {
                if (!SetCursorPos(x + dx * step / 8, y + dy * step / 8))
                    throw new InvalidOperationException("Could not move the pointer during the caption drag.");
                Thread.Sleep(30);
            }
        }
        finally { Send(new[] { MouseButton(4) }); }
    }

    public static void Wheel(int x, int y, int process, int delta)
    {
        MovePointer(x, y, process);
        Send(new[] { new Input { Data = new InputData { Mouse = new MouseInput {
            Flags = 0x0800, MouseData = unchecked((uint)delta)
        } } } });
    }

    public static void ControlWheel(int x, int y, int process, int delta)
    {
        Send(new[] { Key(0x11, 0) });
        try
        {
            Thread.Sleep(70);
            Wheel(x, y, process, delta);
            Thread.Sleep(100);
        }
        finally { Send(new[] { Key(0x11, 2) }); }
    }

    public static int ActiveKeyboardLanguage(IntPtr window)
    {
        uint processId;
        uint thread = GetWindowThreadProcessId(window, out processId);
        if (thread == 0) throw new InvalidOperationException("The target HWND has no input thread.");
        return (int)(GetKeyboardLayout(thread).ToInt64() & 0xffff);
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
}

function Find-RhwpId($element, [string] $id) {
    $property = [System.Windows.Automation.AutomationElement]::AutomationIdProperty
    $test = [System.Windows.Automation.PropertyCondition]::new($property, $id)
    return $element.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $test)
}

function Find-RhwpClass($element, [string] $class) {
    $property = [System.Windows.Automation.AutomationElement]::ClassNameProperty
    $test = [System.Windows.Automation.PropertyCondition]::new($property, $class)
    return $element.FindAll([System.Windows.Automation.TreeScope]::Descendants, $test)
}

function Read-RhwpParagraphs($window) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if ($canvas) {
        foreach ($paragraph in Find-RhwpClass $canvas 'DocumentParagraph') {
            $paragraph.Current.Name
        }
    }
}

function Wait-RhwpState($app, [string] $checkDescription, [scriptblock] $probe, [int] $seconds = 30) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        $app.Refresh()
        if ($app.HasExited) { throw "RHWP exited while checking $checkDescription with code $($app.ExitCode)." }
        if ($app.MainWindowHandle -ne [IntPtr]::Zero) {
            try {
                $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
                if (& $probe $window) { return $window }
            }
            catch [System.Windows.Automation.ElementNotAvailableException] {
                # Each committed layout can replace the document AutomationPeer tree.
            }
        }
        Start-Sleep -Milliseconds 150
    }

    $status = ''
    if ($app.MainWindowHandle -ne [IntPtr]::Zero) {
        try {
            $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            $control = Find-RhwpId $window 'DocumentStatus'
            if ($control) { $status = $control.Current.Name }
        }
        catch [System.Windows.Automation.ElementNotAvailableException] {}
    }
    throw "Timed out checking $checkDescription. Title [$($app.MainWindowTitle)] Status [$status]."
}

function Start-RhwpProbe([string] $exe, [string] $document = '') {
    $launch = @{
        FilePath = $exe
        WorkingDirectory = Split-Path -LiteralPath $exe
        PassThru = $true
    }
    if ($document) { $launch.ArgumentList = ('"{0}"' -f $document) }
    Start-Process @launch
}

function Set-RhwpForeground($app) {
    for ($attempt = 0; $attempt -lt 12; $attempt++) {
        if ([RhwpAcceptanceInput]::GetForegroundWindow() -eq $app.MainWindowHandle) { return }
        [void][RhwpAcceptanceInput]::SetForegroundWindow($app.MainWindowHandle)
        Start-Sleep -Milliseconds 120
    }
    Assert-RhwpForeground $app
}

function Assert-RhwpForeground($app) {
    $app.Refresh()
    if ($app.HasExited -or $app.MainWindowHandle -eq [IntPtr]::Zero -or
        [RhwpAcceptanceInput]::GetForegroundWindow() -ne $app.MainWindowHandle) {
        throw 'RHWP does not own the foreground window. Input was withheld.'
    }
}

function Test-RhwpFocus($app, [string] $id) {
    $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
    return $focused -and $focused.Current.ProcessId -eq $app.Id -and
        $focused.Current.AutomationId -eq $id -and $focused.Current.HasKeyboardFocus
}

function Send-RhwpKeys($app, [UInt16[]] $keys) {
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Press($keys)
}

function Send-RhwpDigits($app, [string] $digits) {
    foreach ($digit in $digits.ToCharArray()) {
        Send-RhwpKeys $app @([UInt16]$digit)
        Start-Sleep -Milliseconds 90
    }
}

function Stop-RhwpProbe($app) {
    if (-not $app) { return $true }
    try {
        $app.Refresh()
        if ($app.HasExited) { return $true }

        [void]$app.CloseMainWindow()
        $deadline = [DateTime]::UtcNow.AddSeconds(7)
        # Match the current Korean button and the prior EXE used for timing.
        $discardNames = @('저장 안함', '폐기')
        while ([DateTime]::UtcNow -lt $deadline) {
            $app.Refresh()
            if ($app.HasExited) { return $true }
            if ($app.MainWindowHandle -ne [IntPtr]::Zero) {
                try {
                    $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
                    $name = [System.Windows.Automation.AutomationElement]::NameProperty
                    foreach ($discardName in $discardNames) {
                        $test = [System.Windows.Automation.PropertyCondition]::new($name, $discardName)
                        $button = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $test)
                        $invoke = $null
                        if ($button -and $button.Current.ProcessId -eq $app.Id -and
                            $button.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button -and
                            $button.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$invoke)) {
                            $invoke.Invoke()
                            break
                        }
                    }
                }
                catch [System.Windows.Automation.ElementNotAvailableException] {}
            }
            Start-Sleep -Milliseconds 150
        }

        # Kill only the process created by this probe. Failure to close cleanly
        # is recorded so a runner will not mistake a recovery prompt for success.
        if (-not $app.HasExited) {
            $app.Kill()
            $null = $app.WaitForExit(5000)
        }
        return $false
    }
    finally {
        $app.Dispose()
    }
}

function Write-RhwpEvidence([string] $path, $record) {
    $fullPath = [IO.Path]::GetFullPath($path)
    $directory = [IO.Path]::GetDirectoryName($fullPath)
    $null = [IO.Directory]::CreateDirectory($directory)
    [IO.File]::WriteAllText($fullPath, ($record | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
}
