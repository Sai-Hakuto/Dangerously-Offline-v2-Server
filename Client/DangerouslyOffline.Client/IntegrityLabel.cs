using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DangerouslyOffline.Client;

/// <summary>
/// Mandatory integrity labels for host-created files that the low-integrity AppContainer game must replace, move or delete.
/// A file the host creates is implicitly medium integrity (no-write-up), so the game cannot change it until it carries the low
/// label it gives its own files. Windows only; elsewhere these calls do nothing.
/// </summary>
public static class IntegrityLabel
{
    /// <summary>Low label, no-write-up (what the game's own files carry).</summary>
    public const string LowSddl="S:(ML;;NW;;;LW)";
    /// <summary>Low label inherited by new files and directories created inside a directory.</summary>
    public const string LowInheritableSddl="S:(ML;OICI;NW;;;LW)";
    private const int FileObject=1;                 // SE_FILE_OBJECT
    private const uint LabelInformation=0x10;       // LABEL_SECURITY_INFORMATION

    /// <summary>Gives <paramref name="path"/> the low label; <paramref name="inheritable"/> also labels what is created inside a directory.</summary>
    public static void SetLow(string path,bool inheritable=false)
    {
        if(!OperatingSystem.IsWindows())return;
        if(!ConvertStringSecurityDescriptorToSecurityDescriptorW(inheritable?LowInheritableSddl:LowSddl,1,out var descriptor,out _))
            throw new Win32Exception();
        try
        {
            if(!GetSecurityDescriptorSacl(descriptor,out var present,out var sacl,out _)||!present)throw new Win32Exception();
            var status=SetNamedSecurityInfoW(path,FileObject,LabelInformation,0,0,0,sacl);
            if(status!=0)throw new Win32Exception(status,"The low integrity label could not be set on "+path+".");
        }
        finally{LocalFree(descriptor);}
    }
    /// <summary>The label part of the security descriptor as SDDL ("" when the object has no explicit label, i.e. medium).</summary>
    public static string Read(string path)
    {
        if(!OperatingSystem.IsWindows())return "";
        var status=GetNamedSecurityInfoW(path,FileObject,LabelInformation,out _,out _,out _,out _,out var descriptor);
        if(status!=0)throw new Win32Exception(status);
        try
        {
            if(!ConvertSecurityDescriptorToStringSecurityDescriptorW(descriptor,1,LabelInformation,out var text,out _))throw new Win32Exception();
            try{return Marshal.PtrToStringUni(text)??"";}
            finally{LocalFree(text);}
        }
        finally{LocalFree(descriptor);}
    }
    /// <summary>True when <paramref name="path"/> carries an explicit low label (always true off Windows).</summary>
    public static bool IsLow(string path)=>!OperatingSystem.IsWindows()||Read(path).Contains(";;;LW)",StringComparison.Ordinal);

    [DllImport("advapi32",CharSet=CharSet.Unicode,SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string text,uint revision,out nint descriptor,out uint size);
    [DllImport("advapi32",CharSet=CharSet.Unicode,SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(nint descriptor,uint revision,uint information,out nint text,out uint length);
    [DllImport("advapi32",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorSacl(nint descriptor,[MarshalAs(UnmanagedType.Bool)]out bool present,out nint sacl,[MarshalAs(UnmanagedType.Bool)]out bool defaulted);
    [DllImport("advapi32",CharSet=CharSet.Unicode)]
    private static extern int SetNamedSecurityInfoW(string name,int type,uint information,nint owner,nint group,nint dacl,nint sacl);
    [DllImport("advapi32",CharSet=CharSet.Unicode)]
    private static extern int GetNamedSecurityInfoW(string name,int type,uint information,out nint owner,out nint group,out nint dacl,out nint sacl,out nint descriptor);
    [DllImport("kernel32")]
    private static extern nint LocalFree(nint memory);
}
