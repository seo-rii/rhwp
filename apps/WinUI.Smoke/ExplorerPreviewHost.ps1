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
    [DllImport("user32",SetLastError=true)] static extern bool PrintWindow(IntPtr window,IntPtr dc,uint flags);
    [DllImport("user32",SetLastError=true)] static extern bool SetWindowPos(IntPtr window,IntPtr after,int x,int y,int width,int height,uint flags);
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
        public int Width, Height, DarkSamples, LightSamples, InkRows, InkColumns, SentinelPixels;
        public string Signature, Source;
        public long Window;
        public double? SimilarityToFirstSize, SimilarityToPreviousDocument;
        internal int[] InkMap=new int[8*12];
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
        public int DesktopSamples, PrintWindowSamples;
        public string LastDesktopIssue, LastPrintIssue;
        public List<string> OwnedFormPlacements=new List<string>();
    }
    public sealed class DocumentProof {
        public string Extension, Server, ServerIntegrity; public int ServerPid; public Frame Initial, Resized; public bool WindowDestroyed;
        public CaptureAttempts InitialAttempts=new CaptureAttempts(), ResizedAttempts=new CaptureAttempts();
        public long InitialStreamOffset, ReleasedStreamOffset; public bool CloneSupported;
        public bool Passed; public string HandlerUse; public List<Operation> Operations=new List<Operation>();
    }
    public sealed class Operation { public string Name, Status, HResult, Exception; }
    public static DocumentProof[] LastRun { get; private set; }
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
        if(sentinel) for(int i=0;i<bytes.Length;i+=4) {
            if(bytes[i]==Sentinel.B && bytes[i+1]==Sentinel.G && bytes[i+2]==Sentinel.R)f.SentinelPixels++;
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
            if(x>=32 && x<96 && y>=16 && y<112)f.InkMap[((y-16)/8)*8+(x-32)/8]+=Math.Max(0,240-light);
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
    static Frame PrintedFrame(IntPtr window,Size size) {
        Frame frame=null;ExceptionDispatchInfo error=null;
        // PrintWindow marshals the HDC to the real preview HWND. Its WM_PRINTCLIENT
        // handler draws the same Skia page as WM_PAINT. Keep the host STA pumping.
        var thread=new Thread(delegate() {
            try {
                using(var bmp=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppRgb)) {
                    using(var g=Graphics.FromImage(bmp)) {
                        g.Clear(Sentinel);IntPtr dc=g.GetHdc();
                        try {
                            if(!PrintWindow(window,dc,1)) {
                                int code=Marshal.GetLastWin32Error();
                                throw new System.ComponentModel.Win32Exception(code,"PrintWindow(PW_CLIENTONLY) returned FALSE, last Win32 error "+code+".");
                            }
                        } finally {g.ReleaseHdc(dc);}
                    }
                    frame=Measure(bmp,window,"PrintWindow(PW_CLIENTONLY)",true);
                }
            } catch(Exception ex) {error=ExceptionDispatchInfo.Capture(ex);}
        });
        thread.IsBackground=true;thread.Start();
        var timer=Stopwatch.StartNew();
        while(!thread.Join(20)) {
            Application.DoEvents();
            if(timer.ElapsedMilliseconds>=2500)throw new TimeoutException("The preview HWND did not finish PrintWindow within 2500 ms.");
        }
        if(error!=null)error.Throw();
        return frame;
    }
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
        Form owned,int serverPid,CaptureAttempts trace,Frame firstSize,Frame previousDocument) {
        Frame last=null,previous=null;IntPtr previousPane=IntPtr.Zero;var timer=Stopwatch.StartNew();
        bool printing=false;long moveAt=0;
        do {
            if(owned!=null && !printing && trace.OwnedFormPlacements.Count<5 && timer.ElapsedMilliseconds>=moveAt &&
                (trace.DesktopSamples==0 || trace.LastDesktopIssue!=null)) {
                PlaceOwnedForm(owned,trace.OwnedFormPlacements.Count,trace);moveAt=timer.ElapsedMilliseconds+650;
            }
            Pump();IntPtr pane=locate();Rect r;Frame f=null;
            if(pane!=IntPtr.Zero && IsWindowVisible(pane) && GetClientRect(pane,out r) && r.Right>=64 && r.Bottom>=64 &&
                (width==0 || (r.Right==width && r.Bottom==height))) {
                uint pid;GetWindowThreadProcessId(pane,out pid);
                if(owned!=null && (!IsChild(owned.Handle,pane) || pid!=(uint)serverPid))throw new InvalidOperationException("The returned preview HWND changed its owner or server.");
                var size=new Size(r.Right,r.Bottom);
                if(owned!=null && timer.ElapsedMilliseconds>=3600)printing=true;
                if(printing) {
                    trace.PrintWindowSamples++;
                    try {f=PrintedFrame(pane,size);}
                    catch(Exception ex) {trace.LastPrintIssue=ex.ToString();throw;}
                    if(!f.ShowsPage)trace.LastPrintIssue=String.Format("sentinel={0} dark={1}, light={2}, rows={3}, columns={4}",f.SentinelPixels,f.DarkSamples,f.LightSamples,f.InkRows,f.InkColumns);
                    else trace.LastPrintIssue=null;
                } else {
                    trace.DesktopSamples++;
                    f=DesktopFrame(pane,size);trace.LastDesktopIssue=f==null ? captureIssue : null;
                }
            }
            if(f!=null) {
                last=f;
                if(firstSize!=null)f.SimilarityToFirstSize=f.Similarity(firstSize);
                if(previousDocument!=null)f.SimilarityToPreviousDocument=f.Similarity(previousDocument);
                // The same page retains its ink layout at both sizes. The two fixtures
                // must have different layouts even if GDI produces slightly different pixels.
                bool samePage=firstSize==null || f.SimilarityToFirstSize>=0.87;
                bool changedPage=previousDocument==null ||
                    (f.Signature!=previousDocument.Signature && f.SimilarityToPreviousDocument<0.94);
                if(f.ShowsPage && samePage && changedPage && previous!=null &&
                    previousPane==pane && previous.Source==f.Source && previous.Signature==f.Signature)return f;
            }
            previous=f;previousPane=pane;
        } while(timer.Elapsed.TotalSeconds<seconds);
        throw new InvalidOperationException(String.Format("No stable document pixels. Desktop: {0}. PrintWindow: {1}. Last frame: {2}.",
            trace.LastDesktopIssue,trace.LastPrintIssue,last==null ? "none" : String.Format("{0} {1}x{2} dark={3}, light={4}, rows={5}, columns={6}, sentinel={7}, same page across resize={8}, previous document={9}",
            last.Source,last.Width,last.Height,last.DarkSamples,last.LightSamples,last.InkRows,last.InkColumns,last.SentinelPixels,last.SimilarityToFirstSize,last.SimilarityToPreviousDocument)));
    }
    static string ProcessName(IntPtr window,out int pid) {
        uint value;GetWindowThreadProcessId(window,out value);pid=(int)value;
        using(var process=Process.GetProcessById(pid)) return process.ProcessName;
    }
    static void InspectDocument(DocumentProof proof,object server,string file,Form form,bool headerRead,DocumentProof previous) {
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
                if(!proof.Server.Equals("prevhost",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Unexpected preview surrogate: "+proof.Server);
            });
            Record(proof,"capture first-page pixels",delegate {
                proof.Initial=WaitForPage(delegate {return child;},388,422,22,form,proof.ServerPid,
                    proof.InitialAttempts,null,previous==null ? null : previous.Initial);
            });
            area=new Rect(13,17,301,332);
            CheckHr(proof,"IPreviewHandler.SetRect",delegate {return handler.SetRect(ref area);});
            Record(proof,"capture resized pixels",delegate {
                proof.Resized=WaitForPage(delegate {return child;},301,332,14,form,proof.ServerPid,
                    proof.ResizedAttempts,proof.Initial,previous==null ? null : previous.Resized);
            });
        } catch(Exception ex) {failure=ExceptionDispatchInfo.Capture(ex);}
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
    public static DocumentProof[] Run(string hwp,string hwpx) {
        string[] files={hwp,hwpx};
        LastRun=Array.ConvertAll(files,delegate(string file){return new DocumentProof{Extension=System.IO.Path.GetExtension(file)};});
        if(Thread.CurrentThread.GetApartmentState()!=ApartmentState.STA) throw new InvalidOperationException("Preview acceptance needs an STA.");
        using(var form=new Form()) {
            form.StartPosition=FormStartPosition.Manual; form.Location=new Point(24,48);
            form.ClientSize=new Size(426,450); form.FormBorderStyle=FormBorderStyle.FixedToolWindow;
            form.ShowInTaskbar=false; form.TopMost=true; form.Text="RHWP preview acceptance"; form.Show(); Application.DoEvents();
            object server=null; ExceptionDispatchInfo first=null;
            for(int i=0;i<files.Length;i++) {
                DocumentProof proof=LastRun[i]; ExceptionDispatchInfo failure=null;
                try {
                    Guid cls=Handler;Guid iid=new Guid("00000000-0000-0000-C000-000000000046");IntPtr raw=IntPtr.Zero;
                    try {
                        CheckHr(proof,"CoCreateInstance CLSCTX_LOCAL_SERVER",delegate {return CoCreateInstance(ref cls,IntPtr.Zero,4,ref iid,out raw);});
                        Record(proof,"acquire preview handler",delegate {
                            if(raw==IntPtr.Zero)throw new InvalidOperationException("The class factory returned a null interface.");
                            if(server==null) {server=Marshal.GetObjectForIUnknown(raw);proof.HandlerUse="fresh activation";}
                            else proof.HandlerUse="fresh activation verified; reused the previous unloaded handler";
                        });
                    } finally {if(raw!=IntPtr.Zero)Marshal.Release(raw);}
                    InspectDocument(proof,server,files[i],form,i!=0,i==0 ? null : LastRun[i-1]);
                } catch(Exception ex) {failure=ExceptionDispatchInfo.Capture(ex);}
                if(server!=null && (failure!=null||i==files.Length-1)) {
                    Cleanup(delegate {Record(proof,"release preview handler",delegate {Marshal.FinalReleaseComObject(server);});},ref failure);
                    server=null;
                }
                proof.Passed=failure==null;
                if(first==null)first=failure;
            }
            if(first!=null)first.Throw();
        }
        return LastRun;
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
