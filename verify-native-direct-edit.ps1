[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $AppPath,

    [Parameter(Mandatory)]
    [string] $Fixture,

    [Parameter(Mandatory)]
    [string] $Evidence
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

public static class RhwpSmokeKeyboard
{
    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] events, int size);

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
        if (SendInput((uint)events.Length, events, Marshal.SizeOf(typeof(Input))) != (uint)events.Length)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SendInput did not deliver the keyboard chord");
    }

    private static Input Key(ushort key, uint flags)
    {
        return new Input { Type = 1, Data = new InputData { Keyboard = new KeyboardInput { Key = key, Flags = flags } } };
    }
}
'@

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
}
catch {
    $result.status = 'failed'
    $result.error = $_.Exception.Message
    throw
}
finally {
    try { Stop-Editor $app }
    finally {
        $result.koreanIMETested = $false
        $result | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $Evidence -Encoding utf8
    }
}
