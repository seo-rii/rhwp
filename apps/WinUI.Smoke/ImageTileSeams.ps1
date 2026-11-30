Add-Type -AssemblyName System.Drawing,System.Windows.Forms
if (-not ('RhwpImageTilePixels' -as [type])) {
    Add-Type -ReferencedAssemblies System.dll,System.Core.dll,System.Drawing.dll -TypeDefinition @'
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

public static class RhwpImageTilePixels {
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
    public sealed class Sample {
        public int X, Y, Width, Height, InteriorPixels, WrongPixels, WhitePixels;
        public string Sha256, Capture;
        public bool Solid { get { return Width >= 450 && Height >= 80 && InteriorPixels > 30000 && WrongPixels == 0; } }
    }
    public static Sample Read(Rectangle window, string capture) {
        var result = new Sample { Capture = capture };
        using (var frame = new Bitmap(window.Width, window.Height, PixelFormat.Format32bppArgb)) {
            using (var graphics = Graphics.FromImage(frame))
                graphics.CopyFromScreen(window.X, window.Y, 0, 0, frame.Size);
            var data = frame.LockBits(new Rectangle(Point.Empty, frame.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            byte[] pixels;
            try {
                pixels = new byte[data.Stride * frame.Height];
                Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            } finally { frame.UnlockBits(data); }
            int left = frame.Width, top = frame.Height, right = -1, bottom = -1;
            for (int y = 0; y < frame.Height; y++) for (int x = 0; x < frame.Width; x++) {
                int offset = (y * frame.Width + x) * 4;
                if (!Same(pixels, offset)) continue;
                left = Math.Min(left, x); right = Math.Max(right, x);
                top = Math.Min(top, y); bottom = Math.Max(bottom, y);
            }
            if (right < left || bottom < top) return result;
            result.X = window.X + left; result.Y = window.Y + top;
            result.Width = right - left + 1; result.Height = bottom - top + 1;
            for (int y = top + 5; y <= bottom - 5; y++) for (int x = left + 5; x <= right - 5; x++) {
                int offset = (y * frame.Width + x) * 4;
                result.InteriorPixels++;
                if (!Same(pixels, offset)) result.WrongPixels++;
                if (pixels[offset] > 235 && pixels[offset + 1] > 235 && pixels[offset + 2] > 235) result.WhitePixels++;
            }
            using (var crop = frame.Clone(new Rectangle(left, top, result.Width, result.Height), PixelFormat.Format32bppArgb)) {
                crop.Save(capture, ImageFormat.Png);
                using (var bytes = System.IO.File.OpenRead(capture)) using (var sha = SHA256.Create())
                    result.Sha256 = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            }
        }
        return result;
    }
    private static bool Same(byte[] pixels, int at) {
        return Math.Abs(pixels[at] - 35) <= 3 && Math.Abs(pixels[at + 1] - 70) <= 3 && Math.Abs(pixels[at + 2] - 225) <= 3;
    }
}
'@
}

function Test-ImageTileSeams($editor, [string]$executable, [string]$smoke, [string]$evidencePath) {
    $fixture=Join-Path ([IO.Path]::GetTempPath()) ('rhwp-image-tile-'+[guid]::NewGuid().ToString('N')+'.hwpx')
    $captureStem=[IO.Path]::ChangeExtension($evidencePath,$null)
    $proof=[ordered]@{status='failed';samples=@();fixture=[IO.Path]::GetFileName($fixture)}
    $report.imageTileSeams=$proof
    $dpi=[RhwpImageTilePixels]::SetThreadDpiAwarenessContext([IntPtr](-4))
    $activation=$null
    try {
        if ($dpi -eq [IntPtr]::Zero) { throw 'Physical image capture coordinates are unavailable.' }
        $output=& $smoke '--image-tile-seam-fixture' $fixture
        if ($LASTEXITCODE -ne 0 -or ![IO.File]::Exists($fixture)) { throw 'The native image fixture was not created.' }
        $model=($output | Select-Object -Last 1) | ConvertFrom-Json
        $proof.fixtureSha256=(Get-FileHash -LiteralPath $fixture).Hash
        $proof.nativeFixture=$model
        $activation=Start-Process -FilePath $executable -ArgumentList ('"'+$fixture+'"') -PassThru
        $window=Wait-RhwpState $editor 'synthetic picture document activated' {param($w) $w.Current.Name.Contains([IO.Path]::GetFileName($fixture))}
        $handle=[IntPtr]$window.Current.NativeWindowHandle
        $deviceScale=[RhwpImageTilePixels]::GetDpiForWindow($handle)/96.0
        $proof.dpiScale=$deviceScale
        Set-RhwpForeground $editor $handle
        foreach ($percent in @(110.0,137.5,160.0)) {
            Invoke-Control (Wait-Control 'ZoomValue') 'ZoomValue'
            $window=Wait-Control 'StatusZoomInput'
            (Control $window 'StatusZoomInput').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue(
                $percent.ToString([Globalization.CultureInfo]::CurrentCulture))
            Invoke-Control $window 'StatusZoomSubmit'
            $expected=([Math]::Round($percent)).ToString()+'%'
            $null=Wait-RhwpState $editor 'native zoom applied and returned to document' {param($w)
                (Control $w 'ZoomValue').Current.Name -ceq $expected -and !(Control $w 'StatusZoomInput')}
            Send-RhwpKeys $editor @(0x11,0x24)
            foreach ($phase in @('zoomed','scrolled')) {
                if ($phase -eq 'scrolled') {
                    $previous=$proof.samples[-1].pixels
                    [RhwpAcceptanceInput]::Wheel([int]($previous.X+$previous.Width/2),[int]($previous.Y+$previous.Height/2),$editor.Id,-120)
                }
                $path=$captureStem+'-image-'+$percent.ToString([Globalization.CultureInfo]::InvariantCulture)+'-'+$phase+'.png'
                $deadline=[DateTime]::UtcNow.AddSeconds(18)
                do {
                    Assert-RhwpForeground $editor
                    $editor.Refresh()
                    $window=[System.Windows.Automation.AutomationElement]::FromHandle($handle)
                    $box=(Control $window 'DocumentViewport').Current.BoundingRectangle
                    $bounds=[Drawing.Rectangle]::FromLTRB([int]$box.Left,[int]$box.Top,[int]$box.Right,[int]$box.Bottom)
                    $bounds=[Drawing.Rectangle]::Intersect($bounds,[Windows.Forms.SystemInformation]::VirtualScreen)
                    $pixels=[RhwpImageTilePixels]::Read($bounds,$path)
                    Assert-RhwpForeground $editor
                    # A complete-width image is required so an unpainted neighboring tile
                    # cannot make a smaller solid fragment count as a successful capture.
                    $expectedWidth=$model.imageWidthCssPixels*$percent/100*$deviceScale
                    if ($pixels.Solid -and [Math]::Abs($pixels.Width-$expectedWidth) -le 5) { break }
                    Start-Sleep -Milliseconds 100
                } while ([DateTime]::UtcNow -lt $deadline)
                $sample=[ordered]@{percent=$percent;phase=$phase;pixels=$pixels;expectedWidth=$expectedWidth}
                $proof.samples+=@($sample)
                if (!$pixels.Solid -or [Math]::Abs($pixels.Width-$expectedWidth) -gt 5) {
                    throw "Picture tiles at $percent% ($phase) have $($pixels.WrongPixels) wrong interior pixels and $($pixels.WhitePixels) white pixels, width $($pixels.Width)/$expectedWidth."
                }
                if ($phase -eq 'scrolled' -and $pixels.Y -ge $previous.Y) { throw 'The picture capture did not move after physical scrolling.' }
            }
        }
        $proof.status='passed'
        return $proof
    } finally {
        try {
            $editor.Refresh()
            if (!$editor.HasExited -and $editor.MainWindowTitle.Contains([IO.Path]::GetFileName($fixture))) {
                Send-RhwpKeys $editor @(0x11,0x57)
                $null=Wait-RhwpState $editor 'picture verification tab closed' {param($w) !$w.Current.Name.Contains([IO.Path]::GetFileName($fixture))}
            }
        } finally {
            if ($activation) { $activation.Dispose() }
            if ($dpi -ne [IntPtr]::Zero) { [void][RhwpImageTilePixels]::SetThreadDpiAwarenessContext($dpi) }
            Remove-Item -LiteralPath $fixture -ErrorAction SilentlyContinue
        }
    }
}
