using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text;

static class WinNative
{
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);

    public static string? DirectoryPath(string path)
    {
        // Resolve junctions, case and short names before comparing permission scopes.
        using var handle=CreateFile(path,0,FileShare.ReadWrite | FileShare.Delete,IntPtr.Zero,
            FileMode.Open,0x02000000,IntPtr.Zero);
        if (handle.IsInvalid) return null;
        var buffer=new StringBuilder(32768);
        var length=GetFinalPathNameByHandle(handle,buffer,(uint)buffer.Capacity,0);
        if (length<7 || length>=buffer.Capacity || buffer[5]!=':') return null;
        return Path.TrimEndingDirectorySeparator(buffer.ToString()[4..]);
    }

    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct Credential
    {
        public uint Flags,Type;
        public string Target;
        public IntPtr Comment;
        public long Modified;
        public uint Size;
        public IntPtr Blob;
        public uint Persist,Count;
        public IntPtr Attributes,Alias;
        public string User;
    }

    [DllImport("advapi32.dll",CharSet=CharSet.Unicode)]
    static extern bool CredRead(string name,uint type,uint flags,out IntPtr result);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode)]
    static extern bool CredWrite(ref Credential data,uint flags);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool CredDelete(string name,uint type,uint flags);
    [DllImport("advapi32.dll")]
    static extern void CredFree(IntPtr data);

    public static string? Key(string action,string id,string? value)
    {
        const uint generic=1, localMachine=2;
        var name="XenoBoard/"+id;
        if (action=="clear")
            return CredDelete(name,generic,0) || Marshal.GetLastWin32Error()==1168 ? "" : null;
        if (value!=null)
        {
            var bytes=(uint)Encoding.Unicode.GetByteCount(value);
            if (bytes>2560) return null;
            var entry=new Credential {Type=generic,Target=name,User=id,Persist=localMachine,
                Size=bytes,Blob=Marshal.StringToCoTaskMemUni(value)};
            try { return CredWrite(ref entry,0) ? "" : null; }
            finally { Marshal.ZeroFreeCoTaskMemUnicode(entry.Blob); }
        }
        if (!CredRead(name,generic,0,out var data)) return null;
        try
        {
            var entry=Marshal.PtrToStructure<Credential>(data);
            return Marshal.PtrToStringUni(entry.Blob,(int)entry.Size/2);
        }
        finally { CredFree(data); }
    }
}
