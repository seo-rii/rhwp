using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

public static class RhwpShellFileDrop
{
    private static readonly IntPtr PerMonitorV2 = new IntPtr(-4);
    private const uint GaRoot = 2;
    private const uint LeftDown = 2;
    private const uint LeftUp = 4;
    private const uint CopyEffect = 1;
    private const int DragDrop = 0x00040100;
    private const int DragCancel = 0x00040101;
    private const int DragDefaultCursors = 0x00040102;

    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(WinPoint point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr window, int x, int y, int width, int height, bool repaint);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, MouseEvent[] inputs, int size);
    [DllImport("ole32.dll")] private static extern int OleInitialize(IntPtr reserved);
    [DllImport("ole32.dll")] private static extern void OleUninitialize();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string path, IntPtr bindContext, out IntPtr pidl, uint inputFlags, out uint outputFlags);
    [DllImport("shell32.dll")] private static extern IntPtr ILFindLastID(IntPtr pidl);
    [DllImport("shell32.dll")]
    private static extern int SHCreateDataObject(IntPtr folder, uint count, IntPtr[] children, IntPtr inner, ref Guid iid, out IntPtr data);
    [DllImport("shell32.dll")]
    private static extern int SHDoDragDrop(IntPtr sourceWindow, IntPtr data, IOleDropSource source, uint allowedEffects, out uint effect);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr data, uint length, out uint required);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);

    [ComImport, Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IOleDropSource
    {
        [PreserveSig] int QueryContinueDrag([MarshalAs(UnmanagedType.Bool)] bool escapePressed, uint keyState);
        [PreserveSig] int GiveFeedback(uint effect);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class OleDropSource : IOleDropSource
    {
        private readonly ManualResetEventSlim cancel;

        public OleDropSource(ManualResetEventSlim cancel)
        {
            this.cancel = cancel;
        }

        public int QueryContinueDrag(bool escapePressed, uint keyState)
        {
            if (escapePressed || cancel.IsSet) return DragCancel;
            return (keyState & 1) == 0 ? DragDrop : 0;
        }

        public int GiveFeedback(uint effect)
        {
            return DragDefaultCursors;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinPoint { public int X, Y; }

    // This probe sends mouse packets only. The nested structure preserves Win32 INPUT alignment.
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseEvent { public uint Type; public MousePacket Packet; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MousePacket
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public UIntPtr ExtraInfo;
    }

    public sealed class ProcessAuthority
    {
        public int IntegrityRid { get; private set; }
        public bool Elevated { get; private set; }
        public bool UiAccess { get; private set; }

        public ProcessAuthority(int integrityRid, bool elevated, bool uiAccess)
        {
            IntegrityRid = integrityRid;
            Elevated = elevated;
            UiAccess = uiAccess;
        }
    }

    public static ProcessAuthority ReadProcessAuthority(int processId)
    {
        const uint queryLimitedInformation = 0x1000;
        const uint queryToken = 0x0008;
        IntPtr process = OpenProcess(queryLimitedInformation, false, processId);
        if (process == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        IntPtr token = IntPtr.Zero;
        IntPtr label = IntPtr.Zero;
        IntPtr flag = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(process, queryToken, out token)) throw new Win32Exception(Marshal.GetLastWin32Error());
            uint size;
            GetTokenInformation(token, 25, IntPtr.Zero, 0, out size); // TokenIntegrityLevel
            if (size == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            label = Marshal.AllocHGlobal(checked((int)size));
            if (!GetTokenInformation(token, 25, label, size, out size)) throw new Win32Exception(Marshal.GetLastWin32Error());
            IntPtr sid = Marshal.ReadIntPtr(label);
            uint last = (uint)Marshal.ReadByte(GetSidSubAuthorityCount(sid)) - 1;
            int integrity = Marshal.ReadInt32(GetSidSubAuthority(sid, last));
            flag = Marshal.AllocHGlobal(sizeof(int));
            if (!GetTokenInformation(token, 20, flag, sizeof(int), out size)) throw new Win32Exception(Marshal.GetLastWin32Error());
            bool elevated = Marshal.ReadInt32(flag) != 0;
            if (!GetTokenInformation(token, 26, flag, sizeof(int), out size)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return new ProcessAuthority(integrity, elevated, Marshal.ReadInt32(flag) != 0);
        }
        finally
        {
            if (flag != IntPtr.Zero) Marshal.FreeHGlobal(flag);
            if (label != IntPtr.Zero) Marshal.FreeHGlobal(label);
            if (token != IntPtr.Zero) CloseHandle(token);
            CloseHandle(process);
        }
    }

    public static string Drop(IntPtr target, int targetProcess, int x, int y, string[] files)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("Run the file-drop source on an STA desktop thread.");
        if (files == null || files.Length != 1 || !System.IO.File.Exists(files[0]))
            throw new ArgumentException("Pass exactly one existing fixture file.");

        IntPtr priorDpi = SetThreadDpiAwarenessContext(PerMonitorV2);
        try
        {
            var destination = new Point(x, y);
            AssertHit(destination, target, targetProcess);
            Rectangle desktop = Screen.FromPoint(destination).WorkingArea;
            int sourceX = x - 160 >= desktop.Left ? x - 160 : x + 52;
            if (sourceX + 104 > desktop.Right) throw new InvalidOperationException("No screen space for the drag source.");
            var sourceLocation = new Point(sourceX, Math.Max(desktop.Top, Math.Min(y - 38, desktop.Bottom - 88)));

            using (var source = new Form())
            using (var dragging = new ManualResetEventSlim())
            using (var cancel = new ManualResetEventSlim())
            {
                source.Text = "RHWP fixture drag source";
                source.FormBorderStyle = FormBorderStyle.FixedToolWindow;
                source.ClientSize = new Size(90, 48);
                source.ShowInTaskbar = false;
                source.StartPosition = FormStartPosition.Manual;
                source.Location = sourceLocation;
                source.TopMost = true;
                Exception failure = null;
                Thread driver = null;
                DragDropEffects effect = DragDropEffects.None;
                source.MouseDown += delegate(object sender, MouseEventArgs args)
                {
                    if (args.Button != MouseButtons.Left) return;
                    try
                    {
                        effect = DragShellFile(source.Handle, files[0], dragging, cancel);
                    }
                    catch (Exception error) { failure = error; }
                    finally { source.Close(); }
                };
                source.Shown += delegate
                {
                    IntPtr sourceHandle = source.Handle;
                    Point origin = source.PointToScreen(new Point(source.ClientSize.Width / 2, source.ClientSize.Height / 2));
                    int sourceProcess = Process.GetCurrentProcess().Id;
                    driver = new Thread(delegate()
                    {
                        IntPtr driverDpi = SetThreadDpiAwarenessContext(PerMonitorV2);
                        try { Drag(origin, sourceHandle, sourceProcess, destination, target, targetProcess, dragging, cancel); }
                        catch (Exception error)
                        {
                            failure = error;
                            try { source.BeginInvoke(new Action(source.Close)); }
                            catch (InvalidOperationException) { }
                        }
                        finally { if (driverDpi != IntPtr.Zero) SetThreadDpiAwarenessContext(driverDpi); }
                    });
                    driver.IsBackground = true;
                    driver.Start();
                };
                Application.Run(source);
                if (driver == null || !driver.Join(5000)) throw new TimeoutException("The pointer driver did not terminate.");
                if (failure != null) throw new InvalidOperationException("The controlled file drag failed.", failure);
                return effect.ToString();
            }
        }
        finally { if (priorDpi != IntPtr.Zero) SetThreadDpiAwarenessContext(priorDpi); }
    }

    public static void DragFromExplorer(IntPtr explorer, int explorerProcess, int sourceX, int sourceY,
        IntPtr target, int targetProcess, int x, int y)
    {
        IntPtr priorDpi = SetThreadDpiAwarenessContext(PerMonitorV2);
        var origin = new Point(sourceX, sourceY);
        try
        {
            if (GetForegroundWindow() != explorer || GetAsyncKeyState(1) < 0)
                throw new InvalidOperationException("Explorer does not own the foreground and an idle pointer.");
            AssertHit(origin, explorer, explorerProcess);
            AssertHit(new Point(x, y), target, targetProcess);
            if (!SetCursorPos(origin.X, origin.Y)) throw new InvalidOperationException("Cannot reach the Explorer file.");
            Mouse(LeftDown);
            try
            {
                Thread.Sleep(170);
                for (int step = 1; step <= 12; step++)
                {
                    int nextX = origin.X + (x - origin.X) * step / 12;
                    int nextY = origin.Y + (y - origin.Y) * step / 12;
                    if (!SetCursorPos(nextX, nextY))
                        throw new InvalidOperationException("Unable to move the item dragged from Explorer.");
                    Thread.Sleep(60);
                }
                Thread.Sleep(450);
                AssertHit(new Point(x, y), target, targetProcess);
            }
            catch
            {
                SetCursorPos(origin.X, origin.Y);
                throw;
            }
            finally { Mouse(LeftUp); }
        }
        finally { if (priorDpi != IntPtr.Zero) SetThreadDpiAwarenessContext(priorDpi); }
    }

    private static DragDropEffects DragShellFile(IntPtr window, string file, ManualResetEventSlim dragging,
        ManualResetEventSlim cancel)
    {
        Marshal.ThrowExceptionForHR(OleInitialize(IntPtr.Zero));
        IntPtr folder = IntPtr.Zero;
        IntPtr item = IntPtr.Zero;
        IntPtr data = IntPtr.Zero;
        try
        {
            uint ignored;
            Marshal.ThrowExceptionForHR(SHParseDisplayName(Path.GetDirectoryName(file), IntPtr.Zero, out folder, 0, out ignored));
            Marshal.ThrowExceptionForHR(SHParseDisplayName(file, IntPtr.Zero, out item, 0, out ignored));
            var iid = typeof(System.Runtime.InteropServices.ComTypes.IDataObject).GUID;
            Marshal.ThrowExceptionForHR(SHCreateDataObject(folder, 1, new[] { ILFindLastID(item) }, IntPtr.Zero, ref iid, out data));
            var source = new OleDropSource(cancel);
            uint effect;
            dragging.Set();
            Marshal.ThrowExceptionForHR(SHDoDragDrop(window, data, source, CopyEffect, out effect));
            return (DragDropEffects)effect;
        }
        finally
        {
            if (data != IntPtr.Zero) Marshal.Release(data);
            if (item != IntPtr.Zero) Marshal.FreeCoTaskMem(item);
            if (folder != IntPtr.Zero) Marshal.FreeCoTaskMem(folder);
            OleUninitialize();
        }
    }

    private static void Drag(Point origin, IntPtr source, int sourceProcess, Point destination, IntPtr target,
        int targetProcess, ManualResetEventSlim dragging, ManualResetEventSlim cancel)
    {
        AssertHit(origin, source, sourceProcess);
        AssertHit(destination, target, targetProcess);
        if ((GetAsyncKeyState(1) < 0) || !SetCursorPos(origin.X, origin.Y))
            throw new InvalidOperationException("The pointer was unavailable before starting the drag.");
        Mouse(LeftDown);
        try
        {
            if (!dragging.Wait(4000)) throw new TimeoutException("The file source did not receive mouse down.");
            for (int step = 1; step <= 12; step++)
            {
                int x = origin.X + (destination.X - origin.X) * step / 12;
                int y = origin.Y + (destination.Y - origin.Y) * step / 12;
                if (!SetCursorPos(x, y)) throw new InvalidOperationException("Unable to move the dragged file.");
                Thread.Sleep(55);
            }
            Thread.Sleep(300);
            AssertHit(destination, target, targetProcess);
        }
        catch
        {
            // Make OLE cancel before releasing if the destination failed verification.
            cancel.Set();
            SetCursorPos(origin.X, origin.Y);
            throw;
        }
        finally { Mouse(LeftUp); }
    }

    private static void AssertHit(Point point, IntPtr expected, int process)
    {
        IntPtr hit = WindowFromPoint(new WinPoint { X = point.X, Y = point.Y });
        uint actualProcess;
        GetWindowThreadProcessId(hit, out actualProcess);
        if (actualProcess != (uint)process || GetAncestor(hit, GaRoot) != expected)
            throw new InvalidOperationException("The source or destination is no longer the verified HWND under the pointer.");
    }

    private static void Mouse(uint flags)
    {
        var packets = new[] { new MouseEvent { Packet = new MousePacket { Flags = flags } } };
        if (SendInput(1, packets, Marshal.SizeOf(typeof(MouseEvent))) != 1)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SendInput did not deliver the mouse packet.");
    }
}
