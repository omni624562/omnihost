namespace OmniHost;

/// <summary>
/// 匯入伺服器（.json 清單或 .rdp 檔）時的檢查：有些設定一連線就會自動生效，
/// 來路不明的檔案可以藉此在遠端執行指令、在本機開 Port、讓遠端讀到這台電腦的磁碟、
/// 把連線導到別人的跳板主機、拿到共用帳號的密碼，或讓 Windows 向外面的主機登入，
/// 所以匯入前列出來讓使用者決定要不要保留。
/// </summary>
static class ImportReview
{
    /// <summary>清掉對該類型沒有作用的設定（只有 SSH 會用到登入後指令、Port 轉送與金鑰檔，只有 RDP 會分享磁碟）。</summary>
    public static void Normalize(ServerProfile s)
    {
        if (s.Kind != ServerKind.Ssh) { s.StartupCommand = ""; s.Forwards = ""; s.SshKeyFile = ""; s.KeepSession = false; s.HostStatusBar = null; }
        if (s.Kind != ServerKind.Rdp) s.RdpDrives = false;
        if (s.UsesKeyFile) s.AccountId = null;
    }

    /// <summary>
    /// 路徑不在這台電腦的磁碟上（例如 \\主機\分享\金鑰）。讀這種檔案時 Windows 會自動向那台主機登入，
    /// 對方因此拿得到登入驗證資料；只有「磁碟代號:\…」的路徑算本機。
    /// </summary>
    public static bool IsRemotePath(string path) =>
        path.Length > 0 && !(path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/');

    public static bool IsRisky(ServerProfile s) =>
        s.StartupCommand.Trim().Length > 0 || s.Forwards.Trim().Length > 0 || s.RdpDrives || IsRemotePath(s.SshKeyFile) || AccountStore.Find(s.AccountId) != null;

    public static void Clear(ServerProfile s)
    {
        s.StartupCommand = "";
        s.Forwards = "";
        s.RdpDrives = false;
        s.AccountId = null;
        if (IsRemotePath(s.SshKeyFile)) s.SshKeyFile = "";
    }

    /// <summary>要請使用者確認的一項：一台伺服器或一條 SSH tunnel、它帶有的設定，以及選「否」時怎麼清除。</summary>
    public sealed record Entry(string Title, List<string> Lines, Action Clear);

    /// <summary>一個確認視窗最多列幾項；超過就分成幾個視窗，每個視窗的回答只管它列出來的那幾項。</summary>
    public const int PageSize = 6;

    /// <summary>找出要確認的項目。tunnels 是這次會一起加入的 SSH tunnel：有伺服器經由它連線，或它的金鑰檔不在本機，就要確認。</summary>
    public static List<Entry> Find(List<ServerProfile> servers, List<TunnelProfile> tunnels)
    {
        var list = new List<Entry>();
        foreach (var s in servers.Where(IsRisky))
        {
            var lines = new List<string>();
            if (s.StartupCommand.Trim().Length > 0) lines.Add(L.T("登入後執行：") + Short(s.StartupCommand, 200));
            if (s.Forwards.Trim().Length > 0) lines.Add(L.T("Port 轉送：") + Short(s.Forwards, 120));
            if (ServerProfile.ParseForwards(s.Forwards)?.Any(f => f.Kind == ServerProfile.ForwardKind.Remote) == true)
                lines.Add(L.T("其中的遠端轉送（R）會讓遠端主機連到這台電腦或它的區域網路"));
            if (s.RdpDrives) lines.Add(L.T("分享本機磁碟"));
            if (IsRemotePath(s.SshKeyFile)) lines.Add(L.T("金鑰檔不在這台電腦上：") + Short(s.SshKeyFile, 120));
            // 連線時會把這台電腦上存的共用密碼送給檔案裡指定的主機
            if (AccountStore.Find(s.AccountId) is { } account) lines.Add(L.T("用這台電腦的共用帳號登入：") + Short(account.Label, 120));
            list.Add(new Entry(Short(L.F($"{s.DisplayName}（{s.Address}）"), 80), lines, () => Clear(s)));
        }
        foreach (var t in tunnels)
        {
            var users = servers.Where(s => s.TunnelId == t.Id).ToList();
            bool key = t.UseKeyFile && IsRemotePath(t.KeyFile);
            if (users.Count == 0 && !key) continue;
            var lines = new List<string>();
            if (users.Count > 0) lines.Add(L.F($"有 {users.Count} 台匯入的伺服器經由它連線"));
            if (key) lines.Add(L.T("金鑰檔不在這台電腦上：") + Short(t.KeyFile, 120));
            list.Add(new Entry(Short(L.T("跳板主機：") + L.F($"{t.DisplayName}（{t.Address}）"), 80), lines, () =>
            {
                foreach (var s in users) s.TunnelId = null; // 改成直接連線
                if (key) { t.KeyFile = ""; t.UseKeyFile = false; }
            }));
        }
        return list;
    }

    /// <summary>確認視窗的文字：列出這一頁的項目與各自的設定。total 是全部要確認的項數。</summary>
    public static string Describe(List<Entry> shown, int total)
    {
        var text = new System.Text.StringBuilder(L.F($"匯入的內容有 {total} 項帶有連線時自動生效的設定："));
        text.Append('\n');
        foreach (var e in shown)
        {
            text.Append("\n• ").Append(Visible(e.Title));
            foreach (string line in e.Lines) text.Append("\n      ").Append(Visible(line));
        }
        text.Append("\n\n").Append(L.T("來源不明或看不懂上面的內容時，請選「清除這些設定後匯入」。"));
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
