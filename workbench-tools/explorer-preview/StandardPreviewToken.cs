using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

public static class StandardPreviewToken
{
    public sealed class Facts {
        public int Pid, Session, Integrity;
        public bool AdminEnabled, HasRestrictions, IsTokenRestricted, Elevated;
        public string Name, Sid;
    }
    [StructLayout(LayoutKind.Sequential)] struct SidAttr { public IntPtr Sid; public uint Flags; }
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] struct Startup {
        public int Size; public string Reserved, Desktop, Title;
        public int X,Y,Width,Height,Cols,Rows,Fill,Flags; public short Show,ReservedBytes;
        public IntPtr Reserved2,Input,Output,Error;
    }
    [StructLayout(LayoutKind.Sequential)] struct Child { public IntPtr Process, Thread; public uint ProcessId, ThreadId; }
    [DllImport("kernel32",SetLastError=true)] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32",SetLastError=true)] static extern IntPtr OpenProcess(uint access,bool inherit,int pid);
    [DllImport("kernel32",SetLastError=true)] static extern uint WaitForSingleObject(IntPtr handle,uint milliseconds);
    [DllImport("kernel32",SetLastError=true)] static extern bool GetExitCodeProcess(IntPtr process,out uint exitCode);
    [DllImport("advapi32",SetLastError=true)] static extern bool OpenProcessToken(IntPtr process,int access,out IntPtr token);
    [DllImport("advapi32",SetLastError=true)] static extern bool GetTokenInformation(IntPtr token,int kind,IntPtr buffer,int length,out int needed);
    [DllImport("advapi32",SetLastError=true)] static extern bool IsTokenRestricted(IntPtr token);
    [DllImport("advapi32",SetLastError=true)] static extern bool CheckTokenMembership(IntPtr token,byte[] sid,out bool member);
    [DllImport("advapi32",SetLastError=true)] static extern bool SaferCreateLevel(uint scope,uint level,uint flags,out IntPtr result,IntPtr reserved);
    [DllImport("advapi32",SetLastError=true)] static extern bool SaferComputeTokenFromLevel(IntPtr level,IntPtr source,out IntPtr output,uint flags,IntPtr reserved);
    [DllImport("advapi32",SetLastError=true)] static extern bool SaferCloseLevel(IntPtr level);
    [DllImport("advapi32",SetLastError=true)] static extern bool SetTokenInformation(IntPtr token,int kind,IntPtr data,int count);
    [DllImport("advapi32",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern bool CreateProcessAsUserW(IntPtr token,string exe,StringBuilder command,IntPtr processSecurity,IntPtr threadSecurity,
        bool inherit,uint flags,IntPtr environment,string cwd,ref Startup startup,out Child child);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr window,out uint pid);
    static void Ok(bool success) { if (!success) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    static T Info<T>(IntPtr token,int kind,Func<IntPtr,T> read) {
        int n; GetTokenInformation(token,kind,IntPtr.Zero,0,out n);
        if(n<1||n>4*1024*1024) throw new Win32Exception(Marshal.GetLastWin32Error());
        var b=Marshal.AllocHGlobal(n);
        try { Ok(GetTokenInformation(token,kind,b,n,out n)); return read(b); }
        finally { Marshal.FreeHGlobal(b); }
    }
    static byte[] Bytes(SecurityIdentifier sid) { var b=new byte[sid.BinaryLength];sid.GetBinaryForm(b,0);return b; }
    static int Integrity(IntPtr token) {
        return Info(token,25,delegate(IntPtr p) {
            var sid=new SecurityIdentifier(Marshal.ReadIntPtr(p)); var parts=sid.Value.Split('-');
            if(!sid.Value.StartsWith("S-1-16-",StringComparison.Ordinal)) throw new InvalidDataException("Unexpected mandatory label.");
            return int.Parse(parts[parts.Length-1],System.Globalization.CultureInfo.InvariantCulture);
        });
    }
    public static Facts ProcessFacts(int pid) {
        using (var process=Process.GetProcessById(pid)) {
            IntPtr token; IntPtr limited=OpenProcess(0x1000,false,pid); Ok(limited!=IntPtr.Zero);
            try {Ok(OpenProcessToken(limited,8,out token));} finally {CloseHandle(limited);}
            try {
                var admin=new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);
                bool member;
                if(pid==Process.GetCurrentProcess().Id) { Ok(CheckTokenMembership(IntPtr.Zero,Bytes(admin),out member)); }
                else {
                    // Read the primary group attributes without impersonating or duplicating another process token.
                    member=Info(token,2,delegate(IntPtr p) {
                        int n=Marshal.ReadInt32(p); int stride=Marshal.SizeOf(typeof(SidAttr));
                        for(int i=0;i<n;i++) {
                            var item=(SidAttr)Marshal.PtrToStructure(IntPtr.Add(p,IntPtr.Size+i*stride),typeof(SidAttr));
                            if(admin.Equals(new SecurityIdentifier(item.Sid))) return (item.Flags&4)!=0 && (item.Flags&16)==0;
                        }
                        return false;
                    });
                }
                return new Facts { Pid=pid, Session=process.SessionId, Name=process.ProcessName,
                    Sid=Info(token,1,delegate(IntPtr p){return new SecurityIdentifier(Marshal.ReadIntPtr(p)).Value;}),
                    Integrity=Integrity(token), AdminEnabled=member, Elevated=Info(token,20,p=>Marshal.ReadInt32(p)!=0),
                    HasRestrictions=Info(token,21,p=>Marshal.ReadByte(p)!=0),IsTokenRestricted=IsTokenRestricted(token) };
            } finally {CloseHandle(token);}
        }
    }
    public static int CompletedProcessExitCode(IntPtr process) {
        if(process==IntPtr.Zero || process==new IntPtr(-1))
            throw new ArgumentException("The child process handle is invalid.", "process");
        uint wait=WaitForSingleObject(process,0);
        if(wait==0xffffffff)throw new Win32Exception(Marshal.GetLastWin32Error());
        if(wait!=0)throw new InvalidOperationException("The child process is still running.");
        uint exitCode;
        Ok(GetExitCodeProcess(process,out exitCode));
        return unchecked((int)exitCode);
    }
    public static Facts WindowFacts(IntPtr window) {
        uint pid;if(GetWindowThreadProcessId(window,out pid)==0)throw new InvalidDataException("Window has no owner.");
        return ProcessFacts((int)pid);
    }
    public sealed class PreviewSurrogates : IDisposable {
        readonly System.Collections.Generic.Dictionary<int,Facts> seen=new System.Collections.Generic.Dictionary<int,Facts>();
        readonly int session=Process.GetCurrentProcess().SessionId;
        readonly System.Threading.Timer timer;
        public PreviewSurrogates() {timer=new System.Threading.Timer(Sample,null,0,150);}
        void Sample(object unused) {
            if (!System.Threading.Monitor.TryEnter(seen)) return;
            try {
                foreach(var process in Process.GetProcessesByName("prevhost")) using(process) {
                    try {if(process.SessionId==session && !seen.ContainsKey(process.Id)) seen[process.Id]=ProcessFacts(process.Id);}
                    catch(ArgumentException) {} catch(InvalidOperationException) {} catch(Win32Exception) {}
                }
            } catch (InvalidOperationException) {} catch (Win32Exception) {}
            finally {System.Threading.Monitor.Exit(seen);}
        }
        public Facts FactsFor(int pid) {
            lock(seen) {Facts item;if(seen.TryGetValue(pid,out item))return item;}
            return ProcessFacts(pid);
        }
        public void Dispose() {timer.Dispose();}
    }
    // This launcher can only lower its own token and start the test's fixed Windows PowerShell child.
    public static Process StartNormalUserProbe(string childScript,string job) {
        if (Path.GetFileName(childScript)!="Invoke-StandardExplorerChild.ps1" || Path.GetFileName(job)!="job.json")
            throw new ArgumentException("Unexpected probe inputs.");
        childScript=Path.GetFullPath(childScript); job=Path.GetFullPath(job);
        IntPtr level=IntPtr.Zero,token=IntPtr.Zero;
        try {
            Ok(SaferCreateLevel(1,0x20000,1,out level,IntPtr.Zero));
            Ok(SaferComputeTokenFromLevel(level,IntPtr.Zero,out token,0,IntPtr.Zero));
            if (Integrity(token)>8192) {
                var sid=Bytes(new SecurityIdentifier("S-1-16-8192"));
                int header=Marshal.SizeOf(typeof(SidAttr));var b=Marshal.AllocHGlobal(header+sid.Length);
                try {
                    var s=IntPtr.Add(b,header);Marshal.Copy(sid,0,s,sid.Length);
                    Marshal.StructureToPtr(new SidAttr{Sid=s,Flags=0x20},b,false);
                    Ok(SetTokenInformation(token,25,b,header+sid.Length));
                } finally {Marshal.FreeHGlobal(b);}
            }
            string exe=Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe");
            var command=new StringBuilder("\""+exe+"\" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Sta -File \""+childScript+"\" -JobFile \""+job+"\"");
            var startup=new Startup{Size=Marshal.SizeOf(typeof(Startup)),Desktop=@"winsta0\default"};
            Child child;
            Ok(CreateProcessAsUserW(token,exe,command,IntPtr.Zero,IntPtr.Zero,false,0x08000000,IntPtr.Zero,
                Path.GetDirectoryName(childScript),ref startup,out child));
            try {
                var process=Process.GetProcessById((int)child.ProcessId);
                if(process.Handle==IntPtr.Zero)throw new InvalidOperationException("Could not retain the started child.");
                return process;
            } finally {CloseHandle(child.Thread);CloseHandle(child.Process);}
        } finally {if(token!=IntPtr.Zero)CloseHandle(token);if(level!=IntPtr.Zero)SaferCloseLevel(level);}
    }
}
