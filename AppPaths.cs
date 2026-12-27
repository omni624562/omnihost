using System.IO;

namespace OmniHost;

/// <summary>
/// 設定檔存放位置：預設 %APPDATA%\OmniHost。
/// 設定環境變數 OMNIHOST_DATA 可改到其他資料夾（自動化測試用，避免碰到使用者的真實設定）。
/// 舊名稱（Remote Hub、VNC Pi Viewer）的設定第一次執行時會複製過來，舊資料夾保留不動。
/// </summary>
static class AppPaths
{
    static readonly string? Override =
        Environment.GetEnvironmentVariable("OMNIHOST_DATA") is { Length: > 0 } d ? d : null;

    public static readonly string DataDir = Override ?? DefaultDataDir();

    /// <summary>是否改用了其他資料夾（自動化測試）。</summary>
    public static bool IsOverridden => Override != null;

    public static string File(string name) => Path.Combine(DataDir, name);

    /// <summary>先完整寫到另一個檔案再換過去：寫到一半當機或停電，原本的設定還在。寫不進去一律丟 IOException。</summary>
    public static void Write(string path, string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + ".tmp";
            using (var file = System.IO.File.Create(temp))
            {
                file.Write(System.Text.Encoding.UTF8.GetBytes(text));
                file.Flush(flushToDisk: true);
            }
            System.IO.File.Move(temp, path, overwrite: true);
        }
        catch (UnauthorizedAccessException e) { throw new IOException(e.Message, e); } // 檔案被占用時 Move 丟的是這個
    }

    public static void WriteLines(string path, IEnumerable<string> lines) => Write(path, string.Concat(lines.Select(l => l + Environment.NewLine)));

    /// <summary>
    /// 認證管理員的項目前綴。改用其他資料夾時加上該資料夾的雜湊，
    /// 測試建立或刪除的密碼不會碰到使用者真正存的密碼。
    /// </summary>
    public static readonly string CredentialPrefix = Prefix("OmniHost");

    /// <summary>改名前的前綴（新的在前）；讀不到新項目時改讀舊項目並複製過來。</summary>
    public static readonly string[] LegacyCredentialPrefixes = [Prefix("RemoteHub"), Prefix("VncPiViewer")];

    static string Prefix(string name) =>
        Override == null ? name
            : name + "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                  System.Text.Encoding.UTF8.GetBytes(Override.ToLowerInvariant())))[..8];

    static string DefaultDataDir()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string dir = Path.Combine(appData, "OmniHost");
        MigrateDir(Path.Combine(appData, "RemoteHub"), dir);
        MigrateDir(Path.Combine(appData, "VncPiViewer"), dir); // 上一行已建立新資料夾時不會做任何事
        return dir;
    }

    /// <summary>新資料夾還不存在、舊資料夾存在時，複製舊的設定檔（伺服器、tunnel、主機金鑰、設定）。</summary>
    static void MigrateDir(string oldDir, string newDir)
    {
        if (Directory.Exists(newDir) || !Directory.Exists(oldDir)) return;
        try
        {
            Directory.CreateDirectory(newDir);
            foreach (var f in Directory.EnumerateFiles(oldDir)) // 只複製設定檔；WebView2 快取會自動重建
                System.IO.File.Copy(f, Path.Combine(newDir, Path.GetFileName(f)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
