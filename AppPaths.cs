using System.IO;

namespace VncPiViewer;

/// <summary>
/// 設定檔存放位置：預設 %APPDATA%\VncPiViewer。
/// 設定環境變數 VNCPIVIEWER_DATA 可改到其他資料夾（自動化測試用，避免碰到使用者的真實設定）。
/// </summary>
static class AppPaths
{
    public static readonly string DataDir =
        Environment.GetEnvironmentVariable("VNCPIVIEWER_DATA") is { Length: > 0 } dir
            ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VncPiViewer");

    public static string File(string name) => Path.Combine(DataDir, name);

    /// <summary>
    /// 認證管理員的項目前綴。改用其他資料夾時加上該資料夾的雜湊，
    /// 測試建立或刪除的密碼不會碰到使用者真正存的密碼。
    /// </summary>
    public static readonly string CredentialPrefix =
        Environment.GetEnvironmentVariable("VNCPIVIEWER_DATA") is { Length: > 0 } dir
            ? "VncPiViewer-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                  System.Text.Encoding.UTF8.GetBytes(dir.ToLowerInvariant())))[..8]
            : "VncPiViewer";
}
