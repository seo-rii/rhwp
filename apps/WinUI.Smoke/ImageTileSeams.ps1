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

function Test-ImageTileScrollFrame($before, $pixels, $viewport, [double]$scrollPercent) {
    if ($scrollPercent -le $before.verticalScrollPercent -or $viewport.Height -ne $before.viewportHeight) { return $false }
    $oldTop = $before.pixels.Y - $before.viewportTop
    $top = $pixels.Y - $viewport.Top
    $oldBottom = $oldTop + $before.pixels.Height
    $bottom = $top + $pixels.Height
    # A clipped top stays on the viewport edge as the visible bottom moves up.
    return ($oldTop -gt 0 -and $top -lt $oldTop) -or ($bottom -lt $viewport.Height -and $bottom -lt $oldBottom)
}

function Test-ImageTileSeams($editor, [string]$executable, [string]$smoke, [string]$evidencePath) {
    $fixture=Join-Path ([IO.Path]::GetTempPath()) ('rhwp-image-tile-'+[guid]::NewGuid().ToString('N')+'.hwpx')
    $captureStem=[IO.Path]::ChangeExtension($evidencePath,$null)
    $proof=[ordered]@{status='failed';samples=@();fixture=[IO.Path]::GetFileName($fixture)}
    $report.imageTileSeams=$proof
    $dpi=[RhwpImageTilePixels]::SetThreadDpiAwarenessContext([IntPtr](-4))
    $activation=$null
    $pixelsPassed=$false
    $fixtureClosed=$false
    $originalTitle=$null
    $originalTabs=@()
    $originalText=$null
    function Image-SeamTabs($window) {
        $strip=Find-RhwpId $window 'DocumentTabs'
        if ($strip) {
            $query=[System.Windows.Automation.PropertyCondition]::new(
                [System.Windows.Automation.AutomationElement]::AutomationIdProperty,'DocumentTab')
            foreach ($tab in $strip.FindAll([System.Windows.Automation.TreeScope]::Descendants,$query)) { $tab }
        }
    }
    function Image-SeamCloseButton($tab) {
        $button=Find-RhwpId $tab 'CloseButton'
        if (!$button) {
            $button=$tab.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
                [System.Windows.Automation.PropertyCondition]::new(
                    [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                    [System.Windows.Automation.ControlType]::Button))
        }
        $button
    }
    try {
        if ($dpi -eq [IntPtr]::Zero) { throw 'Physical image capture coordinates are unavailable.' }
        $output=& $smoke '--image-tile-seam-fixture' $fixture
        if ($LASTEXITCODE -ne 0 -or ![IO.File]::Exists($fixture)) { throw 'The native image fixture was not created.' }
        $model=($output | Select-Object -Last 1) | ConvertFrom-Json
        $proof.fixtureSha256=(Get-FileHash -LiteralPath $fixture).Hash
        $proof.nativeFixture=$model
        # The color probe has just undone its blank paragraph. Wait for that
        # command to settle before recording the document restored by tab close.
        $original=Wait-RhwpState $editor 'companion document ready before picture verification' {param($w)
            $save=Control $w 'SaveDocument'
            $save -and $save.Current.IsEnabled
        }
        $originalTitle=$original.Current.Name
        $originalTabs=@(Image-SeamTabs $original | ForEach-Object { $_.Current.Name })
        $originalText=ConvertTo-Json -Compress -InputObject @(Read-RhwpParagraphs $original)
        if ($originalTabs.Count -eq 0) { throw 'The companion document tab is unavailable before picture verification.' }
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
            $window=Wait-RhwpState $editor 'vertically scrollable picture viewport' {param($w)
                $view=Control $w 'DocumentViewport'
                $pattern=$null
                $view -and $view.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern,[ref]$pattern) -and
                    $pattern.Current.VerticallyScrollable
            }
            $scroll=(Control $window 'DocumentViewport').GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
            $scroll.SetScrollPercent(-1,0)
            $previous=$null
            $expectedWidth=$model.imageWidthCssPixels*$percent/100*$deviceScale
            foreach ($phase in @('zoomed','scrolled')) {
                if ($phase -eq 'scrolled') {
                    $picture=$previous.pixels
                    [RhwpAcceptanceInput]::Wheel([int]($picture.X+$picture.Width/2),[int]($picture.Y+$picture.Height/2),$editor.Id,-120)
                }
                $path=$captureStem+'-image-'+$percent.ToString([Globalization.CultureInfo]::InvariantCulture)+'-'+$phase+'.png'
                $timer=[Diagnostics.Stopwatch]::StartNew()
                $lastFrame=$null
                $settled=$false
                do {
                    Assert-RhwpForeground $editor
                    $editor.Refresh()
                    $window=[System.Windows.Automation.AutomationElement]::FromHandle($handle)
                    $view=Control $window 'DocumentViewport'
                    $scroll=$view.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
                    $box=$view.Current.BoundingRectangle
                    $bounds=[Drawing.Rectangle]::FromLTRB([int]$box.Left,[int]$box.Top,[int]$box.Right,[int]$box.Bottom)
                    $bounds=[Drawing.Rectangle]::Intersect($bounds,[Windows.Forms.SystemInformation]::VirtualScreen)
                    $pixels=[RhwpImageTilePixels]::Read($bounds,$path)
                    $vertical=$scroll.Current.VerticalScrollPercent
                    Assert-RhwpForeground $editor
                    # A complete-width image is required so an unpainted neighboring tile
                    # cannot make a smaller solid fragment count as a successful capture.
                    $complete=$pixels.Solid -and $pixels.WhitePixels -eq 0 -and [Math]::Abs($pixels.Width-$expectedWidth) -le 5
                    $positionReady=if ($phase -eq 'zoomed') { $vertical -ge 0 -and $vertical -le 0.01 }
                                   else { Test-ImageTileScrollFrame $previous $pixels $bounds $vertical }
                    if ($complete -and $positionReady) {
                        if ($lastFrame -and $lastFrame.Sha256 -ceq $pixels.Sha256 -and $lastFrame.X -eq $pixels.X -and
                            $lastFrame.Y -eq $pixels.Y -and [Math]::Abs($lastVertical-$vertical) -le 0.01) {
                            if ($timer.ElapsedMilliseconds-$stableSince -ge 200) { $settled=$true; break }
                        } else {
                            $lastFrame=$pixels
                            $lastVertical=$vertical
                            $stableSince=$timer.ElapsedMilliseconds
                        }
                    } else { $lastFrame=$null }
                    Start-Sleep -Milliseconds 100
                } while ($timer.Elapsed.TotalSeconds -lt 18)
                $sample=[ordered]@{percent=$percent;phase=$phase;pixels=$pixels;expectedWidth=$expectedWidth
                    verticalScrollPercent=$vertical;viewportTop=$bounds.Top;viewportHeight=$bounds.Height;settled=$settled}
                $proof.samples+=@($sample)
                if (!$complete) {
                    throw "Picture tiles at $percent% ($phase) have $($pixels.WrongPixels) wrong interior pixels and $($pixels.WhitePixels) white pixels, width $($pixels.Width)/$expectedWidth."
                }
                if (!$settled) {
                    throw "Picture at $percent% ($phase) did not settle at the expected scroll position (vertical $vertical%, visible Y $($pixels.Y) to $($pixels.Y+$pixels.Height))."
                }
                $previous=$sample
            }
            if ($percent -eq 110) {
                $proof.editorChrome=[ordered]@{}
                Test-RhwpChromeMotion $editor $window $pixels $captureStem $proof.editorChrome
            }
        }
        $pixelsPassed=$true
        return $proof
    } finally {
        try {
            $editor.Refresh()
            $name=[IO.Path]::GetFileName($fixture)
            $cleanup=[ordered]@{status='started';command='DocumentTab CloseButton InvokePattern';fixture=$name}
            $proof.cleanup=$cleanup
            if (!$editor.HasExited) {
                $window=[System.Windows.Automation.AutomationElement]::FromHandle($editor.MainWindowHandle)
                $fixtureTabs=@(Image-SeamTabs $window | Where-Object { $_.Current.Name -eq $name -or $_.Current.Name -eq ($name+' *') })
                if ($fixtureTabs.Count) {
                    if ($fixtureTabs.Count -ne 1) { throw 'More than one picture fixture tab is present.' }
                    $window=Wait-RhwpState $editor 'unmodified picture fixture tab and its enabled close command' {param($w)
                        $cleanup.observedTitle=$w.Current.Name
                        if ($w.Current.Name -cne ($name+' — RHWP')) { return $false }
                        $tabs=@(Image-SeamTabs $w)
                        $cleanup.observedTabNames=@($tabs | ForEach-Object { $_.Current.Name })
                        if ($tabs.Count -ne $originalTabs.Count+1) { return $false }
                        $tab=@($tabs | Where-Object { $_.Current.Name -ceq $name })
                        if ($tab.Count -ne 1) { return $false }
                        $button=Image-SeamCloseButton $tab[0]
                        if ($button) { $cleanup.closeAutomationId=$button.Current.AutomationId; $cleanup.closeControlType=$button.Current.ControlType.ProgrammaticName }
                        $button -and $button.Current.IsEnabled -and $button.Current.BoundingRectangle.Width -gt 0
                    }
                    $tab=@(Image-SeamTabs $window | Where-Object { $_.Current.Name -ceq $name })[0]
                    $close=Image-SeamCloseButton $tab
                    $cleanup.beforeTitle=$window.Current.Name
                    $cleanup.beforeTabNames=@(Image-SeamTabs $window | ForEach-Object { $_.Current.Name })
                    if ((Get-FileHash -LiteralPath $fixture).Hash -cne $proof.fixtureSha256) {
                        throw 'The picture fixture changed during the display-only verification.'
                    }
                    # The tab close command is scoped to this clean fixture. Its
                    # native handler settles the editor and disposes its worker.
                    $close.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                    $restored=Wait-RhwpState $editor 'picture tab removed and intact companion document restored' {param($w)
                        if ($w.Current.Name -cne $originalTitle) { return $false }
                        $names=@(Image-SeamTabs $w | ForEach-Object { $_.Current.Name })
                        if ($names.Count -ne $originalTabs.Count -or
                            (ConvertTo-Json -Compress -InputObject $names) -cne
                                (ConvertTo-Json -Compress -InputObject $originalTabs)) { return $false }
                        (ConvertTo-Json -Compress -InputObject @(Read-RhwpParagraphs $w)) -ceq $originalText
                    }
                    $cleanup.afterTitle=$restored.Current.Name
                    $cleanup.afterTabNames=@(Image-SeamTabs $restored | ForEach-Object { $_.Current.Name })
                    $cleanup.fixtureSha256=(Get-FileHash -LiteralPath $fixture).Hash
                    if ($cleanup.fixtureSha256 -cne $proof.fixtureSha256) { throw 'Closing the clean picture fixture modified its file.' }
                    $cleanup.companionTextRestored=$true
                    $cleanup.status='passed'
                    $fixtureClosed=$true
                } else {
                    if ($pixelsPassed) { throw 'The verified picture tab disappeared before its close command could be checked.' }
                    $cleanup.status='not opened'
                    $fixtureClosed=$true
                }
            } else {
                throw 'The editor exited before the picture fixture tab was closed.'
            }
            if ($pixelsPassed) { $proof.status='passed' }
        } finally {
            if ($activation) { $activation.Dispose() }
            if ($dpi -ne [IntPtr]::Zero) { [void][RhwpImageTilePixels]::SetThreadDpiAwarenessContext($dpi) }
            if ($fixtureClosed) { Remove-Item -LiteralPath $fixture -ErrorAction SilentlyContinue }
            elseif ([IO.File]::Exists($fixture)) { $proof.retainedFixture=$fixture }
        }
    }
}
