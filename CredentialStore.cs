using System.Runtime.InteropServices;

namespace OmniHost;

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

    /// <summary>測試用：有設定時存在這裡，不用認證管理員（很多程式同時改認證管理員時，Windows 會漏掉其中一些）。</summary>
    internal static Dictionary<string, (string user, string password)>? Memory;

    static string Target(string host, int port) => $"{AppPaths.CredentialPrefix}:{host}:{port}";
    static IEnumerable<string> LegacyTargets(string host, int port) => AppPaths.LegacyCredentialPrefixes.Select(p => $"{p}:{host}:{port}");

    public static string? Load(string host, int port)
    {
        if (Read(Target(host, port)) is { } found) return found.password;
        // 改名前存的密碼：複製到新名稱，舊項目留著給舊版用；使用者取消「記住」時由 Delete 一起刪除
        foreach (string target in LegacyTargets(host, port))
            if (Read(target) is { } old)
            {
                Save(host, port, old.user, old.password);
                return old.password;
            }
        return null;
    }

    static (string user, string password)? Read(string target)
    {
        if (Memory != null) return Memory.TryGetValue(target, out var kept) ? kept : null;
        if (!CredRead(target, CredTypeGeneric, 0, out IntPtr p)) return null;
        try
        {
            var c = Marshal.PtrToStructure<Credential>(p);
            string pw = c.CredentialBlob == IntPtr.Zero ? "" : Marshal.PtrToStringUni(c.CredentialBlob, (int)c.CredentialBlobSize / 2);
            return (c.UserName ?? "", pw);
        }
        finally { CredFree(p); }
    }

    public static bool Save(string host, int port, string user, string password)
    {
        if (Memory != null) { Memory[Target(host, port)] = (user, password); return true; }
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
            return CredWrite(ref c, 0);
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(blob); }
    }

    public static void Delete(string host, int port)
    {
        if (Memory != null) { foreach (string target in LegacyTargets(host, port).Prepend(Target(host, port))) Memory.Remove(target); return; }
        CredDelete(Target(host, port), CredTypeGeneric, 0);
        foreach (string target in LegacyTargets(host, port)) CredDelete(target, CredTypeGeneric, 0);
    }
}
