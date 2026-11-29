using System;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// A hosted runner can have its elevated UI covering the standard-user preview form.
// Keep the application and the real Shell on Default. Only the two COM document
// captures run on a fresh input desktop, in the same managed AppDomain as the probe.
public sealed class PreviewCaptureDesktop : IDisposable
{
    const uint ReadObjects = 0x1, CreateWindow = 0x2, CreateMenu = 0x4, Enumerate = 0x40;
    const uint WriteObjects = 0x80, Switch = 0x100, ReadControl = 0x20000;
    [StructLayout(LayoutKind.Sequential)] struct SecurityAttributes {
        public int Size;
        public IntPtr Descriptor;
        public int InheritHandle;
    }
    [DllImport("user32", SetLastError=true)] static extern IntPtr GetProcessWindowStation();
    [DllImport("user32", SetLastError=true)] static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool GetUserObjectInformation(IntPtr windowObject, int kind, StringBuilder value, int bytes, out int needed);
    [DllImport("user32", SetLastError=true)]
    static extern bool GetUserObjectSecurity(IntPtr handle, ref uint information, IntPtr descriptor, int bytes, out int needed);
    [DllImport("user32", SetLastError=true)] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint rights);
    [DllImport("user32", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, uint flags, uint rights, ref SecurityAttributes security);
    [DllImport("user32", SetLastError=true)] static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32", SetLastError=true)] static extern bool SwitchDesktop(IntPtr desktop);
    [DllImport("user32", SetLastError=true)] static extern bool CloseDesktop(IntPtr desktop);

    IntPtr original;
    public string Station { get; private set; }
    public string OriginalInput { get; private set; }
    public string Requested { get; private set; }
    public string HostThreadDesktop { get; private set; }
    public string ActiveDuringCapture { get; private set; }
    public string RestoredInput { get; private set; }
    public bool SwitchedBack { get; private set; }
    public int Calls { get; private set; }
    public string RestoreError { get; private set; }

    static void Check(bool succeeded, string operation) {
        if (!succeeded) {
            int code = Marshal.GetLastWin32Error();
            throw new Win32Exception(code, operation + " failed, Win32 error " + code + ".");
        }
    }
    static string NameOf(IntPtr handle) {
        Check(handle != IntPtr.Zero, "Get desktop or station handle");
        var name = new StringBuilder(256);
        int needed;
        Check(GetUserObjectInformation(handle, 2, name, name.Capacity * 2, out needed), "Read window object name");
        return name.ToString();
    }
    static bool Same(string first, string second) {
        return String.Equals(first, second, StringComparison.OrdinalIgnoreCase);
    }
    static string InputName() {
        IntPtr input = OpenInputDesktop(0, false, ReadObjects);
        try { return NameOf(input); }
        finally { if (input != IntPtr.Zero) CloseDesktop(input); }
    }
    public static bool OnOriginalDesktop() {
        return Same(NameOf(GetProcessWindowStation()), "WinSta0") &&
            Same(NameOf(GetThreadDesktop(GetCurrentThreadId())), "Default") && Same(InputName(), "Default");
    }
    public PreviewCaptureDesktop(string name) {
        Guid id;
        const string prefix = "RhwpPreview_";
        // The outer process checks the hosted VM and explicit opt-in before it
        // stages this file and a generated name. A fresh user's profile need not
        // inherit the runner's environment variables.
        if (name == null || !name.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name.Substring(prefix.Length), "N", out id))
            throw new InvalidOperationException("A disposable hosted trial and a generated desktop name are required.");
        Requested = name;
        Station = NameOf(GetProcessWindowStation());
        if (!Same(Station, "WinSta0") || !Same(NameOf(GetThreadDesktop(GetCurrentThreadId())), "Default"))
            throw new InvalidOperationException("The trial must start on WinSta0\\Default.");
        original = OpenInputDesktop(0, false, ReadControl | ReadObjects | WriteObjects | Switch);
        try {
            OriginalInput = NameOf(original);
            if (!Same(OriginalInput, "Default")) throw new InvalidOperationException("Default is not the input desktop.");
        } catch {
            if (original != IntPtr.Zero) CloseDesktop(original);
            original = IntPtr.Zero;
            throw;
        }
    }
    IntPtr CreateCaptureDesktop() {
        // Use the existing interactive desktop's access rules and mandatory label
        // so a standard/low-integrity Prevhost has its usual window access.
        uint information = 4 | 16; // DACL_SECURITY_INFORMATION | LABEL_SECURITY_INFORMATION
        int bytes;
        GetUserObjectSecurity(original, ref information, IntPtr.Zero, 0, out bytes);
        if (bytes <= 0 || bytes > 1024 * 1024) throw new InvalidOperationException("Cannot read the input desktop permissions.");
        IntPtr descriptor = Marshal.AllocHGlobal(bytes);
        try {
            int needed;
            Check(GetUserObjectSecurity(original, ref information, descriptor, bytes, out needed), "Read input desktop permissions");
            var security = new SecurityAttributes { Size=Marshal.SizeOf(typeof(SecurityAttributes)), Descriptor=descriptor };
            IntPtr handle = CreateDesktop(Requested, IntPtr.Zero, IntPtr.Zero, 0,
                ReadObjects | CreateWindow | CreateMenu | Enumerate | WriteObjects | Switch, ref security);
            Check(handle != IntPtr.Zero, "Create capture desktop");
            return handle;
        } finally { Marshal.FreeHGlobal(descriptor); }
    }

    public void Run(Type probe, string hwp, string hwpx, string server) {
        if (original == IntPtr.Zero || Calls != 0) throw new InvalidOperationException("This desktop trial has already finished.");
        var method = probe.GetMethod("Run", BindingFlags.Public | BindingFlags.Static, null,
            new Type[] { typeof(string), typeof(string), typeof(string) }, null);
        if (method == null || probe.Name != "RhwpExplorerPreviewProbe")
            throw new InvalidOperationException("Expected the packaged three-argument Explorer preview acceptance.");
        var gate = new object();
        bool expired = false;
        IntPtr capture = IntPtr.Zero;
        ExceptionDispatchInfo error = null;
        var worker = new Thread(delegate() {
            try {
                lock (gate) {
                    if (expired) return;
                    capture = CreateCaptureDesktop();
                    Check(SetThreadDesktop(capture), "Attach fresh STA to capture desktop");
                    HostThreadDesktop = NameOf(GetThreadDesktop(GetCurrentThreadId()));
                    if (!Same(HostThreadDesktop, Requested) || !Same(InputName(), OriginalInput))
                        throw new InvalidOperationException("The capture STA or the original input desktop changed.");
                    Check(SwitchDesktop(capture), "Activate capture desktop");
                    ActiveDuringCapture = InputName();
                    if (!Same(ActiveDuringCapture, Requested))
                        throw new InvalidOperationException("The capture desktop did not receive input.");
                    Calls++;
                }
                method.Invoke(null, new object[] { hwp, hwpx, server });
            } catch (TargetInvocationException ex) { error = ExceptionDispatchInfo.Capture(ex.InnerException ?? ex); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
        });
        worker.IsBackground = true;
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        try {
            if (!worker.Join(120000)) throw new TimeoutException("The standard-user preview capture exceeded 120 seconds.");
        } finally {
            lock (gate) { expired = true; }
            // The calling STA remains on Default. It can restore input even when the
            // worker throws or is still blocked in COM. Its parent separately holds
            // the original desktop handle in case the child process exits abruptly.
            try { Restore(); }
            finally { if (!worker.IsAlive && capture != IntPtr.Zero) Check(CloseDesktop(capture), "Close capture desktop"); }
        }
        if (error != null) error.Throw();
    }
    void Restore() {
        try {
            string current = InputName();
            if (Same(current, Requested)) {
                Check(SwitchDesktop(original), "Restore original input desktop");
                SwitchedBack = true;
            } else if (!Same(current, OriginalInput)) {
                throw new InvalidOperationException("Input changed to another desktop during capture. Observed " + current + ".");
            }
            RestoredInput = InputName();
            if (!Same(RestoredInput, OriginalInput)) throw new InvalidOperationException("Original input was not restored.");
        } catch (Exception ex) { RestoreError = ex.Message; throw; }
    }
    public void Dispose() {
        if (original == IntPtr.Zero) return;
        try { Restore(); }
        finally { CloseDesktop(original); original = IntPtr.Zero; }
    }
}
