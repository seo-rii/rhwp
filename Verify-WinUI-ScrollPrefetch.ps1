[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [string] $BaselineAppPath,
    [Parameter(Mandatory)][string] $BlankHwpx,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.Drawing
Add-Type -ReferencedAssemblies 'System.Drawing', 'System.Core' -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

public static class RhwpScrollInk
{
    public sealed class Trial
    {
        public int DistinctPixels { get; set; }
        public double FirstInkMs { get; set; }
        public double MatchAfter16Ms { get; set; }
        public double PeakMatch { get; set; }
    }

    public static bool[] Capture(int left, int top, int width, int height)
    {
        using (var frame = new Bitmap(width, height, PixelFormat.Format32bppArgb))
        using (var drawing = Graphics.FromImage(frame))
        {
            drawing.CopyFromScreen(left, top, 0, 0, frame.Size);
            var data = frame.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, frame.PixelFormat);
            try
            {
                var bytes = new byte[data.Stride * height];
                Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
                var dark = new bool[width * height];
                for (int y = 0; y < height; y += 2)
                for (int x = 0; x < width; x += 2)
                {
                    int pixel = y * data.Stride + x * 4;
                    dark[y * width + x] = bytes[pixel] < 85 && bytes[pixel + 1] < 85 && bytes[pixel + 2] < 85;
                }
                return dark;
            }
            finally { frame.UnlockBits(data); }
        }
    }

    public static Trial Measure(int left, int top, int width, int height, bool[] expected, Action scroll)
    {
        var starting = Capture(left, top, width, height);
        var distinctive = new List<int>();
        for (int i = 0; i < expected.Length; i++)
            if (expected[i] && !starting[i]) distinctive.Add(i);
        if (distinctive.Count < 100) throw new InvalidOperationException("The target has insufficient distinctive rendered text.");

        var watch = new Stopwatch();
        using (var ready = new ManualResetEventSlim())
        using (var begin = new ManualResetEventSlim())
        {
            var sampling = Task.Run(() =>
            {
                var trial = new Trial { DistinctPixels = distinctive.Count, FirstInkMs = -1, MatchAfter16Ms = -1 };
                ready.Set();
                begin.Wait();
                do
                {
                    var frame = Capture(left, top, width, height);
                    int matched = 0;
                    foreach (int index in distinctive)
                        if (frame[index]) matched++;
                    double elapsed = watch.Elapsed.TotalMilliseconds;
                    double match = matched / (double)distinctive.Count;
                    if (elapsed >= 16 && trial.MatchAfter16Ms < 0)
                        trial.MatchAfter16Ms = Math.Round(match, 3);
                    trial.PeakMatch = Math.Max(trial.PeakMatch, match);
                    if (match >= 0.9 && trial.FirstInkMs < 0)
                        trial.FirstInkMs = Math.Round(elapsed, 2);
                    if (trial.FirstInkMs >= 0 && elapsed >= 40)
                        break;
                    Thread.Sleep(12);
                } while (watch.ElapsedMilliseconds < 1000);
                return trial;
            });
            ready.Wait();
            watch.Start();
            begin.Set();
            scroll();
            return sampling.GetAwaiter().GetResult();
        }
    }
}
'@

function New-InkFixture([string] $source, [string] $destination) {
    Copy-Item -LiteralPath $source -Destination $destination
    $archive = [IO.Compression.ZipFile]::Open($destination, [IO.Compression.ZipArchiveMode]::Update)
    try {
        $entry = $archive.GetEntry('Contents/section0.xml')
        $reader = [IO.StreamReader]::new($entry.Open())
        try { [xml] $section = $reader.ReadToEnd() }
        finally { $reader.Dispose() }
        $root = $section.DocumentElement
        $first = $root.FirstChild
        $ns = $first.NamespaceURI
        $first.SelectSingleNode("*[local-name()='run']/*[local-name()='t']").InnerText = 'REF 000  A flow of text across the printed page'
        [void] $first.RemoveChild($first.SelectSingleNode("*[local-name()='linesegarray']"))
        for ($index = 1; $index -le 160; $index++) {
            $p = $first.CloneNode($false)
            $p.SetAttribute('id', (3121190098 + $index).ToString())
            $run = $section.CreateElement('hp', 'run', $ns)
            $run.SetAttribute('charPrIDRef', '0')
            $text = $section.CreateElement('hp', 't', $ns)
            $lead = [string] [char] (65 + $index % 26)
            $numbers = ($index * 69061) % 999983
            $text.InnerText = ('{0} {1:00000}  {2:000000} | {3} | lines of evenly spaced reading' -f $lead, $index, $numbers, ($lead * ($index % 8 + 1)))
            [void] $run.AppendChild($text)
            [void] $p.AppendChild($run)
            [void] $root.AppendChild($p)
        }
        $entry.Delete()
        $stream = $archive.CreateEntry('Contents/section0.xml').Open()
        try { $section.Save($stream) }
        finally { $stream.Dispose() }
    }
    finally { $archive.Dispose() }
}

function Read-ScrollState($window) {
    $control = Find-RhwpId $window 'DocumentViewport'
    $pattern = $null
    if (-not $control -or -not $control.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref] $pattern)) { return }
    $view = $pattern.Current
    $rect = $control.Current.BoundingRectangle
    if (-not $view.VerticallyScrollable -or $view.VerticalViewSize -le 0 -or $rect.Height -lt 200) { return }
    [PSCustomObject] @{
        state = $pattern
        scrollable = $rect.Height * (100 / $view.VerticalViewSize - 1)
        left = [int] ($rect.Left + 8); top = [int] ($rect.Top + 8)
        width = [int] ($rect.Width - 24); height = [int] ($rect.Height - 20)
        fullHeight = $rect.Height
    }
}

function Measure-Editor([string] $exe, [string] $label) {
    $app = Start-RhwpProbe $exe $fixture
    $result = [ordered] @{
        executableSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash
        scenarios = [Collections.Generic.List[object]]::new()
    }
    $proof.runs[$label] = $result
    try {
        $window = Wait-RhwpState $app 'dense scroll fixture ready' {
            param($w)
            (Read-ScrollState $w) -and @(Read-RhwpParagraphs $w).Count -ge 10
        } 60
        Set-RhwpForeground $app
        foreach ($scenario in @('same page 100%', 'cross-page 100%', 'same page enlarged')) {
            if ($scenario -eq 'same page enlarged') {
                1..3 | ForEach-Object { Send-RhwpKeys $app @(0x11, 0x26); Start-Sleep -Milliseconds 200 }
                $window = Wait-RhwpState $app 'viewport at about 195 percent' {
                    param($w) (Find-RhwpId $w 'ZoomValue').Current.Name -match '^19[45]%'
                } 10
            }
            $v = Read-ScrollState $window
            $start = if ($scenario -eq 'cross-page 100%') { 1122 - $v.fullHeight * 0.9 } else { 0 }
            $target = $start + $v.fullHeight * 0.66
            $startPercent = $start / $v.scrollable * 100
            $targetPercent = $target / $v.scrollable * 100
            $v.state.SetScrollPercent(-1, $targetPercent)
            Start-Sleep -Milliseconds 850
            $reference = [RhwpScrollInk]::Capture($v.left, $v.top, $v.width, $v.height)
            $trials = [Collections.Generic.List[object]]::new()
            $check = [ordered] @{ name = $scenario; start = $start; target = $target; viewportHeight = $v.fullHeight; trials = $trials }
            $result.scenarios.Add($check)
            for ($trial = 1; $trial -le 4; $trial++) {
                $v.state.SetScrollPercent(-1, $startPercent)
                Start-Sleep -Milliseconds 650
                Assert-RhwpForeground $app
                $measurement = [RhwpScrollInk]::Measure($v.left, $v.top, $v.width, $v.height, $reference,
                    [Action] { $v.state.SetScrollPercent(-1, $targetPercent) })
                $trials.Add($measurement)
                if ($measurement.FirstInkMs -lt 0) { throw "The final pixels never arrived in $scenario, trial $trial." }
            }
        }
    }
    finally { $null = Stop-RhwpProbe $app }
}

$scratch = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-scroll-ink-' + [guid]::NewGuid().ToString('N'))
$proof = [ordered] @{ status = 'failed'; source = $env:RHWP_APP_SOURCE; runs = [ordered] @{} }
try {
    $null = New-Item -ItemType Directory -Path $scratch
    $fixture = Join-Path $scratch 'dense-scroll.hwpx'
    New-InkFixture (Resolve-Path -LiteralPath $BlankHwpx).Path $fixture
    if ($BaselineAppPath) { Measure-Editor (Resolve-Path -LiteralPath $BaselineAppPath).Path 'baseline' }
    Measure-Editor (Resolve-Path -LiteralPath $AppPath).Path 'candidate'
    $proof.status = 'passed'
}
catch {
    $proof.error = $_.Exception.Message
    throw
}
finally {
    Write-RhwpEvidence $Evidence $proof
    if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
}
