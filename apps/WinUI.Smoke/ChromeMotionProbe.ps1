# Sample the moving document image independently of the XAML layout and UI Automation.
if (-not ('RhwpChromePixels' -as [type])) {
    Add-Type -ReferencedAssemblies System.dll,System.Core.dll,System.Drawing.dll -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;

public sealed class RhwpChromePixels {
    [DllImport("user32.dll")] static extern bool SystemParametersInfo(uint action, uint p, out int value, uint flags);
    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    public static bool AnimationsEnabled() {
        int value;
        return SystemParametersInfo(0x1042, 0, out value, 0) && value != 0;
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
        int first=resting.Length,last=-1;
        for (int y=0;y<resting.Length;y++) if (resting[y]!=active[y]) { first=Math.Min(first,y); last=y; }
        return last<first ? 0 : last-first+1;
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

function Test-RhwpChromeMotion($editor, $window, $picture, [string]$captureStem, $proof) {
    $r=$window.Current.BoundingRectangle
    $screen=[Drawing.Rectangle]::Intersect([Drawing.Rectangle]::FromLTRB([int]$r.Left,[int]$r.Top,[int]$r.Right,[int]$r.Bottom),[Windows.Forms.SystemInformation]::VirtualScreen)
    $proof.motion=[ordered]@{}
    $proof.animationsEnabled=[RhwpChromePixels]::AnimationsEnabled()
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
        $proof.motion[$step]=[ordered]@{capture=$frame;samples=$positions.Count}
        if ($positions.Count -lt 2) { throw "No document pixels captured during $step." }
        $first=$positions[0]; $last=$positions[-1]; $lo=[Math]::Min($first,$last); $hi=[Math]::Max($first,$last)
        $between=@($positions | Where-Object { $_ -gt $lo+1 -and $_ -lt $hi-1 } | Sort-Object -Unique)
        $proof.motion[$step].start=$first
        $proof.motion[$step].end=$last
        $proof.motion[$step].intermediatePixels=$between
        if (!$alongX -and $hi-$lo -lt 24) { throw "The document did not follow the toolbar during $step ($first to $last)." }
        if ($proof.animationsEnabled -and $hi-$lo -gt 8 -and $between.Count -eq 0) {
            throw "The document jumped without an intermediate frame during $step ($first to $last)."
        }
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

function Test-RhwpFormattingButtonPaint($editor, [string]$captureStem, $proof) {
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
        $center=[System.Windows.Point]::new([int]($b.Left+$b.Width/2),[int]($b.Top+$b.Height/2))
        Assert-RhwpForeground $editor
        [TableEdgePointer]::Move($away.X,$away.Y)
        Start-Sleep -Milliseconds 200
        $rest=[RhwpChromePixels]::ButtonEdge($rect,"${captureStem}-button-rest.png")
        [TableEdgePointer]::Move(($center.X-2),$center.Y)
        [TableEdgePointer]::Move($center.X,$center.Y)
        $deadline=[DateTime]::UtcNow.AddSeconds(2)
        do {
            Start-Sleep -Milliseconds 20
            $position=[TableEdgePointer]::State().Position
        } while (($position.X -ne $center.X -or $position.Y -ne $center.Y) -and [DateTime]::UtcNow -lt $deadline)
        $hit=[System.Windows.Automation.AutomationElement]::FromPoint($center)
        $proof.pointerHit=[ordered]@{x=$position.X;y=$position.Y;target=$hit.Current.AutomationId}
        while ($hit -and $hit.Current.ProcessId -eq $editor.Id -and !$button.Equals($hit)) {
            $hit=[System.Windows.Automation.TreeWalker]::RawViewWalker.GetParent($hit)
        }
        if ($position.X -ne $center.X -or $position.Y -ne $center.Y -or !$hit -or !$button.Equals($hit) -or
            ![RhwpPhysicalProbeWindow]::CanHit($editor.MainWindowHandle,$center.X,$center.Y)) {
            throw "The mouse did not reach ApplyItalic at $center (hit $($proof.pointerHit.target) at $($position.X),$($position.Y))."
        }
        $minimum=$rect.Height-6*$scale
        $hover=Measure-RhwpButtonPaint $rect $rest "${captureStem}-button-hover.png" $minimum
        [TableEdgePointer]::Button($true)
        try { $pressed=Measure-RhwpButtonPaint $rect $rest "${captureStem}-button-pressed.png" $minimum }
        finally {
            try { [TableEdgePointer]::Move($away.X,$away.Y) }
            finally { [TableEdgePointer]::Button($false) }
        }
        $paint=@($hover,$pressed)
        $proof.pointerPaintPixels=$paint
        $proof.buttonHeightPixels=$rect.Height
        $proof.buttonCaptures=@('rest','hover','pressed' | ForEach-Object { [IO.Path]::GetFileName("${captureStem}-button-${_}.png") })
        Assert-RhwpForeground $editor
        if ($hover -lt $minimum -or $pressed -lt $minimum) {
            $proof.failureCapture=Save-RhwpWindowCapture $editor $w "${captureStem}-button-window.png"
            throw "Incomplete formatting button background: button $($rect.Height), hover $($paint[0]), pressed $($paint[1]) physical pixels."
        }
    } finally { [void][RhwpPhysicalProbeWindow]::SetThreadDpiAwarenessContext($dpi) }
}
