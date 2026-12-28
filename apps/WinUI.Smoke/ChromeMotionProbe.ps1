# Sample the moving document image independently of the XAML layout and UI Automation.
if (-not ('RhwpChromePixels' -as [type])) {
    Add-Type -ReferencedAssemblies System.dll,System.Core.dll,System.Drawing.dll -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;

public sealed class RhwpChromePixels {
    const uint SPI_GETCLIENTAREAANIMATION = 0x1042, SPI_SETCLIENTAREAANIMATION = 0x1043;
    const uint SPIF_SENDCHANGE = 2;
    [DllImport("user32.dll", EntryPoint="SystemParametersInfoW", ExactSpelling=true, SetLastError=true)]
    static extern bool GetSystemParameter(uint action, uint parameter, out int value, uint flags);
    [DllImport("user32.dll", EntryPoint="SystemParametersInfoW", ExactSpelling=true, SetLastError=true)]
    static extern bool SetSystemParameter(uint action, uint parameter, IntPtr value, uint flags);
    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    public static bool AnimationsEnabled() {
        int value;
        if (!GetSystemParameter(SPI_GETCLIENTAREAANIMATION, 0, out value, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read client-area animations.");
        return value != 0;
    }
    public static void SetSessionAnimations(bool enabled) {
        // Broadcast the live change to the running editor without writing the user profile.
        if (!SetSystemParameter(SPI_SETCLIENTAREAANIMATION, 0, enabled ? new IntPtr(1) : IntPtr.Zero, SPIF_SENDCHANGE))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not set client-area animations.");
    }
    public static int[] ButtonEdge(Rectangle rect, string capture) {
        using (var image = new Bitmap(rect.Width,rect.Height)) {
            using (var g = Graphics.FromImage(image))
                g.CopyFromScreen(rect.Location,Point.Empty,image.Size);
            image.Save(capture, ImageFormat.Png);
            var result = new int[rect.Height];
            for (int y=0;y<result.Length;y++) result[y]=image.GetPixel(Math.Max(3,rect.Width/5),y).ToArgb();
            return result;
        }
    }
    public static int PaintedHeight(int[] resting, int[] active) {
        int longest=0,run=0;
        for (int y=0;y<resting.Length;y++) {
            run = resting[y]!=active[y] ? run+1 : 0;
            longest = Math.Max(longest,run);
        }
        return longest;
    }
    readonly Rectangle line;
    readonly bool horizontal;
    readonly Thread worker;
    readonly List<int> positions = new List<int>();
    volatile bool stopping;
    Exception failure;
    public RhwpChromePixels(Rectangle bounds, bool alongX, int cross) {
        horizontal = alongX;
        line = alongX ? new Rectangle(bounds.X, cross, bounds.Width, 1)
                      : new Rectangle(cross, bounds.Y, 1, bounds.Height);
        worker = new Thread(Capture);
        worker.IsBackground = true;
        worker.Start();
    }
    void Capture() {
        var dpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try {
            using (var bitmap = new Bitmap(line.Width, line.Height, PixelFormat.Format32bppArgb))
            using (var graphics = Graphics.FromImage(bitmap)) {
                byte[] bytes = new byte[Math.Max(line.Width,line.Height)*4];
                do {
                    graphics.CopyFromScreen(line.Location, Point.Empty, line.Size);
                    var data = bitmap.LockBits(new Rectangle(Point.Empty,line.Size),ImageLockMode.ReadOnly,bitmap.PixelFormat);
                    try { Marshal.Copy(data.Scan0,bytes,0,bytes.Length); } finally { bitmap.UnlockBits(data); }
                    int run = 0;
                    for (int i=0;i<bytes.Length;i+=4) {
                        run = Math.Abs(bytes[i]-35)<=5 && Math.Abs(bytes[i+1]-70)<=5 && Math.Abs(bytes[i+2]-225)<=5 ? run+1 : 0;
                        if (run==4) { positions.Add(i/4-3+(horizontal ? line.X : line.Y)); break; }
                    }
                    Thread.Sleep(7);
                } while (!stopping && positions.Count < 1500);
            }
        } catch (Exception error) { failure = error; }
        finally { SetThreadDpiAwarenessContext(dpi); }
    }
    public int[] Finish() {
        stopping = true;
        if (!worker.Join(2500)) throw new TimeoutException("Desktop motion capture did not exit");
        if (failure != null) throw new InvalidOperationException("Desktop motion capture failed",failure);
        return positions.ToArray();
    }
}
'@
}

function Measure-RhwpChromeMotion($editor, $window, $picture, [string]$captureStem, $motion, [bool]$requireIntermediate) {
    $r=$window.Current.BoundingRectangle
    $screen=[Drawing.Rectangle]::Intersect([Drawing.Rectangle]::FromLTRB([int]$r.Left,[int]$r.Top,[int]$r.Right,[int]$r.Bottom),[Windows.Forms.SystemInformation]::VirtualScreen)
    foreach ($step in @('fold','expand','openPanel','closePanel')) {
        $alongX=$step -in @('openPanel','closePanel')
        $cross=if ($alongX) { [int]($picture.Y+$picture.Height/2) } else { [int]($picture.X+$picture.Width/3) }
        $capture=[RhwpChromePixels]::new($screen,$alongX,$cross)
        try {
            Start-Sleep -Milliseconds 80
            switch ($step) {
                'fold' { Send-RhwpKeys $editor @(0x11,0x70); $null=Wait-RhwpState $editor 'toolbar folded' {param($w) !(Control $w 'FormattingToolbar')} }
                'expand' { Send-RhwpKeys $editor @(0x11,0x70); $null=Wait-Control 'FormattingToolbar' }
                'openPanel' { Select-Menu 'LocalAgentMenu' 'OpenLocalAgentChat'; $null=Wait-Control 'LocalAgentChat' }
                'closePanel' { Invoke-Control (Wait-Control 'CloseLocalAgentChat') 'CloseLocalAgentChat'; $null=Wait-RhwpState $editor 'panel closed' {param($w) !(Control $w 'LocalAgentChat')} }
            }
            Start-Sleep -Milliseconds 260
        } finally { $positions=@($capture.Finish()) }
        $frame=Save-RhwpWindowCapture $editor $window ("${captureStem}-chrome-${step}.png")
        $motion[$step]=[ordered]@{capture=$frame;samples=$positions.Count}
        if ($positions.Count -lt 2) { throw "No document pixels captured during $step." }
        $first=$positions[0]; $last=$positions[-1]; $lo=[Math]::Min($first,$last); $hi=[Math]::Max($first,$last)
        $between=@($positions | Where-Object { $_ -gt $lo+1 -and $_ -lt $hi-1 } | Sort-Object -Unique)
        $motion[$step].start=$first
        $motion[$step].end=$last
        $motion[$step].intermediatePixels=$between
        $travel=if ($step -in @('fold','openPanel')) { $first-$last } else { $last-$first }
        $minimum=if ($alongX) { 9 } else { 24 }
        if ($travel -lt $minimum) { throw "The document did not follow the $step transition ($first to $last)." }
        if ($requireIntermediate -and $between.Count -eq 0) {
            throw "The document jumped without an intermediate frame during $step ($first to $last)."
        }
    }
}

function Test-RhwpChromeMotion($editor, $window, $picture, [string]$captureStem, $proof) {
    $initial=[RhwpChromePixels]::AnimationsEnabled()
    $proof.animationsInitiallyEnabled=$initial
    $proof.animationsEnabled=$initial
    $proof.motion=[ordered]@{}
    $hosted=$env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted' -and $env:RUNNER_OS -ceq 'Windows'
    if ($initial -or !$hosted) {
        Measure-RhwpChromeMotion $editor $window $picture $captureStem $proof.motion $initial
        return
    }

    $proof.reducedMotion=[ordered]@{}
    Measure-RhwpChromeMotion $editor $window $picture "${captureStem}-reduced" $proof.reducedMotion $false
    try {
        [RhwpChromePixels]::SetSessionAnimations($true)
        $proof.animationsEnabled=[RhwpChromePixels]::AnimationsEnabled()
        if (!$proof.animationsEnabled) { throw 'The hosted desktop did not enable client-area animations.' }
        Measure-RhwpChromeMotion $editor $window $picture $captureStem $proof.motion $true
    } finally {
        [RhwpChromePixels]::SetSessionAnimations($initial)
        $proof.animationsRestored=([RhwpChromePixels]::AnimationsEnabled() -eq $initial)
        if (!$proof.animationsRestored) { throw 'The hosted desktop did not restore client-area animations.' }
    }
}

function Measure-RhwpButtonPaint($rect, [int[]]$resting, $path, $minimum) {
    # Wait for WinUI's brush transition before comparing the settled pointer states.
    Start-Sleep -Milliseconds 150
    $deadline=[DateTime]::UtcNow.AddSeconds(2)
    do {
        Start-Sleep -Milliseconds 40
        $pixels=[RhwpChromePixels]::ButtonEdge($rect,$path)
        $height=[RhwpChromePixels]::PaintedHeight($resting,$pixels)
    } while ($height -lt $minimum -and [DateTime]::UtcNow -lt $deadline)
    return $height
}

function Test-RhwpFormattingButtonPaint($editor, [string]$captureStem, $proof, [scriptblock]$verifyEdit) {
    $dpi=[RhwpPhysicalProbeWindow]::SetThreadDpiAwarenessContext([IntPtr](-4))
    if ($dpi -eq [IntPtr]::Zero) { throw 'Physical button coordinates are unavailable.' }
    try {
        $w=Wait-RhwpState $editor 'active text caret and enabled italic button' { param($window)
            $italic=Control $window 'ApplyItalic'
            $italic -and $italic.Current.IsEnabled -and (Test-RhwpFocus $editor 'DirectEditorInput')
        }
        $bar=(Control $w 'FormattingToolbar').Current.BoundingRectangle
        $status=(Find-RhwpId $w 'DocumentStatusBar').Current.BoundingRectangle
        $scale=[RhwpImageTilePixels]::GetDpiForWindow([IntPtr]$w.Current.NativeWindowHandle)/96.0
        $proof.scale=$scale
        $proof.statusHeightDip=$status.Height/$scale
        $bounds=@{}
        foreach ($id in @('ParagraphStyleButton','ApplyItalic','FormattingFontSize','FormattingTextColor')) {
            $element=Control $w $id
            if (!$element) { continue }
            $b=$element.Current.BoundingRectangle
            if ($b.Top -lt $bar.Top+1 -or $b.Bottom -gt $bar.Bottom-1) { throw "$id extends outside the formatting toolbar at scale $scale." }
            $bounds[$id]=[Math]::Round($b.Height/$scale,2)
        }
        $proof.buttonHeightsDip=$bounds
        if ($bounds.Count -lt 2 -or $status.Height/$scale -gt 36.5) { throw 'Missing formatting controls or unused status bar height.' }
        $button=Control $w 'ApplyItalic'
        $b=$button.Current.BoundingRectangle
        $rect=[Drawing.Rectangle]::FromLTRB([int]$b.Left,[int]$b.Top,[int]$b.Right,[int]$b.Bottom)
        $away=[Drawing.Point]::new([int]($status.Left+$status.Width/2),[int]($status.Top+$status.Height/2))
        $point=[System.Windows.Point]::new([int]($b.Left+$b.Width/4),[int]($b.Top+$b.Height/2))
        $proof.buttonHeightPixels=$rect.Height
        $proof.buttonCaptures=@('rest','hover','pressed' | ForEach-Object { [IO.Path]::GetFileName("${captureStem}-button-${_}.png") })
        $proof.pointerStates=@()
        $failures=@()
        $minimum=$rect.Height-6*$scale
        foreach ($enabled in @($true,$false)) {
            $stem=if ($enabled) { "${captureStem}-button" } else { "${captureStem}-checked-button" }
            $state=[ordered]@{applyingItalic=$enabled}
            $proof.pointerStates+=@($state)
            Assert-RhwpForeground $editor
            [TableEdgePointer]::Move($away.X,$away.Y)
            Start-Sleep -Milliseconds 200
            $rest=[RhwpChromePixels]::ButtonEdge($rect,"${stem}-rest.png")
            foreach ($x in @([int]($b.Left-4*$scale),[int]($b.Left+2*$scale),[int]$point.X)) {
                [TableEdgePointer]::Move($x,[int]$point.Y)
                Start-Sleep -Milliseconds 40
            }
            $deadline=[DateTime]::UtcNow.AddSeconds(2)
            do {
                $position=[TableEdgePointer]::State().Position
                if ($position.X -eq $point.X -and $position.Y -eq $point.Y) { break }
                Start-Sleep -Milliseconds 20
            } while ([DateTime]::UtcNow -lt $deadline)
            $target=Get-RhwpPointerTarget $editor $w $point
            $state.target=$target
            if ($enabled) { $proof.pointerHit=$target }
            if ($position.X -ne $point.X -or $position.Y -ne $point.Y -or !$target.owned -or
                $target.hitTest.hit.code -eq 2) {
                $state.window=Save-RhwpWindowCapture $editor $w "${stem}-window.png"
                throw "The editor cannot receive the button click at $point (cursor at $position, $($target.reason), hit test $($target.hitTest.hit.code))."
            }
            $hover=Measure-RhwpButtonPaint $rect $rest "${stem}-hover.png" $minimum
            if ($hover -lt $minimum) { $state.hoverWindow=Save-RhwpWindowCapture $editor $w "${stem}-hover-window.png" }
            Assert-RhwpForeground $editor
            if (![RhwpPhysicalProbeWindow]::CanHit([IntPtr]$w.Current.NativeWindowHandle,$point.X,$point.Y)) {
                throw "Another window covered the button before mouse down at $point."
            }
            [TableEdgePointer]::Button($true)
            try { $pressed=Measure-RhwpButtonPaint $rect $rest "${stem}-pressed.png" $minimum }
            finally { [TableEdgePointer]::Button($false) }
            $state.paintPixels=@($hover,$pressed)
            if ($enabled) { $proof.pointerPaintPixels=$state.paintPixels }
            [TableEdgePointer]::Move($away.X,$away.Y)
            if ($hover -lt $minimum -or $pressed -lt $minimum) {
                $failures+="Formatting button height $($rect.Height), hover $hover, pressed $pressed pixels (applying=$enabled)."
            }
            try { & $verifyEdit $enabled }
            catch { $failures+=$_.Exception.Message }
        }
        if ($failures.Count) { throw ($failures -join ' ') }
    } finally { [void][RhwpPhysicalProbeWindow]::SetThreadDpiAwarenessContext($dpi) }
}
