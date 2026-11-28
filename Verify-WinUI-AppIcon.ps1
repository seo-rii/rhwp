[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class RhwpIconProbe
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern IntPtr LoadLibraryExW(string file, IntPtr reserved, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    public static extern IntPtr FindResourceW(IntPtr module, IntPtr resourceName, IntPtr resourceType);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    public static extern IntPtr LoadResource(IntPtr module, IntPtr resource);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    public static extern IntPtr LockResource(IntPtr resource);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    public static extern uint SizeofResource(IntPtr module, IntPtr resource);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    public static extern bool FreeLibrary(IntPtr module);

    [DllImport("user32.dll", ExactSpelling = true)]
    public static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp,
        uint flags, uint timeout, out IntPtr result);
}
'@

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$module = [RhwpIconProbe]::LoadLibraryExW($exe, [IntPtr]::Zero, 0x22)
if ($module -eq [IntPtr]::Zero) { throw 'Could not inspect the executable Win32 resource module.' }
try {
    $group = [RhwpIconProbe]::FindResourceW($module, [IntPtr]32512, [IntPtr]14)
    if ($group -eq [IntPtr]::Zero) { throw 'The executable lacks the expected RT_GROUP_ICON.' }
    $size = [RhwpIconProbe]::SizeofResource($module, $group)
    $data = [RhwpIconProbe]::LockResource([RhwpIconProbe]::LoadResource($module, $group))
    if ($data -eq [IntPtr]::Zero -or $size -lt 6) { throw 'Could not read the executable icon group.' }
    $count = [Runtime.InteropServices.Marshal]::ReadInt16($data, 4)
    if ($count -ne 7 -or $size -ne 6 + 14 * $count) { throw 'The executable icon group has a different frame count.' }
    $frameSizes = @(for ($i = 0; $i -lt $count; $i++) {
        $width = [Runtime.InteropServices.Marshal]::ReadByte($data, 6 + 14 * $i)
        $height = [Runtime.InteropServices.Marshal]::ReadByte($data, 7 + 14 * $i)
        if ($width -ne $height) { throw 'An icon frame is not square.' }
        if ($width -eq 0) { 256 } else { $width }
    })
    if ((($frameSizes | Sort-Object) -join ',') -ne '16,24,32,48,64,128,256') {
        throw 'The executable icon no longer contains the seven known rhwp frame sizes.'
    }
}
finally { [void][RhwpIconProbe]::FreeLibrary($module) }

$app = Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) -PassThru
try {
    $icon = [IntPtr]::Zero
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while ([DateTime]::UtcNow -lt $deadline) {
        $app.Refresh()
        if ($app.HasExited) { throw "Rhwp.WinUI exited while checking its window icon with status $($app.ExitCode)." }
        if ($app.MainWindowHandle -ne [IntPtr]::Zero) {
            # WM_GETICON / ICON_BIG retrieves the icon the app assigned to the HWND.
            [void][RhwpIconProbe]::SendMessageTimeoutW($app.MainWindowHandle, 0x7F, [IntPtr]1,
                [IntPtr]::Zero, 2, 1500, [ref]$icon)
            if ($icon -ne [IntPtr]::Zero) { break }
        }
        Start-Sleep -Milliseconds 200
    }
    if ($icon -eq [IntPtr]::Zero) { throw 'The running WinUI HWND does not expose its app icon.' }

    $windowIcon = [System.Drawing.Icon]::FromHandle($icon)
    $shellIcon = [System.Drawing.Icon]::ExtractAssociatedIcon($exe)
    try {
        $windowBitmap = $windowIcon.ToBitmap()
        $shellBitmap = $shellIcon.ToBitmap()
        try {
            if ($windowBitmap.Width -ne $shellBitmap.Width -or $windowBitmap.Height -ne $shellBitmap.Height) {
                throw 'The associated executable and running window icons have different raster sizes.'
            }
            for ($y = 0; $y -lt $windowBitmap.Height; $y++) {
                for ($x = 0; $x -lt $windowBitmap.Width; $x++) {
                    if ($windowBitmap.GetPixel($x, $y).ToArgb() -ne $shellBitmap.GetPixel($x, $y).ToArgb()) {
                        throw 'The icon on the running window differs from the executable icon.'
                    }
                }
            }
            [ordered]@{
                status = 'passed'
                executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
                exeIconGroupId = 32512
                exeIconFrameSizes = $frameSizes
                runningWindowIconWidth = $windowBitmap.Width
                windowAndShellIconPixelsMatch = $true
            } | ConvertTo-Json | Set-Content -LiteralPath $Evidence -Encoding utf8
        }
        finally { $windowBitmap.Dispose(); $shellBitmap.Dispose() }
    }
    finally { $windowIcon.Dispose(); $shellIcon.Dispose() }
}
finally {
    if (-not $app.HasExited) {
        [void]$app.CloseMainWindow()
        if (-not $app.WaitForExit(5000)) { $app.Kill() }
    }
    $app.Dispose()
}
