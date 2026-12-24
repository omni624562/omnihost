namespace OmniHost;

/// <summary>
/// 匯入伺服器（.json 清單或 .rdp 檔）時的檢查：有些設定一連線就會自動生效，
/// 來路不明的檔案可以藉此在遠端執行指令、在本機開 Port，或讓遠端讀到這台電腦的磁碟，
/// 所以匯入前列出來讓使用者決定要不要保留。
/// </summary>
static class ImportReview
{
    /// <summary>清掉對該類型沒有作用的設定（只有 SSH 會用到登入後指令與 Port 轉送，只有 RDP 會分享磁碟）。</summary>
    public static void Normalize(ServerProfile s)
    {
        if (s.Kind != ServerKind.Ssh) { s.StartupCommand = ""; s.Forwards = ""; }
        if (s.Kind != ServerKind.Rdp) s.RdpDrives = false;
    }

    public static bool IsRisky(ServerProfile s) =>
        s.StartupCommand.Trim().Length > 0 || s.Forwards.Trim().Length > 0 || s.RdpDrives;

    public static void Clear(ServerProfile s)
    {
        s.StartupCommand = "";
        s.Forwards = "";
        s.RdpDrives = false;
    }

    /// <summary>確認視窗的文字：每台伺服器列出會自動生效的設定。</summary>
    public static string Describe(List<ServerProfile> risky)
    {
        const int max = 6;
        var text = new System.Text.StringBuilder(L.F($"有 {risky.Count} 台伺服器帶有連線時自動生效的設定："));
        text.Append('\n');
        foreach (var s in risky.Take(max))
        {
            text.Append("\n• ").Append(Visible(Short(L.F($"{s.DisplayName}（{s.Address}）"), 80)));
            if (s.StartupCommand.Trim().Length > 0) text.Append("\n      ").Append(L.T("登入後執行：")).Append(Visible(Short(s.StartupCommand, 200)));
            if (s.Forwards.Trim().Length > 0) text.Append("\n      ").Append(L.T("Port 轉送：")).Append(Visible(Short(s.Forwards, 120)));
            if (s.RdpDrives) text.Append("\n      ").Append(L.T("分享本機磁碟"));
        }
        if (risky.Count > max) text.Append(L.F($"\n…等 {risky.Count} 個"));
        text.Append("\n\n").Append(L.T("來源不明或看不懂上面的內容時，請選「否」。"));
        text.Append("\n\n").Append(L.T("是：照原樣匯入\n否：匯入，但清除上面這些設定\n取消：不匯入"));
        return text.ToString();
    }

    /// <summary>太長就截斷，並註明總長度（避免把內容藏在看不到的後半段）。</summary>
    static string Short(string s, int max) =>
        s.Length <= max ? s : s[..max] + L.F($"…（共 {s.Length} 個字元，未完整顯示）");

    /// <summary>換行與其他控制字元換成看得見的符號，避免確認視窗的內容被排版騙過。</summary>
    public static string Visible(string s) =>
        string.Concat(s.Replace("\r\n", "\n").Select(c =>
            c is '\n' or '\r' ? '↵'
            : char.IsControl(c) || c is '\u2028' or '\u2029' or '\u202D' or '\u202E' ? '?'
            : c));
}
