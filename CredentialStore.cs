using System.Runtime.InteropServices;

namespace VncPiViewer;

/// <summary>以 Windows 認證管理員（一般認證）儲存密碼，可在「控制台 → 認證管理員」查看或刪除。</summary>
static class CredentialStore
{
    const uint CredTypeGeneric = 1;
    const uint CredPersistLocalMachine = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Credential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    static extern void CredFree(IntPtr buffer);

    static string Target(string host, int port) => $"{AppPaths.CredentialPrefix}:{host}:{port}";

    public static string? Load(string host, int port)
    {
        if (!CredRead(Target(host, port), CredTypeGeneric, 0, out IntPtr p)) return null;
        try
        {
            var c = Marshal.PtrToStructure<Credential>(p);
            return c.CredentialBlob == IntPtr.Zero ? "" : Marshal.PtrToStringUni(c.CredentialBlob, (int)c.CredentialBlobSize / 2);
        }
        finally { CredFree(p); }
    }

    public static void Save(string host, int port, string user, string password)
    {
        IntPtr blob = Marshal.StringToCoTaskMemUni(password);
        try
        {
            var c = new Credential
            {
                Type = CredTypeGeneric,
                TargetName = Target(host, port),
                UserName = user,
                CredentialBlob = blob,
                CredentialBlobSize = (uint)password.Length * 2,
                Persist = CredPersistLocalMachine,
            };
            CredWrite(ref c, 0);
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(blob); }
    }

    public static void Delete(string host, int port) => CredDelete(Target(host, port), CredTypeGeneric, 0);
}
