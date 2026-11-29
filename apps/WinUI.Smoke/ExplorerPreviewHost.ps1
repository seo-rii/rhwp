Add-Type -AssemblyName System.Drawing, System.Windows.Forms
Add-Type -ReferencedAssemblies System.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

public static class RhwpExplorerPreviewProbe {
    static readonly Guid Handler = new Guid("E9B092C1-CAFB-4F07-8F2E-9058990E8526");
    const string PreviewInterface = "8895B1C6-B41F-4C1C-A562-0D564250836F";

    [StructLayout(LayoutKind.Sequential)] struct Rect {
        public int Left, Top, Right, Bottom;
        public Rect(int x, int y, int w, int h) { Left=x; Top=y; Right=x+w; Bottom=y+h; }
    }
    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem { [PreserveSig] int BindToHandler(IntPtr context, ref Guid kind, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IQueryAssociations result); }
    [ComImport, Guid("C46CA590-3C3F-11D2-BEE6-0000F805CA57"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IQueryAssociations {
        [PreserveSig] int Init(uint flags, [MarshalAs(UnmanagedType.LPWStr)] string assoc, IntPtr key, IntPtr window);
        [PreserveSig] int GetString(uint flags, uint field, [MarshalAs(UnmanagedType.LPWStr)] string extra,
            [Out,MarshalAs(UnmanagedType.LPWStr)] StringBuilder value, ref uint length);
    }
    [ComImport, Guid("B824B49D-22AC-4161-AC8A-9916E8FA3F7F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IInitializeWithStream { void Initialize([MarshalAs(UnmanagedType.Interface)] IStream input, uint mode); }
    [ComImport, Guid(PreviewInterface), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPreviewHandler {
        void SetWindow(IntPtr parent, ref Rect rectangle);
        void SetRect(ref Rect rectangle);
        void DoPreview();
        void Unload();
        void SetFocus();
        void QueryFocus(out IntPtr focused);
        [PreserveSig] int TranslateAccelerator(IntPtr message);
    }
    [ComImport, Guid("00000114-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IOleWindow { [PreserveSig] int GetWindow(out IntPtr child); }

    [DllImport("shell32",CharSet=CharSet.Unicode,ExactSpelling=true)] static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);
    [DllImport("shell32")] static extern void SHChangeNotify(uint change, uint flags, IntPtr a, IntPtr b);
    [DllImport("ole32")] static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context, ref Guid iid, out IntPtr instance);
    [DllImport("ole32")] static extern int CoGetTreatAsClass(ref Guid original,out Guid replacement);
    [DllImport("shlwapi",CharSet=CharSet.Unicode,ExactSpelling=true)] static extern int SHCreateStreamOnFileEx(string path, uint mode, uint attributes, bool create, IntPtr template, out IStream stream);
    [DllImport("user32")] static extern bool IsWindow(IntPtr child);
    [DllImport("user32")] static extern bool IsChild(IntPtr parent, IntPtr child);
    [DllImport("user32")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32")] static extern bool GetClientRect(IntPtr window, out Rect rectangle);
    [DllImport("user32")] static extern bool ClientToScreen(IntPtr window, ref Point p);
    [DllImport("user32")] static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] public static extern bool SetForegroundWindow(IntPtr window);
    delegate bool ChildCallback(IntPtr window, IntPtr param);
    [DllImport("user32")] static extern bool EnumChildWindows(IntPtr window, ChildCallback callback, IntPtr param);
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder name, int count);
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr window, uint msg, UIntPtr capacity, StringBuilder text, uint flags, uint milliseconds, out IntPtr result);
    [DllImport("kernel32",SetLastError=true)] static extern IntPtr OpenProcess(uint access,bool inherit,int pid);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("advapi32",SetLastError=true)] static extern bool OpenProcessToken(IntPtr process,uint access,out IntPtr token);
    [DllImport("advapi32",SetLastError=true)] static extern bool GetTokenInformation(IntPtr token,int kind,IntPtr buffer,int length,out int needed);
    [DllImport("advapi32")] static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("advapi32")] static extern IntPtr GetSidSubAuthority(IntPtr sid,uint index);

    public static string IntegrityLevel(int pid) {
        IntPtr process=OpenProcess(0x1000,false,pid),token=IntPtr.Zero,buffer=IntPtr.Zero;
        try {
            if(process==IntPtr.Zero || !OpenProcessToken(process,8,out token))return "unavailable (Win32 "+Marshal.GetLastWin32Error()+")";
            int length;GetTokenInformation(token,25,IntPtr.Zero,0,out length); // TokenIntegrityLevel
            if(length<=0||length>65536)return "unavailable (Win32 "+Marshal.GetLastWin32Error()+")";
            buffer=Marshal.AllocHGlobal(length);
            if(!GetTokenInformation(token,25,buffer,length,out length))return "unavailable (Win32 "+Marshal.GetLastWin32Error()+")";
            IntPtr sid=Marshal.ReadIntPtr(buffer); byte count=Marshal.ReadByte(GetSidSubAuthorityCount(sid));
            if(count==0)return "unavailable";
            return "S-1-16-"+Marshal.ReadInt32(GetSidSubAuthority(sid,(uint)(count-1)));
        } finally {
            if(buffer!=IntPtr.Zero)Marshal.FreeHGlobal(buffer);
            if(token!=IntPtr.Zero)CloseHandle(token);
            if(process!=IntPtr.Zero)CloseHandle(process);
        }
    }

    public static bool Foreground(IntPtr window) { return GetForegroundWindow()==window; }
    public static void NotifyAssociations() { SHChangeNotify(0x08000000,0x1000,IntPtr.Zero,IntPtr.Zero); }
    public static string VerifyAlias(string aliasId, string targetId) {
        Guid alias=new Guid(aliasId),target; int hr=CoGetTreatAsClass(ref alias,out target);
        if(hr!=0 || target!=new Guid(targetId)) return String.Format("TreatAs 0x{0:X8}, target {1:B}",hr,target);
        Guid iid=new Guid(PreviewInterface); IntPtr instance;
        hr=CoCreateInstance(ref alias,IntPtr.Zero,5,ref iid,out instance);
        if(hr!=0 || instance==IntPtr.Zero) return String.Format("IPreviewHandler activation 0x{0:X8}",hr);
        Marshal.Release(instance); return "verified";
    }

    // Ask the Shell for this actual file's association array, including its extension and ProgID.
    public static string Resolve(string path) { return AssociationString(path,16,"{"+PreviewInterface+"}"); }
    public static string ResolveProgId(string path) { return AssociationString(path,20,null); }
    static string AssociationString(string path, uint field, string extra) {
        IShellItem item=null; IQueryAssociations associations=null;
        try {
            Guid iid=typeof(IShellItem).GUID;
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path,IntPtr.Zero,ref iid,out item));
            Guid array=new Guid("BEA9EF17-82F1-4F60-9284-4F8DB75C3BE9"); iid=typeof(IQueryAssociations).GUID;
            Marshal.ThrowExceptionForHR(item.BindToHandler(IntPtr.Zero,ref array,ref iid,out associations));
            var text=new StringBuilder(512); uint size=(uint)text.Capacity;
            int hr=associations.GetString(0,field,extra,text,ref size); // ASSOCSTR_SHELLEXTENSION or ASSOCSTR_PROGID
            return hr==0 ? text.ToString() : String.Format("HRESULT 0x{0:X8}",hr);
        } finally {
            if (associations!=null) Marshal.FinalReleaseComObject(associations);
            if (item!=null) Marshal.FinalReleaseComObject(item);
        }
    }
    public sealed class Frame {
        public int Width, Height, DarkSamples, LightSamples, InkRows, InkColumns;
        public string Signature;
        public bool ShowsPage { get { return DarkSamples>=12 && LightSamples>=40 && InkRows>=4 && InkColumns>=6; } }
    }
    public sealed class DocumentProof {
        public string Extension, Server, ServerIntegrity; public int ServerPid; public Frame Initial, Resized; public bool WindowDestroyed;
        public long InitialStreamOffset, ReleasedStreamOffset; public bool CloneSupported;
    }
    static long StreamOffset(IStream stream) {
        IntPtr p=Marshal.AllocHGlobal(sizeof(long));
        try {stream.Seek(0,1,p);return Marshal.ReadInt64(p);} finally {Marshal.FreeHGlobal(p);}
    }
    static Frame Capture(IntPtr window) {
        Rect r; var top=new Point(0,0);
        if (!IsWindowVisible(window)||!GetClientRect(window,out r)||r.Right<64||r.Bottom<64||!ClientToScreen(window,ref top)) return null;
        Rectangle bounds=new Rectangle(top.X,top.Y,r.Right,r.Bottom);
        if (!SystemInformation.VirtualScreen.Contains(bounds)) return null;
        foreach (Point p in new Point[]{new Point(top.X+6,top.Y+6),new Point(top.X+r.Right/2,top.Y+r.Bottom/2),new Point(top.X+r.Right-7,top.Y+r.Bottom-7)}) {
            IntPtr hit=WindowFromPoint(p); if (hit!=window && !IsChild(window,hit)) return null;
        }
        var f=new Frame{Width=r.Right,Height=r.Bottom};
        var cols=new HashSet<int>(); var rows=new HashSet<int>(); byte[] values=new byte[128*128];
        using (var b=new Bitmap(r.Right,r.Bottom)) {
            using (var g=Graphics.FromImage(b)) g.CopyFromScreen(top,Point.Empty,b.Size);
            for (int y=0;y<128;y++) for (int x=0;x<128;x++) {
                Color c=b.GetPixel((2*x+1)*b.Width/256,(2*y+1)*b.Height/256);
                int light=(77*c.R+150*c.G+29*c.B)>>8; values[y*128+x]=(byte)(light>>4);
                if (light<192) {
                    f.DarkSamples++;
                    // The fitted paper can be narrower than the HWND. Exclude the gutters and a
                    // single loading/error caption when checking for ink spread through the page.
                    if(x>=32 && x<96 && y>=10 && y<118) {rows.Add(y/8);cols.Add(x/4);}
                }
                if (light>=245) f.LightSamples++;
            }
        }
        f.InkColumns=cols.Count; f.InkRows=rows.Count;
        using (var sha=SHA256.Create()) f.Signature=BitConverter.ToString(sha.ComputeHash(values)).Replace("-","");
        return f;
    }
    static void Pump() { Application.DoEvents(); Thread.Sleep(80); }
    static Frame WaitForPage(Func<IntPtr> locate, int width, int height, string oldSignature, int seconds) {
        Frame last=null, previous=null; IntPtr previousPane=IntPtr.Zero; var timer=Stopwatch.StartNew();
        do {
            Pump(); IntPtr pane=locate(); Frame frame=pane==IntPtr.Zero ? null : Capture(pane);
            if(frame!=null) last=frame;
            if(frame!=null && frame.ShowsPage && (width==0 || (frame.Width==width && frame.Height==height)) &&
                frame.Signature!=oldSignature && previous!=null && previousPane==pane && previous.Signature==frame.Signature) return frame;
            previous=frame;previousPane=pane;
        } while(timer.Elapsed.TotalSeconds<seconds);
        throw new InvalidOperationException(last==null ? "The preview HWND was not visible and unobstructed." :
            String.Format("No stable document pixels in {0}x{1}: dark={2}, light={3}, rows={4}, columns={5}.",last.Width,last.Height,last.DarkSamples,last.LightSamples,last.InkRows,last.InkColumns));
    }
    static string ProcessName(IntPtr window,out int pid) {
        uint value;GetWindowThreadProcessId(window,out value);pid=(int)value;
        using(var process=Process.GetProcessById(pid)) return process.ProcessName;
    }
    public static DocumentProof[] Run(string hwp,string hwpx) {
        if(Thread.CurrentThread.GetApartmentState()!=ApartmentState.STA) throw new InvalidOperationException("Preview acceptance needs an STA.");
        var proofs=new List<DocumentProof>();
        using(var form=new Form()) {
            form.StartPosition=FormStartPosition.Manual; form.Location=new Point(24,48);
            form.ClientSize=new Size(426,450); form.FormBorderStyle=FormBorderStyle.FixedToolWindow;
            form.ShowInTaskbar=false; form.TopMost=true; form.Text="RHWP preview acceptance"; form.Show(); Application.DoEvents();
            Guid cls=Handler; Guid iid=new Guid("00000000-0000-0000-C000-000000000046"); IntPtr result;
            Marshal.ThrowExceptionForHR(CoCreateInstance(ref cls,IntPtr.Zero,4,ref iid,out result)); // CLSCTX_LOCAL_SERVER
            object obj;try { obj=Marshal.GetObjectForIUnknown(result); } finally { Marshal.Release(result); }
            try {
                var handler=(IPreviewHandler)obj; var window=(IOleWindow)obj;
                foreach(string file in new string[]{hwp,hwpx}) {
                    IStream stream; Marshal.ThrowExceptionForHR(SHCreateStreamOnFileEx(file,0x20,0,false,IntPtr.Zero,out stream));
                    IntPtr child=IntPtr.Zero; var proof=new DocumentProof{Extension=System.IO.Path.GetExtension(file)};
                    bool initialized=false;
                    try {
                        if(proofs.Count!=0) {
                            // Explorer can inspect a file header before it offers its IStream to the handler.
                            byte[] header=new byte[16];stream.Read(header,header.Length,IntPtr.Zero);
                            if(header[0]!=0x50||header[1]!=0x4B)throw new InvalidOperationException("The HWPX fixture is not ZIP content.");
                        }
                        proof.InitialStreamOffset=StreamOffset(stream);
                        if(proof.InitialStreamOffset!=(proofs.Count==0 ? 0 : 16))throw new InvalidOperationException("Unexpected input IStream offset.");
                        try {
                            IStream clone;stream.Clone(out clone);
                            if(clone!=null) {proof.CloneSupported=true;Marshal.ReleaseComObject(clone);}
                        } catch(COMException) { /* A seekable input need not implement Clone. */ }
                        ((IInitializeWithStream)obj).Initialize(stream,0);initialized=true;
                        var area=new Rect(9,11,388,422); handler.SetWindow(form.Handle,ref area); handler.DoPreview();
                        Marshal.ThrowExceptionForHR(window.GetWindow(out child));
                        if(child==IntPtr.Zero||!IsChild(form.Handle,child))throw new InvalidOperationException("The COM preview did not create a child of its supplied HWND.");
                        proof.Server=ProcessName(child,out proof.ServerPid);
                        proof.ServerIntegrity=IntegrityLevel(proof.ServerPid);
                        if(!proof.Server.Equals("prevhost",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Unexpected preview surrogate: "+proof.Server);
                        proof.Initial=WaitForPage(delegate {return child;},388,422,proofs.Count==0 ? null : proofs[0].Initial.Signature,22);
                        area=new Rect(13,17,301,332);handler.SetRect(ref area);
                        proof.Resized=WaitForPage(delegate {return child;},301,332,null,14);
                    } finally {
                        try {
                            if(initialized) handler.Unload();
                            proof.ReleasedStreamOffset=StreamOffset(stream);
                        } finally { Marshal.FinalReleaseComObject(stream); }
                    }
                    if(proof.CloneSupported && proof.InitialStreamOffset!=proof.ReleasedStreamOffset)
                        throw new InvalidOperationException("The provider changed the source position of a clonable IStream.");
                    var deadline=Stopwatch.StartNew();while(IsWindow(child)&&deadline.ElapsedMilliseconds<2500)Pump();
                    proof.WindowDestroyed=!IsWindow(child);
                    if(!proof.WindowDestroyed)throw new InvalidOperationException("Unload retained the preview HWND.");
                    proofs.Add(proof);
                }
            } finally { Marshal.FinalReleaseComObject(obj); }
        }
        return proofs.ToArray();
    }
    // Explorer can share a process across windows. Identify only the RHWP control below this folder HWND.
    public static IntPtr FindExplorerPane(IntPtr folder) {
        IntPtr found=IntPtr.Zero;
        EnumChildWindows(folder,delegate(IntPtr hwnd,IntPtr ignored) {
            var name=new StringBuilder(80);
            if(!IsWindowVisible(hwnd)||GetClassName(hwnd,name,name.Capacity)==0||!name.ToString().Equals("Static",StringComparison.OrdinalIgnoreCase))return true;
            try {
                int pid;if(!ProcessName(hwnd,out pid).Equals("prevhost",StringComparison.OrdinalIgnoreCase))return true;
            } catch(ArgumentException){return true;}
            var title=new StringBuilder(100);IntPtr len;
            if(SendMessageTimeout(hwnd,0x000D,(UIntPtr)(uint)title.Capacity,title,2,200,out len)!=IntPtr.Zero && title.ToString()=="rhwp 문서 미리보기") {found=hwnd;return false;}
            return true;
        },IntPtr.Zero);
        return found;
    }
    public static Frame ExplorerFrame(IntPtr folder,string previous) {
        return WaitForPage(delegate { return FindExplorerPane(folder); },0,0,previous,10);
    }
}
'@
