using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OmniHost;

/// <summary>
/// 卡片資料的共同基底：Notify() 通知畫面重新讀取所有屬性，
/// 讓卡片清單不必整個重建（重建會讓協助工具讀不到卡片上的按鈕）。
/// </summary>
public abstract class CardItem : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    public void Notify() => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(string.Empty));
}

public enum ServerKind { Vnc, Rdp, Ssh }

/// <summary>一台已儲存的伺服器。密碼不在這裡，存在 Windows 認證管理員（以主機:Port 為鍵）。</summary>
public sealed partial class ServerProfile : CardItem
{
    /// <summary>固定識別碼（工作列跳躍清單用）；舊設定檔沒有時載入後補上並存檔。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>快速連線面板「直接連線」開的：沒有存進伺服器清單，也不記密碼。</summary>
    [JsonIgnore] public bool Temporary { get; set; }
    public ServerKind Kind { get; set; } = ServerKind.Vnc;
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    /// <summary>首頁磚的群組（空白 = 不分組）。</summary>
    public string Group { get; set; } = "";
    public int Port { get; set; } = 5900;
    public string User { get; set; } = "";
    public bool PreferTight { get; set; } = true;
    /// <summary>VNC 唯讀：只看畫面，不送出滑鼠、鍵盤與剪貼簿，也不改遠端的解析度。</summary>
    public bool ViewOnly { get; set; }

    // RDP 選項（只對 RDP 有效）
    public bool RdpClipboard { get; set; } = true;
    public bool RdpFollowSize { get; set; } = true;
    public bool RdpAudio { get; set; } = true;
    /// <summary>分享本機磁碟給遠端；遠端因此讀得到這台電腦的檔案，所以預設關閉。</summary>
    public bool RdpDrives { get; set; }

    // SSH 選項：有金鑰檔就用金鑰登入，否則用密碼
    public string SshKeyFile { get; set; } = "";

    public static int DefaultPort(ServerKind kind) => kind switch { ServerKind.Rdp => 3389, ServerKind.Ssh => 22, _ => 5900 };
    [JsonIgnore] public string KindText => Kind switch { ServerKind.Rdp => "RDP", ServerKind.Ssh => "SSH", _ => "VNC" };
    /// <summary>SSH 伺服器的卡片多一顆「檔案」（SFTP）。</summary>
    [JsonIgnore] public bool IsSsh => Kind == ServerKind.Ssh;
    /// <summary>SSH 用金鑰檔登入時不需要密碼。</summary>
    [JsonIgnore] public bool UsesKeyFile => Kind == ServerKind.Ssh && SshKeyFile.Length > 0;
    /// <summary>用密碼登入的 SSH 伺服器可以設定免密碼登入（金鑰）。</summary>
    [JsonIgnore] public bool CanSetupKey => Kind == ServerKind.Ssh && SshKeyFile.Length == 0 && !UsesJumpShell;
    public bool RememberPassword { get; set; }
    /// <summary>用哪個共用登入帳號（null = 帳號密碼只用在這一台）。有值時 User 和那個帳號相同，RememberPassword 是 false。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Guid? AccountId { get; set; }
    /// <summary>已儲存的密碼：共用帳號的，或這一台自己的；沒有就是 null。</summary>
    public string? LoadPassword() => AccountId is { } id ? AccountStore.Password(id) : CredentialStore.Load(KeyHost, Port);
    public DateTime? LastConnected { get; set; }
    /// <summary>經由哪條 SSH tunnel（null = 直接連線）；主機與 Port 從跳板的角度看。</summary>
    public Guid? TunnelId { get; set; }
    /// <summary>跳板主機不允許轉接時：登入跳板主機後執行 ssh 登入這一台，和自己輸入 ssh 一樣。</summary>
    public bool SshOnJump { get; set; }
    [JsonIgnore] public bool UsesJumpShell => SshOnJump && Kind == ServerKind.Ssh && TunnelId != null;
    /// <summary>有檔案（SFTP）分頁；從跳板主機執行 ssh 時沒有。</summary>
    [JsonIgnore] public bool HasFiles => IsSsh && !UsesJumpShell;
    /// <summary>這台電腦上的 Hyper-V 虛擬機名稱（選填）；有值時磚的選單可以啟動虛擬機。</summary>
    public string VmName { get; set; } = "";

    /// <summary>要啟動的虛擬機：有填就用填的；主機是 Hyper-V 預設交換器的 *.mshome.net 時，用主機名稱猜。</summary>
    [JsonIgnore] public string VmTarget =>
        VmName.Length > 0 ? VmName
        : TunnelId == null && Host.EndsWith(".mshome.net", StringComparison.OrdinalIgnoreCase) ? Host[..Host.IndexOf('.')] : "";
    [JsonIgnore] public bool CanStartVm => VmTarget.Length > 0;

    /// <summary>網路卡位址（Wake-on-LAN 用，選填）；在同一個區域網路連上過一次會自動填入。</summary>
    public string MacAddress { get; set; } = "";
    /// <summary>直接連線且有網路卡位址的實體電腦，可以用 Wake-on-LAN 喚醒。</summary>
    [JsonIgnore] public bool CanWake => TunnelId == null && !CanStartVm && WakeOnLan.ParseMac(MacAddress) != null;
    /// <summary>離線又能喚醒時，點磚會先喚醒。</summary>
    /// <summary>
    /// 主機欄寫成「帳號@主機」或「主機:Port」時拆開；沒有的部分回傳 null。
    /// IPv6 位址（不只一個冒號）不拆。
    /// </summary>
    public static (string Host, string? User, string? Port) SplitHost(string text)
    {
        string host = text.Trim();
        string? user = null, port = null;
        int at = host.LastIndexOf('@');
        if (at > 0 && at < host.Length - 1) (user, host) = (host[..at], host[(at + 1)..]);
        if (host.Split(':') is [var name, var p] && name.Length > 0 && int.TryParse(p, out int n) && n is >= 1 and <= 65535) (host, port) = (name, p);
        return (host, user, port);
    }

    [JsonIgnore] public bool WakeCanBoot => CanWake && Online == false;

    /// <summary>
    /// SSH 的 Port 轉送，多組用逗號分開，終端機分頁連線期間有效：
    /// 「8080:localhost:80」本機轉送（同 ssh -L）、「R9000:localhost:3000」遠端轉送（同 ssh -R）、「D1080」SOCKS 代理（同 ssh -D）。
    /// </summary>
    public string Forwards { get; set; } = "";

    /// <summary>主機總覽要另外檢查憑證的網址，用逗號分開，例如「www.example.com, shop.example.com:8443」。主機自己的 443 port 一定會查。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CertSites { get; set; }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:https://)?([A-Za-z0-9](?:[A-Za-z0-9.-]{0,251}[A-Za-z0-9])?)(?::(\d{1,5}))?/?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex Site();

    /// <summary>拆開檢查憑證的網址；有看不懂的，或超過 10 個就回傳 null。會放進主機上執行的指令，所以只接受英數字、點和減號。</summary>
    public static List<(string Host, int Port)>? ParseSites(string? text)
    {
        var sites = new List<(string, int)>();
        foreach (string part in (text ?? "").Split([',', '，', ' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Site().Match(part) is not { Success: true } m) return null;
            int port = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 443;
            if (port is < 1 or > 65535) return null;
            sites.Add((m.Groups[1].Value, port));
        }
        return sites.Count > 10 ? null : [.. sites.Distinct()];
    }

    /// <summary>SSH 終端機分頁登入後自動執行的指令（空白則不執行）。</summary>
    public string StartupCommand { get; set; } = "";

    /// <summary>SSH 終端機在遠端的 tmux 裡執行，斷線後再連會接回原本的畫面與執行中的程式（主機要有 tmux）。</summary>
    public bool KeepSession { get; set; }

    /// <summary>終端機底部的主機狀態列：true 顯示、false 不顯示、null 跟著設定。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? HostStatusBar { get; set; }

    /// <summary>SSH 終端機分頁登入後自動開始記錄輸出（同標題列的「開始記錄」）。</summary>
    public bool AutoLog { get; set; }

    /// <summary>SFTP 的常用路徑（遠端資料夾）。</summary>
    public List<string> RemotePlaces { get; set; } = [];

    /// <summary>SFTP 記住的左右資料夾。Side 是左邊那一台主機，null = 這台電腦。</summary>
    public sealed record FolderPair(string Name, string Left, string Right, Guid? Side = null);
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<FolderPair>? FolderPairs { get; set; }

    /// <summary>SSH 終端機字型大小（0 = 設定裡的終端機字級）；在終端機按 Ctrl＋滾輪等調整時記下來。</summary>
    public int TerminalFontSize { get; set; }

    /// <summary>SSH 終端機配色（空白 = Campbell，FollowApp = 跟隨程式的配色）。</summary>
    public string TerminalTheme { get; set; } = "";

    /// <summary>SSH 終端機字型（空白 = 設定裡的字型）；這台電腦沒有這個字型時用預設的。</summary>
    public string TerminalFont { get; set; } = "";

    /// <summary>SSH 終端機標出 error、failed、warning 等字（只改顯示的顏色）。</summary>
    public bool TerminalHighlight { get; set; } = true;

    /// <summary>SSH 終端機往上捲可以看到幾行。</summary>
    public int TerminalScrollback { get; set; } = ScrollbackChoices[1];
    public static readonly int[] ScrollbackChoices = [1000, 5000, 20000, 50000];

    /// <summary>全螢幕時浮動圓鈕在遠端畫面上的相對位置（0～1）；沒拖過 = null，用共用位置。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? HandleX { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? HandleY { get; set; }

    /// <summary>顏色標籤（空白 = 無）：磚上方與分頁標題顯示色條，例如正式機設紅色以免打錯台。</summary>
    public string ColorTag { get; set; } = "";

    /// <summary>備註（可多行，純文字）：滑鼠停在磚上時顯示，首頁搜尋也找得到。</summary>
    public string Note { get; set; } = "";
    [JsonIgnore] public bool HasNote => Note.Length > 0;

    /// <summary>可選的顏色標籤：鍵、名稱與顏色。紅、綠刻意不用連線狀態的那兩個顏色（StateError、StateOk），標籤才不會被看成狀態。</summary>
    public static readonly (string Key, string Name, System.Windows.Media.Color Color)[] ColorTags =
    [
        ("", L.T("無"), System.Windows.Media.Colors.Transparent),
        ("red", L.T("紅"), System.Windows.Media.Color.FromRgb(0xD1, 0x2F, 0x64)),
        ("orange", L.T("橙"), System.Windows.Media.Color.FromRgb(0xE8, 0x83, 0x3A)),
        ("yellow", L.T("黃"), System.Windows.Media.Color.FromRgb(0xE5, 0xB9, 0x2E)),
        ("green", L.T("綠"), System.Windows.Media.Color.FromRgb(0x78, 0xB4, 0x1E)),
        ("blue", L.T("藍"), System.Windows.Media.Color.FromRgb(0x37, 0x8A, 0xDD)),
        ("purple", L.T("紫"), System.Windows.Media.Color.FromRgb(0x7F, 0x77, 0xDD)),
    ];

    /// <summary>顏色標籤的畫刷（沒設定 = null）。</summary>
    [JsonIgnore] public System.Windows.Media.Brush? ColorBrush =>
        ColorTag.Length > 0 && Array.FindIndex(ColorTags, c => c.Key == ColorTag) is int i and > 0
            ? new System.Windows.Media.SolidColorBrush(ColorTags[i].Color) : null;
    [JsonIgnore] public bool HasColor => ColorBrush != null;

    public const string FollowApp = "app";

    /// <summary>終端機配色的名稱、鍵與底色（底色給分頁標題等跟終端機同色的地方用；跟隨程式的看 Appearance）。</summary>
    public static readonly (string Key, string Name, System.Windows.Media.Color Back)[] TerminalThemes =
    [
        ("", L.T("Campbell（預設）"), System.Windows.Media.Color.FromRgb(0x0C, 0x0C, 0x0C)),
        (FollowApp, L.T("跟隨程式"), default),
        ("one-half-dark", "One Half Dark", System.Windows.Media.Color.FromRgb(0x28, 0x2C, 0x34)),
        ("solarized-dark", "Solarized Dark", System.Windows.Media.Color.FromRgb(0x00, 0x2B, 0x36)),
        ("tango-dark", "Tango Dark", System.Windows.Media.Color.FromRgb(0x00, 0x00, 0x00)),
        ("dracula", "Dracula", System.Windows.Media.Color.FromRgb(0x28, 0x2A, 0x36)),
    ];

    /// <summary>
    /// 這台電腦的等寬字型名稱（終端機字型的選項）。要逐一讀字型檔比較字寬，第一次比較久，所以在背景執行、只查一次。
    /// </summary>
    public static Task<List<string>> MonospaceFonts => _monospaceFonts ??= Task.Run(() =>
        System.Windows.Media.Fonts.SystemFontFamilies.Where(IsMonospace).Select(f => f.Source).Order(StringComparer.OrdinalIgnoreCase).ToList());
    static Task<List<string>>? _monospaceFonts;

    /// <summary>這台電腦可以拿來顯示文字的字型（不含符號字型）；同樣在背景查一次。</summary>
    public static Task<List<string>> TextFonts => _textFonts ??= Task.Run(() => System.Windows.Media.Fonts.SystemFontFamilies.Where(IsText).Select(f => f.Source).Order(StringComparer.OrdinalIgnoreCase).ToList());
    static Task<List<string>>? _textFonts;

    static bool IsText(System.Windows.Media.FontFamily family)
    {
        try
        {
            var face = new System.Windows.Media.Typeface(family, System.Windows.FontStyles.Normal, System.Windows.FontWeights.Normal, System.Windows.FontStretches.Normal);
            return face.TryGetGlyphTypeface(out var glyphs) && !glyphs.Symbol && glyphs.CharacterToGlyphMap.ContainsKey('A');
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return false; } // 壞掉或讀不到的字型
    }

    static bool IsMonospace(System.Windows.Media.FontFamily family)
    {
        try
        {
            var face = new System.Windows.Media.Typeface(family, System.Windows.FontStyles.Normal, System.Windows.FontWeights.Normal, System.Windows.FontStretches.Normal);
            if (!face.TryGetGlyphTypeface(out var glyphs) || glyphs.Symbol) return false;
            double? Width(char c) => glyphs.CharacterToGlyphMap.TryGetValue(c, out ushort g) ? glyphs.AdvanceWidths[g] : null;
            return Width('i') is { } w && "WMl.0".All(c => Width(c) is { } other && Math.Abs(other - w) < 0.001);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return false; } // 壞掉或讀不到的字型
    }

    public enum ForwardKind { Local, Remote, Socks }
    /// <summary>一組轉送：Port 是開始聽的 Port（Remote 在遠端，其他在這台電腦），Host:TargetPort 是轉到哪裡（SOCKS 沒有）。</summary>
    public readonly record struct Forward(ForwardKind Kind, int Port, string Host = "", int TargetPort = 0);

    /// <summary>
    /// 解析 Port 轉送設定；「8080:80」等同 8080:localhost:80。照 ssh 指令寫成「-D 1080」「-R 9000:…」「-L 8080:…」也可以。
    /// 格式錯誤回傳 null。
    /// </summary>
    public static List<Forward>? ParseForwards(string text)
    {
        var list = new List<Forward>();
        text = ForwardPrefix().Replace(text, "$1"); // 「-D 1080」「D:1080」→「D1080」
        foreach (var entry in text.Split([',', '，', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kind = char.ToUpperInvariant(entry[0]) switch { 'D' => ForwardKind.Socks, 'R' => ForwardKind.Remote, _ => ForwardKind.Local };
            var f = (char.IsAsciiLetter(entry[0]) && char.ToUpperInvariant(entry[0]) is 'D' or 'R' or 'L' ? entry[1..] : entry).Split(':');
            if (!int.TryParse(f[0], out int listen) || listen is < 1 or > 65535) return null;
            if (kind == ForwardKind.Socks)
            {
                if (f.Length != 1) return null;
                list.Add(new(kind, listen));
                continue;
            }
            if (f.Length == 2) f = [f[0], "localhost", f[1]];
            if (f.Length != 3 || f[1].Length == 0 || !int.TryParse(f[2], out int port) || port is < 1 or > 65535) return null;
            list.Add(new(kind, listen, f[1], port));
        }
        return list;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<=^|[,，\s])-?([LRD])[\s:]*(?=\d)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex ForwardPrefix();

    /// <summary>剛啟動虛擬機、等它開機完成後自動連線。</summary>
    [JsonIgnore] public bool Booting { get; set; }

    /// <summary>卡片上顯示的「經由」文字，由主視窗依 tunnel 名稱填入。</summary>
    [JsonIgnore] public string ViaText { get; set; } = L.T("直接連線");

    /// <summary>磚上的連線狀態（""、Connecting、Connected、Ended），由主視窗依開著的分頁填入。</summary>
    [JsonIgnore] public string TileStatus { get; set; } = "";
    /// <summary>有分頁時磚上顯示的狀態文字（取代「經由」那一行）。</summary>
    [JsonIgnore] public string TileText { get; set; } = "";
    /// <summary>有開著的 SSH 終端機分頁：磚的選單才顯示「再開一個分頁」。</summary>
    [JsonIgnore] public bool HasTerminal { get; set; }
    /// <summary>主機是否在線上（null = 還沒檢查或經由 tunnel 不檢查），由主視窗定期填入。</summary>
    [JsonIgnore] public bool? Online { get; set; }
    /// <summary>磚上的線上狀態小點：""（不顯示）、Online、Offline；有連線狀態文字時不顯示。</summary>
    [JsonIgnore] public string OnlineState => TileText.Length > 0 || Online is null ? "" : Online == true ? "Online" : "Offline";
    [JsonIgnore] public string SubText =>
        TileText.Length > 0 ? TileText : VmStateText ?? (WakeCanBoot ? L.T("離線 · 按一下喚醒") : null) ?? (Online is { } on ? (on ? L.T("線上 · ") : L.T("離線 · ")) + KindText : ViaText);

    /// <summary>連不上時查到的 Hyper-V 虛擬機狀態（Off、Saved、Paused…；null = 沒查或查不到），由主視窗定期填入。</summary>
    [JsonIgnore] public string? VmState { get; set; }
    /// <summary>虛擬機關機或已儲存時，點磚會先開機。</summary>
    [JsonIgnore] public bool VmCanBoot => CanStartVm && VmState is "Off" or "Saved";
    [JsonIgnore] string? VmStateText => VmState switch
    {
        "Off" => L.T("已關機 · 按一下開機"),
        "Saved" => L.T("已儲存 · 按一下開機"),
        "Paused" => L.T("虛擬機已暫停"),
        _ => null,
    };

    /// <summary>
    /// 認證管理員與 known_hosts 用的主機鍵。經由 tunnel 時主機常是 localhost，
    /// 加上 tunnel 識別碼，避免不同跳板後面的伺服器互相衝突。
    /// </summary>
    [JsonIgnore] public string KeyHost => TunnelId is { } t ? $"{Host}~{t:N}" : Host;

    /// <summary>SSH 主機金鑰在 known_hosts 的鍵。從跳板主機執行 ssh 時，對方可能出示另一種金鑰，所以分開記。</summary>
    [JsonIgnore] public string HostKeyName => $"ssh:{KeyHost}{(UsesJumpShell ? "~ssh" : "")}:{Port}";

    [JsonIgnore] public string DisplayName => Name.Length > 0 ? Name : Host;
    [JsonIgnore] public string Address => (User.Length > 0 ? User + "@" : "") + Host + (Port == DefaultPort(Kind) ? "" : ":" + Port);
    [JsonIgnore] public string LastConnectedText =>
        LastConnected is { } t ? L.T("上次連線：") + t.ToString("yyyy/MM/dd HH:mm") : L.T("尚未連線");
    /// <summary>清單檢視的上次連線：今天、昨天寫時間，更早只寫日期。</summary>
    [JsonIgnore] public string LastConnectedShort => LastConnected is not { } t ? L.T("尚未連線")
        : t.Date == DateTime.Today ? L.F($"今天 {t:HH:mm}") : t.Date == DateTime.Today.AddDays(-1) ? L.F($"昨天 {t:HH:mm}") : t.ToString("yyyy/MM/dd");
}

/// <summary>卡片清單最後的「新增伺服器」項目。</summary>
/// <summary>首頁的群組標題：按一下收合或展開，把磚拖上去可移進這個群組。</summary>
public sealed class GroupHeader(string name) : CardItem
{
    public string Name { get; } = name;
    public bool Collapsed { get; set; }
    public string CountText { get; set; } = "";
    public string Glyph => Collapsed ? "\uE76C" : "\uE70D"; // 收合：向右箭頭；展開：向下箭頭
}

public sealed class AddServerItem
{
    public static readonly AddServerItem Instance = new();
}

/// <summary>
/// 伺服器清單存在 %APPDATA%\OmniHost\servers.json。
/// 每天第一次存檔前，把原本的檔案備份到 backup 資料夾，保留最近 7 份；檔案壞掉時用最新的備份還原。
/// </summary>
static class ServerStore
{
    const int KeepBackups = 7;
    static readonly string Dir = AppPaths.DataDir;
    static readonly string BackupDir = Path.Combine(AppPaths.DataDir, "backup");
    static readonly string FilePath = AppPaths.File("servers.json");
    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>這次啟動時清單讀不出來：發生了什麼事，要告訴使用者；正常時是 null。</summary>
    public static string? Problem;

    public static List<ServerProfile> Load()
    {
        if (!File.Exists(FilePath)) return [];
        if (Read(FilePath) is { } list)
        {
            if (list.Count > 0 && !File.ReadAllText(FilePath).Contains("""Id""")) Save(list); // 舊設定檔：存下剛產生的 Id
            return list;
        }
        // 讀不出來：先留下原本的檔案，再用最新的備份
        string kept = $"servers-damaged-{DateTime.Now:yyyyMMdd-HHmmss}.json";
        try { File.Copy(FilePath, Path.Combine(Dir, kept), true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { kept = "servers.json"; }
        foreach (string file in Backups())
            if (Read(file) is { Count: > 0 } saved)
            {
                Problem = L.F($"伺服器清單的檔案損壞，讀不出來。已改用 {File.GetLastWriteTime(file):yyyy/MM/dd HH:mm} 的備份，共 {saved.Count} 台；之後的修改可能不在裡面。") +
                          "\n\n" + L.F($"原本的檔案留在：{Path.Combine(Dir, kept)}");
                Save(saved);
                return saved;
            }
        Problem = L.T("伺服器清單的檔案損壞，讀不出來，也沒有可以用的備份，所以清單是空的。") + "\n\n" + L.F($"原本的檔案留在：{Path.Combine(Dir, kept)}");
        return [];
    }

    /// <summary>讀不出來時回傳 null。檔案剛好被別的程式（例如防毒軟體）占用時稍等再試，不要當成損壞。</summary>
    static List<ServerProfile>? Read(string path)
    {
        for (int i = 0; ; i++)
            try { return JsonSerializer.Deserialize<List<ServerProfile>>(File.ReadAllText(path)) ?? []; }
            catch (JsonException) { return null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (i == 10) return null;
                Thread.Sleep(100);
            }
    }

    /// <summary>備份檔，新的在前。</summary>
    static List<string> Backups() =>
        Directory.Exists(BackupDir) ? [.. Directory.GetFiles(BackupDir, "servers-*.json").OrderByDescending(f => f, StringComparer.Ordinal)] : [];

    static void BackUp()
    {
        string today = Path.Combine(BackupDir, $"servers-{DateTime.Now:yyyyMMdd}.json");
        if (File.Exists(today) || !File.Exists(FilePath) || Read(FilePath) is not { Count: > 0 }) return; // 空的或壞掉的不備份，免得擠掉好的
        Directory.CreateDirectory(BackupDir);
        File.Copy(FilePath, today);
        foreach (string old in Backups().Skip(KeepBackups)) File.Delete(old);
    }

    /// <summary>存檔後通知（更新工作列跳躍清單）。</summary>
    public static event Action<List<ServerProfile>>? Saved;

    public static void Save(List<ServerProfile> servers)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            try { BackUp(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 不能備份也要存檔
            // 先完整寫到另一個檔案再換過去：寫到一半當機或停電，原本的清單還在
            string temp = FilePath + ".tmp";
            using (var file = File.Create(temp))
            {
                JsonSerializer.Serialize(file, servers, Options);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Saved?.Invoke(servers);
    }
}
