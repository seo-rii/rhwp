[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

public static class RhwpAutomationBoundsWindow
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr window);

    public static void Move(IntPtr window, int x, int y)
    {
        if (!SetWindowPos(window, IntPtr.Zero, x, y, 0, 0, 0x0015))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
'@

function Convert-Rectangle($bounds) {
    return [PSCustomObject]@{
        x = $bounds.Left; y = $bounds.Top; width = $bounds.Width; height = $bounds.Height
        right = $bounds.Right; bottom = $bounds.Bottom
    }
}

function Read-Geometry($window) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    $caret = Find-RhwpId $window 'DirectEditorInput'
    if ($canvas -and $caret) {
        foreach ($paragraph in Find-RhwpClass $canvas 'DocumentParagraph') {
            if ($paragraph.Current.Name -ceq '731') {
                return [PSCustomObject]@{
                    paragraph = Convert-Rectangle $paragraph.Current.BoundingRectangle
                    caret = Convert-Rectangle $caret.Current.BoundingRectangle
                    window = Convert-Rectangle $window.Current.BoundingRectangle
                }
            }
        }
    }
}

function Assert-CaretAligned($geometry, [double] $scale) {
    if ($geometry.paragraph.width -lt 10 -or $geometry.paragraph.height -lt 8 -or
        [Math]::Abs($geometry.paragraph.right - $geometry.caret.x) -gt 8 * $scale -or
        [Math]::Abs($geometry.paragraph.y - $geometry.caret.y) -gt 8 * $scale) {
        throw 'The physical automation paragraph bounds did not align with the actual editor caret.'
    }
}

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$app = $null
$result = [ordered]@{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
}
try {
    $app = Start-RhwpProbe $exe
    $null = Wait-RhwpState $app 'a blank document receives WinUI typing focus' { Test-RhwpFocus $app 'DirectEditorInput' } 40
    Set-RhwpForeground $app
    Send-RhwpDigits $app '731'
    $window = Wait-RhwpState $app 'the committed probe paragraph has native UIA and input rectangles' {
        param($w)
        $g = Read-Geometry $w
        return $g -and $g.paragraph.width -gt 0 -and $g.caret.height -gt 0
    } 12
    $result.beforeMove = Read-Geometry $window
    $result.dpi = [RhwpAutomationBoundsWindow]::GetDpiForWindow($app.MainWindowHandle)
    if ($result.dpi -eq 0) { throw 'Could not get the editor window DPI.' }
    Assert-CaretAligned $result.beforeMove ($result.dpi / 96.0)

    $before = $result.beforeMove
    Assert-RhwpForeground $app
    [RhwpAutomationBoundsWindow]::Move($app.MainWindowHandle, [int]($before.window.x + 34), [int]($before.window.y + 27))
    $window = Wait-RhwpState $app 'the same exact native paragraph follows the moved window' {
        param($w)
        $g = Read-Geometry $w
        return $g -and [Math]::Abs($g.window.x - $before.window.x) -ge 20 -and
            [Math]::Abs($g.window.y - $before.window.y) -ge 15
    } 12
    $result.afterMove = Read-Geometry $window
    $after = $result.afterMove
    Assert-CaretAligned $after ($result.dpi / 96.0)
    $result.deltas = [ordered]@{
        windowX = $after.window.x - $before.window.x
        windowY = $after.window.y - $before.window.y
        paragraphX = $after.paragraph.x - $before.paragraph.x
        paragraphY = $after.paragraph.y - $before.paragraph.y
        caretX = $after.caret.x - $before.caret.x
        caretY = $after.caret.y - $before.caret.y
    }
    foreach ($axis in @('X', 'Y')) {
        $expected = $result.deltas["window$axis"]
        if ([Math]::Abs($result.deltas["paragraph$axis"] - $expected) -gt 3 -or
            [Math]::Abs($result.deltas["caret$axis"] - $expected) -gt 3) {
            throw 'WinUI document bounds did not travel once with the moved window.'
        }
    }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    try {
        if ($app) {
            $result.closed = Stop-RhwpProbe $app
            if (-not $result.closed -and $result.status -eq 'passed') {
                $result.status = 'failed'
                throw 'The scratch editor window did not close cleanly.'
            }
        }
    }
    finally { Write-RhwpEvidence $Evidence $result }
}
