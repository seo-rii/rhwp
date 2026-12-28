# Compile the same guarded desktop reader used by the key-to-ink test into this probe.
# The capture thread owns its GDI objects and never needs a PowerShell runspace.
if (-not ('RhwpTabCapture.Recorder' -as [type])) {
    $reader=[IO.File]::ReadAllText((Join-Path $ProbeTools 'NativeKeyPaintSampler.cs'))
    $recorder=@'
public sealed class Recorder : IDisposable
{
    public sealed class Frame {
        public double Start, End;
        public int Dark;
    }
    public sealed class OwnerChange {
        public double At;
        public long Foreground, HitRoot;
        public uint ForegroundPid, HitPid;
        public int ForegroundCloak, HitCloak;
    }
    private readonly List<Frame> frames = new List<Frame>();
    private readonly List<OwnerChange> owners = new List<OwnerChange>();
    private readonly ManualResetEvent ready = new ManualResetEvent(false);
    private readonly Thread thread;
    private readonly uint pid;
    private readonly int x, y, width, height;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private long triggerTicks = -1;
    private volatile bool stop;
    private Exception error;
    public const int Duration = 720;
    public int OwnershipMisses { get; private set; }
    public double Trigger { get { return Interlocked.Read(ref triggerTicks) * 1000.0 / Stopwatch.Frequency; } }
    public double InputDuration { get; private set; }
    public Frame[] Frames { get { return frames.ToArray(); } }
    public OwnerChange[] Owners { get { return owners.ToArray(); } }

    public Recorder(uint pid, int x, int y, int width, int height) {
        this.pid=pid; this.x=x; this.y=y; this.width=width; this.height=height;
        thread=new Thread(Record); thread.IsBackground=true; thread.Start();
    }
    public bool IsReady(int milliseconds) {
        bool signalled=ready.WaitOne(milliseconds);
        if (error != null) throw new InvalidOperationException("Desktop recording failed.", error);
        return signalled;
    }
    public void MarkInput() { Interlocked.Exchange(ref triggerTicks,clock.ElapsedTicks); }
    public void InputReturned() { InputDuration=clock.Elapsed.TotalMilliseconds - Trigger; }
    public void Finish() {
        if (Interlocked.Read(ref triggerTicks) < 0 || !thread.Join(4000))
            throw new TimeoutException("Desktop capture did not finish its post-input window.");
        if (error != null) throw new InvalidOperationException("Desktop recording failed.", error);
    }
    private void Record() {
        var samplers=new Dictionary<IntPtr,NativeKeyPaintSampler>();
        IntPtr coordinates=NativeKeyPaintSampler.EnterPhysicalCoordinates();
        try {
            if (coordinates==IntPtr.Zero) throw new InvalidOperationException("No physical desktop coordinates.");
            byte[] baseline=null;
            int stable=0;
            double stableSince=0;
            IntPtr previousForeground=new IntPtr(-1), previousRoot=new IntPtr(-1);
            while (!stop && (Interlocked.Read(ref triggerTicks)<0 || clock.Elapsed.TotalMilliseconds<Trigger+Duration)) {
                double started=clock.Elapsed.TotalMilliseconds;
                IntPtr foreground=GetForegroundWindow();
                IntPtr hit=WindowFromPoint(new Point { X=x+width/2, Y=y+height/2 });
                IntPtr root=GetAncestor(hit,2);
                uint hitPid=ProcessId(hit);
                if (foreground!=previousForeground || root!=previousRoot) {
                    owners.Add(new OwnerChange { At=started, Foreground=foreground.ToInt64(), ForegroundPid=ProcessId(foreground),
                        ForegroundCloak=Cloak(foreground), HitRoot=root.ToInt64(), HitPid=hitPid, HitCloak=Cloak(root) });
                    previousForeground=foreground; previousRoot=root;
                }
                byte[] pixels=null;
                if (foreground!=IntPtr.Zero && hitPid==pid) {
                    NativeKeyPaintSampler sampler;
                    if (!samplers.TryGetValue(foreground,out sampler)) {
                        sampler=new NativeKeyPaintSampler(foreground,pid,width,height);
                        samplers.Add(foreground,sampler);
                    }
                    // A changed owner between the five-point checks invalidates the frame.
                    try { pixels=sampler.ReadPixels(x,y); } catch (InvalidOperationException) { }
                }
                if (pixels==null) OwnershipMisses++;
                else {
                    double ended=clock.Elapsed.TotalMilliseconds;
                    if (baseline==null && NativeKeyPaintSampler.CompareInk(null,pixels,width).AddedPixels<=width*height*0.05)
                        baseline=pixels;
                    if (baseline!=null) {
                        int dark=NativeKeyPaintSampler.CompareInk(baseline,pixels,width).AddedPixels;
                        frames.Add(new Frame { Start=started, End=ended, Dark=dark });
                        if (dark<=width*height*0.05) {
                            if (stable++==0) stableSince=ended;
                            if (stable>=8 && ended-stableSince>=350) ready.Set();
                        } else stable=0;
                    }
                }
                double next=started+8;
                while (!stop && clock.Elapsed.TotalMilliseconds<next) Thread.Sleep(1);
            }
        } catch (Exception ex) { error=ex; ready.Set(); }
        finally {
            foreach (var sampler in samplers.Values) sampler.Dispose();
            NativeKeyPaintSampler.RestoreCoordinates(coordinates);
        }
    }
    public void Dispose() {
        stop=true;
        if (thread.Join(4000)) ready.Dispose();
    }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X,Y; }
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h,uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h,out uint id);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h,uint a,out int value,int size);
    private static uint ProcessId(IntPtr h) { uint id; GetWindowThreadProcessId(h,out id); return id; }
    private static int Cloak(IntPtr h) { int v; return DwmGetWindowAttribute(h,14,out v,4)>=0?v:-1; }
}
'@
    Add-Type -TypeDefinition ("namespace RhwpTabCapture {`n"+$reader+[Environment]::NewLine+$recorder+"`n}")
}

function Measure-TabFrames($recording,[int]$pixels) {
    $trigger=$recording.Trigger
    $duration=[RhwpTabCapture.Recorder]::Duration
    $frames=@($recording.Frames)
    $calibration=@($frames | Where-Object { $_.End -lt $trigger -and $_.End -ge $trigger-500 })
    $post=@($frames | Where-Object { $_.End -ge $trigger -and $_.Start -le $trigger+$duration })
    $before=@(for ($i=1; $i -lt $calibration.Count; $i++) { $calibration[$i].End-$calibration[$i-1].End })
    $baseP90=if ($before.Count) { @($before | Sort-Object)[[int][Math]::Ceiling(0.90*$before.Count)-1] } else { 500 }
    # Count the fraction of the observation window covered at this desktop's cadence.
    # Cap the allowance so a persistently slow or stalled desktop cannot certify a switch.
    $allowance=[Math]::Min(58.0,[Math]::Max(28.0,$baseP90*1.65))
    $times=@($post | ForEach-Object { [Math]::Round([Math]::Min([double]$duration,[Math]::Max(0.0,$_.End-$trigger)),1) })
    $ends=@($times)+@($duration)
    $previous=0.0; $largest=0.0; $uncovered=0.0
    foreach ($t in $ends) {
        $gap=$t-$previous; $previous=$t
        $largest=[Math]::Max($largest,$gap)
        $uncovered+=[Math]::Max(0.0,$gap-$allowance)
    }
    $coverage=100*(1-$uncovered/$duration)
    $early=@($times | Where-Object { $_ -le 165 }).Count
    $black=@($post | Where-Object { $_.Dark -ge $pixels*0.85 })
    $wellSampled=$calibration.Count -ge 6 -and $baseP90 -le 80 -and $times.Count -ge 10 -and
        $early -ge 2 -and $times[0] -le 85 -and $largest -le 175 -and $coverage -ge 80
    [ordered]@{
        samples=$times.Count; blackFrames=$black.Count; blackAtMs=@($black | ForEach-Object {[Math]::Round($_.End-$trigger,1)})
        maximumDarkenedPixels=[int]($post | Measure-Object -Property Dark -Maximum).Maximum; paperPixels=$pixels
        validCoverage=[bool]$wellSampled; coveragePercent=[Math]::Round($coverage,1); first165msSamples=$early
        calibrationSamples=$calibration.Count; calibrationP90GapMs=[Math]::Round($baseP90,1)
        allowanceMs=[Math]::Round($allowance,1); maximumSampleGapMs=[Math]::Round($largest,1)
        clickCallMs=[Math]::Round($recording.InputDuration,1); sampleTimesMs=$times; ownershipMisses=$recording.OwnershipMisses
        owners=@($recording.Owners | ForEach-Object { [ordered]@{atMs=[Math]::Round($_.At-$trigger,1);
            foreground=$_.Foreground; foregroundPid=$_.ForegroundPid; foregroundCloak=$_.ForegroundCloak;
            hitRoot=$_.HitRoot; hitPid=$_.HitPid; hitCloak=$_.HitCloak} })
    }
}
