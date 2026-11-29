using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

// Only used for a newly created, named user in an explicitly disposable GitHub VM.
// Remove the one exact ACE from the live DACL, preserving changes by the desktop owner.
public sealed class DisposablePreviewDesktop : IDisposable
{
    [DllImport("user32",CharSet=CharSet.Unicode,SetLastError=true)] static extern IntPtr OpenWindowStation(string name,bool inherit,uint access);
    [DllImport("user32",CharSet=CharSet.Unicode,SetLastError=true)] static extern IntPtr OpenDesktop(string name,uint flags,bool inherit,uint access);
    [DllImport("user32",SetLastError=true)] static extern IntPtr OpenInputDesktop(uint flags,bool inherit,uint access);
    [DllImport("user32",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool GetUserObjectInformation(IntPtr handle,int kind,System.Text.StringBuilder text,int bytes,out int required);
    [DllImport("user32",SetLastError=true)] static extern bool GetUserObjectSecurity(IntPtr handle,ref uint kind,byte[] buffer,uint bytes,out uint needed);
    [DllImport("user32",SetLastError=true)] static extern bool SetUserObjectSecurity(IntPtr handle,ref uint kind,byte[] descriptor);
    [DllImport("user32")] static extern bool CloseWindowStation(IntPtr handle);
    [DllImport("user32")] static extern bool CloseDesktop(IntPtr handle);
    readonly SecurityIdentifier sid;
    IntPtr station,desktop;
    bool stationAdded,desktopAdded;
    // WINSTA_CREATEDESKTOP is needed only by this new SID to make its own capture desktop.
    const int StationAccess=0x2033f, DesktopAccess=0x201ff;
    static void Check(bool ok) {if(!ok)throw new Win32Exception(Marshal.GetLastWin32Error());}
    public DisposablePreviewDesktop(string newUserSid) {
        if(Environment.GetEnvironmentVariable("GITHUB_ACTIONS")!="true" ||
           Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted")
            throw new InvalidOperationException("A disposable GitHub-hosted VM is required to grant a temporary desktop ACE.");
        sid=new SecurityIdentifier(newUserSid);
        string account=sid.Translate(typeof(NTAccount)).Value;
        if(!account.StartsWith(Environment.MachineName+@"\rhwpv",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This is not a generated local preview test account.");
        try {
            IntPtr input=OpenInputDesktop(0,false,1);Check(input!=IntPtr.Zero);
            try {
                int needed;var name=new System.Text.StringBuilder(256);
                Check(GetUserObjectInformation(input,2,name,name.Capacity*2,out needed));
                if(!String.Equals(name.ToString(),"Default",StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Interactive Default desktop unavailable.");
            } finally {CloseDesktop(input);}
            station=OpenWindowStation("WinSta0",false,0x60000);Check(station!=IntPtr.Zero);
            desktop=OpenDesktop("Default",0,false,0x60000);Check(desktop!=IntPtr.Zero);
            Update(station,StationAccess,true);stationAdded=true;
            Update(desktop,DesktopAccess,true);desktopAdded=true;
        } catch {Dispose();throw;}
    }
    void Update(IntPtr handle,int access,bool add) {
        uint kind=4,required;GetUserObjectSecurity(handle,ref kind,null,0,out required);
        if(required==0 || required>1048576)throw new Win32Exception(Marshal.GetLastWin32Error());
        var bytes=new byte[required];Check(GetUserObjectSecurity(handle,ref kind,bytes,(uint)bytes.Length,out required));
        var sd=new RawSecurityDescriptor(bytes,0);
        if(sd.DiscretionaryAcl==null) throw new InvalidOperationException("Cannot replace a null window object DACL.");
        int exact=-1;
        for(int i=0;i<sd.DiscretionaryAcl.Count;i++){
            var q=sd.DiscretionaryAcl[i] as QualifiedAce;
            if(q==null||!sid.Equals(q.SecurityIdentifier))continue;
            if(add)throw new InvalidOperationException("New test SID already has access entries.");
            if(q.AceFlags==AceFlags.None&&q.AceQualifier==AceQualifier.AccessAllowed&&q.AccessMask==access)exact=i;
        }
        if(add)sd.DiscretionaryAcl.InsertAce(sd.DiscretionaryAcl.Count,new CommonAce(AceFlags.None,AceQualifier.AccessAllowed,access,sid,false,null));
        else {if(exact<0)return;sd.DiscretionaryAcl.RemoveAce(exact);}
        var output=new byte[sd.BinaryLength];sd.GetBinaryForm(output,0);Check(SetUserObjectSecurity(handle,ref kind,output));
    }
    public void Dispose() {
        try {if(desktopAdded){Update(desktop,DesktopAccess,false);desktopAdded=false;}}
        finally {
            if(desktop!=IntPtr.Zero){CloseDesktop(desktop);desktop=IntPtr.Zero;}
            try {if(stationAdded){Update(station,StationAccess,false);stationAdded=false;}}
            finally {if(station!=IntPtr.Zero){CloseWindowStation(station);station=IntPtr.Zero;}}
        }
    }
    [DllImport("userenv",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool DeleteProfile(string sid,string path,string computer);
    public static void DeleteTestProfile(string sid,string account) {
        if(Environment.GetEnvironmentVariable("GITHUB_ACTIONS")!="true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted" ||
            !account.StartsWith("rhwpv",StringComparison.Ordinal) ||
            !String.Equals(new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value,Environment.MachineName+"\\"+account,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Cleanup must target the newly created account.");
        if(!DeleteProfile(sid,null,null)) {int e=Marshal.GetLastWin32Error();if(e!=2&&e!=3)throw new Win32Exception(e);}
    }
}
