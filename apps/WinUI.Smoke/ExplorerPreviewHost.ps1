Add-Type -AssemblyName System.Drawing, System.Windows.Forms
Add-Type -ReferencedAssemblies System.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.ExceptionServices;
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
    interface IInitializeWithStream { [PreserveSig] int Initialize([MarshalAs(UnmanagedType.Interface)] IStream input, uint mode); }
    [ComImport, Guid(PreviewInterface), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPreviewHandler {
        [PreserveSig] int SetWindow(IntPtr parent, ref Rect rectangle);
        [PreserveSig] int SetRect(ref Rect rectangle);
        [PreserveSig] int DoPreview();
        [PreserveSig] int Unload();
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
    [DllImport("user32")] static extern IntPtr GetAncestor(IntPtr window,uint flags);
    [DllImport("user32")] static extern bool ScreenToClient(IntPtr window,ref Point point);
    [DllImport("user32")] static extern IntPtr ChildWindowFromPointEx(IntPtr parent,Point clientPoint,uint flags);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] public static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32",EntryPoint="SendMessageTimeoutW",SetLastError=true)]
    static extern IntPtr PrintClientMessage(IntPtr window,uint message,IntPtr dc,IntPtr options,uint flags,uint milliseconds,out IntPtr result);
    [DllImport("user32",SetLastError=true)] static extern bool PrintWindow(IntPtr window,IntPtr dc,uint flags);
    [DllImport("user32",SetLastError=true)] static extern bool SetWindowPos(IntPtr window,IntPtr after,int x,int y,int width,int height,uint flags);
    delegate bool ChildCallback(IntPtr window, IntPtr param);
    [DllImport("user32")] static extern bool EnumChildWindows(IntPtr window, ChildCallback callback, IntPtr param);
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder name, int count);
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr window, uint msg, UIntPtr capacity, StringBuilder text, uint flags, uint milliseconds, out IntPtr result);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32",SetLastError=true)] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32",SetLastError=true)] static extern bool SetThreadDesktop(IntPtr desktop);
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
    [ComImport, Guid("F676C15D-596A-4CE2-8234-33996F445DB1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IThumbnailCache {
        [PreserveSig] int GetThumbnail(IShellItem item, uint edge, uint flags, out ISharedBitmap bitmap, out uint cacheFlags, out Guid id);
    }
    [ComImport, Guid("091162A4-BC96-411F-AAE8-C5122CD03363"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISharedBitmap { [PreserveSig] int GetSharedBitmap(out IntPtr bitmap); }
    [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory { [PreserveSig] int GetImage(Size size,uint flags,out IntPtr bitmap); }
    [DllImport("gdi32")] static extern bool DeleteObject(IntPtr handle);

    [ComImport, Guid("E357FCCD-A995-4576-B01F-234630154E96"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IThumbnailProvider { [PreserveSig] int GetThumbnail(uint edge,out IntPtr bitmap,out uint alpha); }

    public sealed class ThumbnailProof {
        public string Provider, Extension, RegisteredServer, CacheServer;
        public Frame RegisteredProvider, Extracted, ShellImage;
        public List<Operation> Operations=new List<Operation>();
    }
    public static ThumbnailProof LastThumbnail { get; private set; }

    static void ThumbnailCheck(ThumbnailProof proof,string name,Func<int> call) {
        var op=new Operation {Name=name,Status="running"};proof.Operations.Add(op);
        try {
            int hr=call();op.HResult=String.Format("0x{0:X8}",hr);
            if(hr<0)throw new COMException(name+" failed ("+op.HResult+").",hr);
            op.Status="passed";
        } catch(Exception ex) {
            op.Status="failed";op.HResult=String.Format("0x{0:X8}",ex.HResult);op.Exception=ex.ToString();throw;
        }
    }
    static object ThumbnailActivate(ThumbnailProof proof,Guid clsid,Guid iid,string name) {
        IntPtr raw=IntPtr.Zero;
        try {
            ThumbnailCheck(proof,name,delegate {return CoCreateInstance(ref clsid,IntPtr.Zero,1,ref iid,out raw);});
            return Marshal.GetObjectForIUnknown(raw);
        } finally {if(raw!=IntPtr.Zero)Marshal.Release(raw);}
    }
    static string RegisteredInprocServer(Guid clsid) {
        using(var key=Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"CLSID\"+clsid.ToString("B")+@"\InprocServer32"))
            return key==null ? null : key.GetValue("") as string;
    }
    public static ThumbnailProof Thumbnail(string file) {
        const int edge=256;
        const uint forceExtraction=4, thumbnailOnly=8;
        Guid providerClass=new Guid("6B75C145-6A40-41F3-9E0A-17FB3A2B25B5");
        Guid cacheClass=new Guid("50EF4544-AC9F-4A8E-B21B-8A26180DB13F");
        var result=new ThumbnailProof {Extension=System.IO.Path.GetExtension(file),
            Provider=AssociationString(file,16,"{E357FCCD-A995-4576-B01F-234630154E96}"),
            RegisteredServer=RegisteredInprocServer(providerClass),CacheServer=RegisteredInprocServer(cacheClass)};
        LastThumbnail=result;
        if(!String.Equals(result.Provider,providerClass.ToString("B"),StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The selected file resolves to another thumbnail provider: "+result.Provider);
        IShellItem item=null; ISharedBitmap shared=null; IThumbnailCache cache=null; IThumbnailProvider provider=null;
        IStream stream=null; IntPtr registeredImage=IntPtr.Zero,image=IntPtr.Zero;
        try {
            Guid iid=typeof(IShellItem).GUID;
            ThumbnailCheck(result,"SHCreateItemFromParsingName",delegate {return SHCreateItemFromParsingName(file,IntPtr.Zero,ref iid,out item);});
            provider=(IThumbnailProvider)ThumbnailActivate(result,providerClass,typeof(IThumbnailProvider).GUID,
                "registered IThumbnailProvider CoCreateInstance CLSCTX_INPROC_SERVER");
            ThumbnailCheck(result,"SHCreateStreamOnFileEx",delegate {return SHCreateStreamOnFileEx(file,0x20,0,false,IntPtr.Zero,out stream);});
            ThumbnailCheck(result,"IInitializeWithStream.Initialize",delegate {return ((IInitializeWithStream)provider).Initialize(stream,0);});
            uint alpha=0;
            ThumbnailCheck(result,"registered IThumbnailProvider.GetThumbnail",delegate {return provider.GetThumbnail(edge,out registeredImage,out alpha);});
            using(var bitmap=Image.FromHbitmap(registeredImage))
                result.RegisteredProvider=Measure(bitmap,IntPtr.Zero,"registered IThumbnailProvider",false);
            ThumbnailCheck(result,"IShellItemImageFactory.GetImage thumbnail only",delegate {
                return ((IShellItemImageFactory)item).GetImage(new Size(edge,edge),thumbnailOnly,out image);
            });
            using(var bitmap=Image.FromHbitmap(image))
                result.ShellImage=Measure(bitmap,IntPtr.Zero,"IShellItemImageFactory thumbnail only",false);
            cache=(IThumbnailCache)ThumbnailActivate(result,cacheClass,typeof(IThumbnailCache).GUID,
                "LocalThumbnailCache CoCreateInstance CLSCTX_INPROC_SERVER");
            uint flags=0; Guid id=Guid.Empty; IntPtr bits=IntPtr.Zero;
            ThumbnailCheck(result,"IThumbnailCache.GetThumbnail forced extraction",delegate {
                return cache.GetThumbnail(item,edge,forceExtraction,out shared,out flags,out id);
            });
            ThumbnailCheck(result,"ISharedBitmap.GetSharedBitmap",delegate {return shared.GetSharedBitmap(out bits);});
            using(var bitmap=Image.FromHbitmap(bits))
                result.Extracted=Measure(bitmap,IntPtr.Zero,"IThumbnailCache forced extraction",false);
            if(!result.RegisteredProvider.ShowsPage || !result.Extracted.ShowsPage || !result.ShellImage.ShowsPage)
                throw new InvalidOperationException("Windows returned a thumbnail without document ink for "+result.Extension);
            return result;
        } finally {
            if(registeredImage!=IntPtr.Zero)DeleteObject(registeredImage);
            if(image!=IntPtr.Zero)DeleteObject(image);
            if(shared!=null)Marshal.FinalReleaseComObject(shared);
            if(cache!=null)Marshal.FinalReleaseComObject(cache);
            if(provider!=null)Marshal.FinalReleaseComObject(provider);
            if(stream!=null)Marshal.FinalReleaseComObject(stream);
            if(item!=null)Marshal.FinalReleaseComObject(item);
        }
    }
    public sealed class Frame {
        public int Width, Height, DarkSamples, LightSamples, InkRows, InkColumns, SentinelPixels;
        public string Signature, Source;
        public long Window;
        public double? SimilarityToFirstSize, SimilarityToPreviousDocument;
        public double? SimilarityToRegisteredPage, SimilarityToOtherRegisteredPage;
        internal double[] InkMap=new double[8*12];
        public bool ShowsPage { get { return SentinelPixels==0 && DarkSamples>=12 && LightSamples>=40 && InkRows>=4 && InkColumns>=6; } }
        internal double Similarity(Frame other) {
            double product=0,a=0,b=0;
            for(int i=0;i<InkMap.Length;i++) {
                double x=InkMap[i],y=other.InkMap[i];product+=x*y;a+=x*x;b+=y*y;
            }
            return a==0 || b==0 ? 0 : product/Math.Sqrt(a*b);
        }
    }
    public sealed class CaptureAttempts {
        public int DesktopSamples, WitnessSamples, PrintWindowSamples, HostPrintSamples, InProcessSamples;
        public string LastDesktopIssue, LastWitnessIssue, LastPrintIssue, LastHostPrintIssue;
        public List<string> OwnedFormPlacements=new List<string>();
    }
    public sealed class DocumentProof {
        public string Extension, Server, ServerIntegrity; public int ServerPid; public Frame Initial, Resized; public bool WindowDestroyed;
        public CaptureAttempts InitialAttempts=new CaptureAttempts(), ResizedAttempts=new CaptureAttempts();
        public string LoadedServerPath; public long PreviewWindow;
        public string InitialClientSize, ResizedClientSize;
        public long InitialStreamOffset, ReleasedStreamOffset; public bool CloneSupported;
        public bool LifecyclePassed, Passed; public string PixelStatus, HandlerUse; public List<Operation> Operations=new List<Operation>();
    }
    public sealed class Operation { public string Name, Status, HResult, Exception; }
    public static DocumentProof[] LastRun { get; private set; }
    public static DocumentProof[] LastInProcess { get; private set; }
    public static string CaptureMode { get; private set; }
    static void Record(DocumentProof doc,string name,Action<Operation> action) {
        var op=new Operation{Name=name,Status="running"};doc.Operations.Add(op);
        try {action(op); if(op.Status=="running")op.Status="passed";}
        catch(Exception ex) {op.Status="failed";op.HResult=String.Format("0x{0:X8}",ex.HResult);op.Exception=ex.ToString();throw;}
    }
    static void CheckHr(DocumentProof doc,string name,Func<int> call) {
        Record(doc,name,delegate(Operation op) {
            int hr=call();op.HResult=String.Format("0x{0:X8}",hr);Marshal.ThrowExceptionForHR(hr);
        });
    }
    static void Cleanup(Action action,ref ExceptionDispatchInfo first) {
        try {action();} catch(Exception ex) {if(first==null)first=ExceptionDispatchInfo.Capture(ex);}
    }
    static bool OptionalClone(IStream stream,Operation op) {
        IStream clone;
        try {stream.Clone(out clone);}
        catch(Exception ex) {
            // The CLR maps E_NOTIMPL to NotImplementedException, not COMException.
            if(ex.HResult!=unchecked((int)0x80004001))throw;
            op.Status="unsupported";op.HResult="0x80004001";op.Exception=ex.ToString();return false;
        }
        if(clone==null)throw new InvalidOperationException("IStream.Clone succeeded without an interface.");
        Marshal.ReleaseComObject(clone);return true;
    }
    static long StreamOffset(IStream stream) {
        IntPtr p=Marshal.AllocHGlobal(sizeof(long));
        try {stream.Seek(0,1,p);return Marshal.ReadInt64(p);} finally {Marshal.FreeHGlobal(p);}
    }
    static string captureIssue;
    static bool FrontAt(IntPtr expected,Point screen) {
        IntPtr root=GetAncestor(expected,2),hit=WindowFromPoint(screen);
        if(root==IntPtr.Zero||hit==IntPtr.Zero||GetAncestor(hit,2)!=root) {
            captureIssue=String.Format("Point {0} hit HWND {1}, outside expected root {2}.",screen,hit,root);return false;
        }
        // WindowFromPoint skips a static text HWND. Walk actual child z-order,
        // including transparent controls, after verifying the top-level owner.
        IntPtr parent=root;
        for(int depth=0;depth<128;depth++) {
            Point client=screen; Rect r;
            if(!ScreenToClient(parent,ref client)||!GetClientRect(parent,out r)||
                client.X<r.Left||client.X>=r.Right||client.Y<r.Top||client.Y>=r.Bottom) break;
            IntPtr child=ChildWindowFromPointEx(parent,client,1); // CWP_SKIPINVISIBLE
            if(child==parent && parent==expected)return true;
            if(child==IntPtr.Zero||child==parent||(child!=expected&&!IsChild(child,expected))) {
                captureIssue=String.Format("Point {0} is fronted by child {1} of {2}; expected {3}.",screen,child,parent,expected);return false;
            }
            parent=child;
        }
        captureIssue=String.Format("No visible z-order path from {0} to {1} at {2}.",root,expected,screen);return false;
    }
    static readonly Color Sentinel=Color.FromArgb(221,17,203);
    static Frame Measure(Bitmap bitmap,IntPtr window,string source,bool sentinel) {
        int w=bitmap.Width,h=bitmap.Height;
        var bytes=new byte[checked(w*h*4)];
        var data=bitmap.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,PixelFormat.Format32bppRgb);
        try {
            for(int row=0;row<h;row++) Marshal.Copy(IntPtr.Add(data.Scan0,row*data.Stride),bytes,row*w*4,w*4);
        } finally {bitmap.UnlockBits(data);}
        return MeasurePixels(bytes,w,h,window,source,sentinel);
    }
    static Frame MeasurePixels(byte[] bytes,int w,int h,IntPtr window,string source,bool sentinel) {
        var f=new Frame{Width=w,Height=h,Source=source,Window=window.ToInt64()};
        // A fine stroke can fall between sample points after GDI fits the page to
        // the new client size. Sum every pixel's ink within each normalized cell.
        int[] columns=new int[w];
        for(int x=0;x<w;x++)columns[x]=(2*x+1)*8/w-4;
        for(int y=0;y<h;y++) {
            int row=(2*y+1)*8/h-2;
            for(int x=0,i=y*w*4;x<w;x++,i+=4) {
                if(sentinel && bytes[i]==Sentinel.B && bytes[i+1]==Sentinel.G && bytes[i+2]==Sentinel.R)f.SentinelPixels++;
                int column=columns[x];
                if(row<0 || row>=12 || column<0 || column>=8)continue;
                int light=(77*bytes[i+2]+150*bytes[i+1]+29*bytes[i])>>8;
                f.InkMap[row*8+column]+=Math.Max(0,240-light);
            }
        }
        var cols=new HashSet<int>();var rows=new HashSet<int>();var values=new byte[128*128];
        for(int y=0;y<128;y++) for(int x=0;x<128;x++) {
            int i=4*(((2*y+1)*h/256)*w+(2*x+1)*w/256);
            int light=(77*bytes[i+2]+150*bytes[i+1]+29*bytes[i])>>8;
            values[y*128+x]=(byte)(light>>4);
            if(light<192) {
                f.DarkSamples++;
                // Ignore the gutters and the single line used for loading/error status.
                if(x>=32 && x<96 && y>=10 && y<118) {rows.Add(y/8);cols.Add(x/4);}
            }
            if(light>=245)f.LightSamples++;
        }
        f.InkColumns=cols.Count;f.InkRows=rows.Count;
        using(var sha=SHA256.Create())f.Signature=BitConverter.ToString(sha.ComputeHash(values)).Replace("-","");
        return f;
    }
    static Frame DesktopFrame(IntPtr window,Size size) {
        var top=new Point(0,0);
        if(!ClientToScreen(window,ref top)) {captureIssue="The preview has no screen coordinates.";return null;}
        var bounds=new Rectangle(top,size);
        if(!SystemInformation.VirtualScreen.Contains(bounds)) {captureIssue="Client bounds outside the screen: "+bounds;return null;}
        // Check the visible z-order both before and after reading the desktop.
        using(var bmp=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppRgb)) {
            for(int pass=0;pass<2;pass++) {
                foreach(int x in new int[]{6,size.Width/2,size.Width-7}) foreach(int y in new int[]{6,size.Height/2,size.Height-7})
                    if(!FrontAt(window,new Point(top.X+x,top.Y+y)))return null;
                if(pass==0) {
                    try {using(var g=Graphics.FromImage(bmp))g.CopyFromScreen(top,Point.Empty,size);}
                    catch(ExternalException ex) {captureIssue=ex.Message;return null;}
                }
            }
            return Measure(bmp,window,"desktop",false);
        }
    }
    // Win32 skips static text controls in WindowFromPoint. These four independent
    // colour pairs identify the owned host in the same bitmap as its child.
    sealed class ProbeForm : Form {
        readonly Color[] colors=new Color[8];
        readonly Rectangle[] markers=new Rectangle[8];
        internal ProbeForm() {BackColor=Sentinel; AutoScaleMode=AutoScaleMode.None;}
        internal void SetWitness(Rectangle area) {
            byte[] random=new byte[3*colors.Length];
            using(var rng=RandomNumberGenerator.Create())rng.GetBytes(random);
            for(int i=0;i<colors.Length;i++) {
                colors[i]=Color.FromArgb(32+random[3*i]%208,32+random[3*i+1]%208,32+random[3*i+2]%208);
                int corner=i/2;
                int x=(corner%2==0 ? area.Left-7 : area.Right+1)+(i%2)*3;
                int y=corner<2 ? area.Top-5 : area.Bottom+1;
                markers[i]=new Rectangle(x,y,3,3);
                if(!ClientRectangle.Contains(markers[i]))throw new InvalidOperationException("Preview witness outside host.");
            }
            Invalidate();Update();
        }
        protected override void OnPaint(PaintEventArgs e) {
            base.OnPaint(e);
            for(int i=0;i<markers.Length;i++)using(var brush=new SolidBrush(colors[i]))e.Graphics.FillRectangle(brush,markers[i]);
        }
        internal bool HasWitness(Bitmap frame) {
            for(int i=0;i<markers.Length;i++) {
                var a=frame.GetPixel(markers[i].X+1,markers[i].Y+1);var b=colors[i];
                if(Math.Abs(a.R-b.R)>3 || Math.Abs(a.G-b.G)>3 || Math.Abs(a.B-b.B)>3)return false;
            }
            return true;
        }
    }
    static Bitmap WindowBitmap(IntPtr window,Size size,bool inProcess) {
        var bmp=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppRgb);
        try {
            using(var g=Graphics.FromImage(bmp)) {
                g.Clear(Sentinel);IntPtr dc=g.GetHdc();
                try {
                    if(inProcess) {
                        uint pid;GetWindowThreadProcessId(window,out pid);
                        if(pid!=(uint)Process.GetCurrentProcess().Id)throw new InvalidOperationException("WM_PRINTCLIENT requires our own memory DC and window process.");
                        IntPtr result;
                        if(PrintClientMessage(window,0x0318,dc,new IntPtr(4),2,1500,out result)==IntPtr.Zero)
                            throw new InvalidOperationException("WM_PRINTCLIENT did not complete. Win32 "+Marshal.GetLastWin32Error()+".");
                    } else if(!PrintWindow(window,dc,1)) {
                        int code=Marshal.GetLastWin32Error();
                        throw new System.ComponentModel.Win32Exception(code,"PrintWindow(PW_CLIENTONLY) returned FALSE, last Win32 error "+code+".");
                    }
                } finally {g.ReleaseHdc(dc);}
            }
            return bmp;
        } catch {bmp.Dispose();throw;}
    }
    // PrintWindow is synchronous and may send messages back to the host STA.
    // The thread owns the bitmap and DC until the call actually returns.
    static Bitmap PrintedBitmap(IntPtr window,Size size) {
        Bitmap bitmap=null;ExceptionDispatchInfo error=null;bool abandoned=false;var gate=new object();
        IntPtr desktop=GetThreadDesktop(GetCurrentThreadId());
        if(desktop==IntPtr.Zero)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        var thread=new Thread(delegate() {
            try {
                if(!SetThreadDesktop(desktop))throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),"Cannot join the preview STA desktop for PrintWindow.");
                var result=WindowBitmap(window,size,false);
                lock(gate) {if(abandoned)result.Dispose();else bitmap=result;}
            }
            catch(Exception ex) {error=ExceptionDispatchInfo.Capture(ex);}
        });
        thread.IsBackground=true;thread.Start();
        var timer=Stopwatch.StartNew();
        while(!thread.Join(20)) {
            Application.DoEvents();
            if(timer.ElapsedMilliseconds>=2500) {
                lock(gate) {abandoned=true;if(bitmap!=null)bitmap.Dispose();}
                throw new TimeoutException("PrintWindow did not finish within 2500 ms.");
            }
        }
        if(error!=null)error.Throw();
        return bitmap;
    }
    static Rectangle ChildArea(IntPtr parent,IntPtr child,Size size) {
        Point p=Point.Empty;Rect r;
        if(!IsChild(parent,child)||!ClientToScreen(child,ref p)||!ScreenToClient(parent,ref p)||!GetClientRect(parent,out r))
            throw new InvalidOperationException("The preview is no longer inside the host.");
        var area=new Rectangle(p,size);
        if(!new Rectangle(0,0,r.Right,r.Bottom).Contains(area))throw new InvalidOperationException("Incomplete preview client in host.");
        return area;
    }
    static Frame HostFrame(ProbeForm form,IntPtr child,Size size,bool print) {
        var rect=ChildArea(form.Handle,child,size);var top=Point.Empty;
        if(!ClientToScreen(form.Handle,ref top))throw new InvalidOperationException("Cannot locate the host client.");
        var client=form.ClientSize;
        if(!print && !SystemInformation.VirtualScreen.Contains(new Rectangle(top,client)))return null;
        using(var bitmap=print ? PrintedBitmap(form.Handle,client) : new Bitmap(client.Width,client.Height,PixelFormat.Format32bppRgb)) {
            if(!print)using(var g=Graphics.FromImage(bitmap))g.CopyFromScreen(top,Point.Empty,client);
            if(!form.HasWitness(bitmap) || rect!=ChildArea(form.Handle,child,size))return null;
            using(var page=bitmap.Clone(rect,PixelFormat.Format32bppRgb))return Measure(page,child,
                print ? "PrintWindow(owned host, witnessed client crop)" : "desktop (witnessed host client crop)",true);
        }
    }
    sealed class SurfaceUnavailable : Exception {internal SurfaceUnavailable(string message):base(message){}}
    static void PlaceOwnedForm(Form form,int attempt,CaptureAttempts trace) {
        Screen[] screens=Screen.AllScreens;
        if(screens.Length==0)return;
        var area=screens[attempt%screens.Length].WorkingArea;
        int slot=attempt/screens.Length, dx=Math.Max(0,area.Width-form.Width),dy=Math.Max(0,area.Height-form.Height);
        int x=area.Left+(slot==0 ? dx/2 : slot%2==0 ? Math.Max(0,dx-8) : Math.Min(8,dx));
        int y=area.Top+(slot==0 ? dy/2 : slot%3==1 ? Math.Min(8,dy) : Math.Max(0,dy-8));
        bool moved=SetWindowPos(form.Handle,new IntPtr(-1),x,y,0,0,0x41); // HWND_TOPMOST, SWP_NOSIZE|SWP_SHOWWINDOW
        bool activated=SetForegroundWindow(form.Handle);
        trace.OwnedFormPlacements.Add(String.Format("({0},{1}) moved={2} activated={3} foreground={4}",x,y,moved,activated,GetForegroundWindow()));
    }
    static void Pump() {Application.DoEvents();Thread.Sleep(80);}
    static Frame WaitForPage(Func<IntPtr> locate,int width,int height,int seconds,
        ProbeForm owned,int serverPid,CaptureAttempts trace,Frame firstSize,Frame previousDocument,bool inProcess=false) {
        Frame last=null,previous=null;IntPtr previousPane=IntPtr.Zero;var timer=Stopwatch.StartNew();
        long moveAt=0;bool printChild=true,printHost=true,observedSize=false;
        do {
            if(owned!=null && !inProcess && trace.OwnedFormPlacements.Count<5 && timer.ElapsedMilliseconds>=moveAt &&
                (trace.DesktopSamples==0 || trace.LastDesktopIssue!=null)) {
                PlaceOwnedForm(owned,trace.OwnedFormPlacements.Count,trace);moveAt=timer.ElapsedMilliseconds+650;
            }
            Pump();IntPtr pane=locate();Rect r;Frame f=null;
            if(pane!=IntPtr.Zero && IsWindowVisible(pane) && GetClientRect(pane,out r) && r.Right>=64 && r.Bottom>=64 &&
                (width==0 || (r.Right==width && r.Bottom==height))) {
                uint pid;GetWindowThreadProcessId(pane,out pid);
                if(owned!=null && (!IsChild(owned.Handle,pane) || pid!=(uint)serverPid))throw new InvalidOperationException("The returned preview HWND changed its owner or server.");
                observedSize=true;var size=new Size(r.Right,r.Bottom);
                if(inProcess) {
                    trace.InProcessSamples++;
                    using(var bitmap=WindowBitmap(pane,size,true))f=Measure(bitmap,pane,"WM_PRINTCLIENT (registered in-process DLL)",true);
                } else {
                    trace.DesktopSamples++;
                    f=DesktopFrame(pane,size);trace.LastDesktopIssue=f==null ? captureIssue : null;
                    if(f==null && owned!=null) {
                        trace.WitnessSamples++;
                        try {f=HostFrame(owned,pane,size,false);trace.LastWitnessIssue=f==null ? "Host markers not present in desktop frame." : null;}
                        catch(ExternalException ex) {trace.LastWitnessIssue=ex.ToString();}
                        if(f==null && timer.ElapsedMilliseconds>=2200) {
                            if(printChild) {
                                trace.PrintWindowSamples++;
                                try {using(var bmp=PrintedBitmap(pane,size))f=Measure(bmp,pane,"PrintWindow(PW_CLIENTONLY)",true);}
                                catch(Exception ex) {printChild=false;trace.LastPrintIssue=ex.ToString();}
                            }
                            if((f==null || f.SentinelPixels>0) && printHost) {
                                trace.HostPrintSamples++;
                                try {
                                    var host=HostFrame(owned,pane,size,true);
                                    if(host!=null)f=host;
                                    trace.LastHostPrintIssue=host==null ? "Host markers not present in PrintWindow." :
                                        host.SentinelPixels==0 ? null : "Foreign child surface missing from the witnessed host crop.";
                                } catch(Exception ex) {printHost=false;trace.LastHostPrintIssue=ex.ToString();}
                            }
                        }
                    }
                }
            }
            // An entirely unpainted transport cannot certify the child. Partly painted,
            // blank, loading, stale or incorrect complete surfaces must fail the pixel gate.
            if(f!=null && f.Source.StartsWith("PrintWindow",StringComparison.Ordinal) && f.SentinelPixels==checked(f.Width*f.Height))f=null;
            if(f!=null) {
                last=f;
                if(firstSize!=null)f.SimilarityToFirstSize=f.Similarity(firstSize);
                if(previousDocument!=null)f.SimilarityToPreviousDocument=f.Similarity(previousDocument);
                bool samePage=firstSize==null || f.SimilarityToFirstSize>=0.87;
                bool changedPage=previousDocument==null ||
                    (f.Signature!=previousDocument.Signature && f.SimilarityToPreviousDocument<0.94);
                if(f.ShowsPage && samePage && changedPage && previous!=null &&
                    previousPane==pane && previous.Source==f.Source && previous.Signature==f.Signature)return f;
            }
            previous=f;previousPane=pane;
            if(owned!=null && !inProcess && observedSize && last==null && timer.ElapsedMilliseconds>=6000)break;
        } while(timer.Elapsed.TotalSeconds<seconds);
        if(!observedSize)throw new InvalidOperationException("The visible preview did not reach its requested client dimensions.");
        string issue=String.Format("Desktop: {0}. Host witnesses: {1}. Child PrintWindow: {2}. Host PrintWindow: {3}.",
            trace.LastDesktopIssue,trace.LastWitnessIssue,trace.LastPrintIssue,trace.LastHostPrintIssue);
        if(last==null && owned!=null && !inProcess)throw new SurfaceUnavailable("No out-of-process client pixels could be captured. "+issue);
        throw new InvalidOperationException("No stable document pixels. "+issue+(last==null ? " No frame." :
            String.Format(" Last: {0} {1}x{2} dark={3}, light={4}, rows={5}, columns={6}, sentinel={7}, same page={8}, previous document={9}",
            last.Source,last.Width,last.Height,last.DarkSamples,last.LightSamples,last.InkRows,last.InkColumns,last.SentinelPixels,last.SimilarityToFirstSize,last.SimilarityToPreviousDocument)));
    }
    static string ProcessName(IntPtr window,out int pid) {
        uint value;GetWindowThreadProcessId(window,out value);pid=(int)value;
        using(var process=Process.GetProcessById(pid)) return process.ProcessName;
    }
    static Frame CapturePage(DocumentProof proof,ProbeForm form,IntPtr child,Rect area,bool resized,DocumentProof previous,bool inProcess) {
        var size=new Size(area.Right-area.Left,area.Bottom-area.Top);
        Rect actual;var timer=Stopwatch.StartNew();
        while(!GetClientRect(child,out actual) || !IsWindowVisible(child) || actual.Right!=size.Width || actual.Bottom!=size.Height) {
            if(timer.ElapsedMilliseconds>=3000)throw new InvalidOperationException("SetWindow/SetRect did not produce the requested visible client size.");
            Pump();
        }
        var rect=ChildArea(form.Handle,child,size);
        if(rect.Left!=area.Left || rect.Top!=area.Top)throw new InvalidOperationException("The client moved outside its requested placement.");
        if(resized)proof.ResizedClientSize=size.ToString();else proof.InitialClientSize=size.ToString();
        form.SetWitness(rect);
        Frame captured=null;
        Record(proof,resized ? "capture resized pixels" : "capture first-page pixels",delegate(Operation op) {
            try {captured=WaitForPage(delegate {return child;},size.Width,size.Height,resized ? 14 : 22,form,proof.ServerPid,
                resized ? proof.ResizedAttempts : proof.InitialAttempts,resized ? proof.Initial : null,
                previous==null ? null : resized ? previous.Resized : previous.Initial,inProcess);}
            catch(SurfaceUnavailable ex) {op.Status="surface unavailable";op.Exception=ex.Message;}
        });
        return captured;
    }
    static void InspectDocument(DocumentProof proof,object server,string file,ProbeForm form,bool headerRead,DocumentProof previous,string inProcessServer) {
        IStream stream=null; IPreviewHandler handler=null; IInitializeWithStream init=null; IOleWindow window=null;
        IntPtr child=IntPtr.Zero; bool initialized=false; ExceptionDispatchInfo failure=null;
        try {
            Record(proof,"QueryInterface IInitializeWithStream",delegate {init=(IInitializeWithStream)server;});
            Record(proof,"QueryInterface IPreviewHandler",delegate {handler=(IPreviewHandler)server;});
            Record(proof,"QueryInterface IOleWindow",delegate {window=(IOleWindow)server;});
            CheckHr(proof,"SHCreateStreamOnFileEx",delegate {return SHCreateStreamOnFileEx(file,0x20,0,false,IntPtr.Zero,out stream);});
            if(headerRead) {
                // Explorer can inspect a file header before it offers its IStream to the handler.
                Record(proof,"IStream.Read HWPX header",delegate {
                    byte[] header=new byte[16];stream.Read(header,header.Length,IntPtr.Zero);
                    if(header[0]!=0x50||header[1]!=0x4B)throw new InvalidOperationException("The HWPX fixture is not ZIP content.");
                });
            }
            Record(proof,"IStream.Seek current offset before Initialize",delegate {
                proof.InitialStreamOffset=StreamOffset(stream);
                if(proof.InitialStreamOffset!=(headerRead ? 16 : 0))throw new InvalidOperationException("Unexpected input IStream offset: "+proof.InitialStreamOffset);
            });
            Record(proof,"IStream.Clone",delegate(Operation op){proof.CloneSupported=OptionalClone(stream,op);});
            CheckHr(proof,"IInitializeWithStream.Initialize",delegate {return init.Initialize(stream,0);});
            initialized=true;
            var area=new Rect(9,11,388,422);
            CheckHr(proof,"IPreviewHandler.SetWindow",delegate {return handler.SetWindow(form.Handle,ref area);});
            CheckHr(proof,"IPreviewHandler.DoPreview",delegate {return handler.DoPreview();});
            CheckHr(proof,"IOleWindow.GetWindow",delegate {return window.GetWindow(out child);});
            Record(proof,"inspect preview HWND and surrogate",delegate {
                if(child==IntPtr.Zero||!IsChild(form.Handle,child))throw new InvalidOperationException("The COM preview did not create a child of its supplied HWND.");
                proof.Server=ProcessName(child,out proof.ServerPid);
                proof.ServerIntegrity=IntegrityLevel(proof.ServerPid);
                proof.PreviewWindow=child.ToInt64();
                if(inProcessServer==null) {
                    if(!proof.Server.Equals("prevhost",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Unexpected preview surrogate: "+proof.Server);
                } else {
                    using(var local=Process.GetCurrentProcess()) {
                        if(proof.ServerPid!=local.Id)throw new InvalidOperationException("The in-process handler HWND belongs to another PID.");
                        foreach(ProcessModule module in local.Modules)
                            if(String.Equals(module.FileName,inProcessServer,StringComparison.OrdinalIgnoreCase)) {proof.LoadedServerPath=module.FileName;break;}
                    }
                    if(proof.LoadedServerPath==null)throw new InvalidOperationException("The verified registered preview DLL is not loaded in this process.");
                }
            });
            Cleanup(delegate {proof.Initial=CapturePage(proof,form,child,area,false,previous,inProcessServer!=null);},ref failure);
            Cleanup(delegate {
                area=new Rect(13,17,301,332);
                CheckHr(proof,"IPreviewHandler.SetRect",delegate {return handler.SetRect(ref area);});
                proof.Resized=CapturePage(proof,form,child,area,true,previous,inProcessServer!=null);
            },ref failure);
        } catch(Exception ex) {if(failure==null)failure=ExceptionDispatchInfo.Capture(ex);}
        if(initialized) Cleanup(delegate {CheckHr(proof,"IPreviewHandler.Unload",delegate {return handler.Unload();});},ref failure);
        if(stream!=null) {
            Cleanup(delegate {Record(proof,"IStream.Seek current offset after Unload",delegate {
                proof.ReleasedStreamOffset=StreamOffset(stream);
                if(proof.CloneSupported && proof.InitialStreamOffset!=proof.ReleasedStreamOffset)
                    throw new InvalidOperationException("The provider changed the source position of a clonable IStream.");
            });},ref failure);
            Cleanup(delegate {Record(proof,"release source IStream",delegate {Marshal.FinalReleaseComObject(stream);});},ref failure);
        }
        if(child!=IntPtr.Zero) Cleanup(delegate {Record(proof,"verify preview HWND destroyed",delegate {
            var deadline=Stopwatch.StartNew();while(IsWindow(child)&&deadline.ElapsedMilliseconds<2500)Pump();
            proof.WindowDestroyed=!IsWindow(child);
            if(!proof.WindowDestroyed)throw new InvalidOperationException("Unload retained the preview HWND.");
        });},ref failure);
        if(failure!=null)failure.Throw();
    }
    static DocumentProof[] Proofs(string[] files) {
        return Array.ConvertAll(files,delegate(string file){return new DocumentProof{Extension=System.IO.Path.GetExtension(file)};});
    }
    public static DocumentProof[] Run(string hwp,string hwpx) {
        using(var key=Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"CLSID\"+Handler.ToString("B")+@"\InprocServer32"))
            return Run(hwp,hwpx,key==null ? null : Convert.ToString(key.GetValue(null)));
    }
    public static DocumentProof[] Run(string hwp,string hwpx,string registeredServer) {
        string[] files={hwp,hwpx};LastRun=Proofs(files);LastInProcess=new DocumentProof[0];CaptureMode="surrogate capture in progress";
        if(Thread.CurrentThread.GetApartmentState()!=ApartmentState.STA) throw new InvalidOperationException("Preview acceptance needs an STA.");
        RunDocuments(files,LastRun,null);
        bool allSurfaces=Array.TrueForAll(LastRun,delegate(DocumentProof doc){return doc.Passed;});
        bool witnessed=Array.Exists(LastRun,delegate(DocumentProof doc) {
            return (doc.Initial!=null && doc.Initial.Source.Contains("witnessed")) ||
                   (doc.Resized!=null && doc.Resized.Source.Contains("witnessed"));
        });
        if(allSurfaces && !witnessed) {CaptureMode="prevhost client pixels";return LastRun;}
        // No pixel gate is bypassed here. COM lifecycle and both actual sizes were
        // checked in prevhost; both full pixel contracts are now run on the installed
        // handler's own HWND, where the application's bitmap DC is valid.
        CaptureMode=allSurfaces ? "prevhost witnessed pixels compared with registered in-process pages" : "prevhost lifecycle; registered in-process client pixels";
        if(String.IsNullOrWhiteSpace(registeredServer))throw new InvalidOperationException("Missing expected registered server path.");
        LastInProcess=Proofs(files);
        RunDocuments(files,LastInProcess,System.IO.Path.GetFullPath(registeredServer));
        if(!Array.TrueForAll(LastInProcess,delegate(DocumentProof doc){return doc.Passed;}))throw new InvalidOperationException("Missing in-process pixel evidence.");
        for(int i=0;i<files.Length;i++) {
            Frame[] remote={LastRun[i].Initial,LastRun[i].Resized}, local={LastInProcess[i].Initial,LastInProcess[i].Resized};
            DocumentProof other=LastInProcess[1-i];Frame[] otherSize={other.Initial,other.Resized};
            for(int j=0;j<remote.Length;j++)if(remote[j]!=null) {
                double expected=remote[j].Similarity(local[j]),different=remote[j].Similarity(otherSize[j]);
                remote[j].SimilarityToRegisteredPage=expected;remote[j].SimilarityToOtherRegisteredPage=different;
                if(expected<0.94 || expected<=different)
                    throw new InvalidOperationException("The observed surrogate pixels do not match the registered handler for "+LastRun[i].Extension+".");
            }
        }
        return LastRun;
    }
    static void RunDocuments(string[] files,DocumentProof[] proofs,string inProcessServer) {
        using(var form=new ProbeForm()) {
            form.StartPosition=FormStartPosition.Manual; form.Location=new Point(24,48);
            form.ClientSize=new Size(426,450); form.FormBorderStyle=FormBorderStyle.FixedToolWindow;
            form.ShowInTaskbar=false; form.TopMost=true; form.Text="RHWP preview acceptance"; form.Show(); Application.DoEvents();
            object server=null; ExceptionDispatchInfo first=null;
            for(int i=0;i<files.Length;i++) {
                DocumentProof proof=proofs[i]; ExceptionDispatchInfo failure=null;
                try {
                    Guid cls=Handler;Guid iid=new Guid("00000000-0000-0000-C000-000000000046");IntPtr raw=IntPtr.Zero;
                    try {
                        CheckHr(proof,inProcessServer==null ? "CoCreateInstance CLSCTX_LOCAL_SERVER" : "CoCreateInstance CLSCTX_INPROC_SERVER",delegate {return CoCreateInstance(ref cls,IntPtr.Zero,inProcessServer==null ? 4u : 1u,ref iid,out raw);});
                        Record(proof,"acquire preview handler",delegate {
                            if(raw==IntPtr.Zero)throw new InvalidOperationException("The class factory returned a null interface.");
                            if(server==null) {server=Marshal.GetObjectForIUnknown(raw);proof.HandlerUse="fresh activation";}
                            else proof.HandlerUse="fresh activation verified; reused the previous unloaded handler";
                        });
                    } finally {if(raw!=IntPtr.Zero)Marshal.Release(raw);}
                    InspectDocument(proof,server,files[i],form,i!=0,i==0 ? null : proofs[i-1],inProcessServer);
                } catch(Exception ex) {failure=ExceptionDispatchInfo.Capture(ex);}
                if(server!=null && (failure!=null||i==files.Length-1)) {
                    Cleanup(delegate {Record(proof,"release preview handler",delegate {Marshal.FinalReleaseComObject(server);});},ref failure);
                    server=null;
                }
                proof.LifecyclePassed=proof.WindowDestroyed && proof.InitialClientSize!=null && proof.ResizedClientSize!=null &&
                    !proof.Operations.Exists(delegate(Operation op){return op.Status=="failed" && !op.Name.StartsWith("capture ",StringComparison.Ordinal);});
                proof.Passed=failure==null && proof.Initial!=null && proof.Resized!=null;
                proof.PixelStatus=proof.Passed ? "verified at both sizes" : failure!=null ? "failed" : "surrogate client capture unavailable";
                if(first==null)first=failure;
            }
            if(first!=null)first.Throw();
        }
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
    public static Frame ExplorerFrame(IntPtr folder,Frame previous) {
        // A successful shell-folder observation always comes from the visible desktop.
        return WaitForPage(delegate {return FindExplorerPane(folder);},0,0,10,null,0,new CaptureAttempts(),null,previous);
    }
}
'@
