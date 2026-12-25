using System.IO;
using System.Text.RegularExpressions;

namespace OmniHost;

/// <summary>
/// 從別的 SSH 用戶端匯入伺服器：OpenSSH 的設定檔（~/.ssh/config）與 PuTTY 儲存的工作階段。
/// 只讀主機、Port、帳號與金鑰檔；其他設定（ProxyJump、轉送等）不匯入。讀到的都是文字設定，不會執行任何東西。
/// </summary>
static class SshImport
{
    /// <summary>
    /// 解析 OpenSSH 設定檔的內容。只匯入寫明名稱的 Host（含 *、?、! 的樣式不是一台主機，但它們底下的設定會套用到符合的主機）。
    /// 和 ssh 一樣，同一個設定以最先出現的為準。Match 區塊與 Include 不處理。
    /// home 是使用者的家目錄（展開金鑰檔路徑的 ~ 用）；金鑰檔不存在就不填，改用密碼登入。
    /// </summary>
    public static List<ServerProfile> FromOpenSsh(string text, string home)
    {
        var blocks = new List<(string[] Patterns, List<(string Key, string Value)> Options)> { (["*"], []) }; // 第一塊：寫在所有 Host 之前的設定
        bool inMatch = false;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var m = Regex.Match(line, @"^(\S+?)(?:\s*=\s*|\s+)(.*)$");
            if (!m.Success) continue;
            string key = m.Groups[1].Value.ToLowerInvariant(), value = m.Groups[2].Value.Trim();
            if (key == "match") { inMatch = true; continue; }
            if (key == "host")
            {
                inMatch = false;
                blocks.Add((Regex.Matches(value, "\"([^\"]*)\"|(\\S+)").Select(x => x.Groups[1].Success ? x.Groups[1].Value : x.Groups[2].Value).ToArray(), []));
                continue;
            }
            if (!inMatch) blocks[^1].Options.Add((key, value.Trim('"')));
        }

        static bool Like(string pattern, string name) =>
            Regex.IsMatch(name, "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase);
        static bool Applies(string[] patterns, string name) =>
            patterns.Any(p => !p.StartsWith('!') && Like(p, name)) && !patterns.Any(p => p.StartsWith('!') && Like(p[1..], name));

        var result = new List<ServerProfile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string alias in blocks.Skip(1).SelectMany(b => b.Patterns).Where(p => p.IndexOfAny(['*', '?', '!']) < 0))
        {
            if (!seen.Add(alias)) continue;
            var set = new Dictionary<string, string>();
            foreach (var block in blocks.Where(b => Applies(b.Patterns, alias)))
                foreach (var (key, value) in block.Options) set.TryAdd(key, value);
            string host = set.GetValueOrDefault("hostname", alias).Replace("%h", alias).Replace("%%", "%");
            string user = set.GetValueOrDefault("user", Environment.UserName); // ssh 沒寫 User 時用本機的使用者名稱
            if (!int.TryParse(set.GetValueOrDefault("port", "22"), out int port) || port is < 1 or > 65535) port = 22;
            if (host.Length == 0 || host.Any(char.IsWhiteSpace) || user.Any(char.IsWhiteSpace)) continue;
            var profile = new ServerProfile { Kind = ServerKind.Ssh, Name = alias == host ? "" : alias, Host = host, Port = port, User = user };
            if (set.TryGetValue("identityfile", out string? key0))
            {
                string path = key0.Replace("%d", home).Replace("%u", Environment.UserName).Replace("%h", host).Replace("%r", user).Replace("%%", "%");
                if (path.StartsWith("~/") || path.StartsWith("~\\")) path = Path.Combine(home, path[2..]);
                path = path.Replace('/', '\\');
                if (File.Exists(path)) profile.SshKeyFile = path;
            }
            result.Add(profile);
        }
        return result;
    }

    /// <summary>PuTTY 的一個工作階段 → 伺服器。只收 SSH；主機寫成「帳號@主機」的也拆開。沒有帳號的不匯入（回傳 null）。</summary>
    public static ServerProfile? FromPuttySession(string name, string? protocol, string? hostName, int port, string? userName)
    {
        if (!string.Equals(protocol, "ssh", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(hostName)) return null;
        var (host, hostUser, _) = ServerProfile.SplitHost(hostName);
        string user = !string.IsNullOrWhiteSpace(userName) ? userName.Trim() : hostUser ?? "";
        if (host.Length == 0 || user.Length == 0 || host.Any(char.IsWhiteSpace) || user.Any(char.IsWhiteSpace)) return null;
        return new ServerProfile { Kind = ServerKind.Ssh, Name = name == host ? "" : name, Host = host, Port = port is >= 1 and <= 65535 ? port : 22, User = user };
    }

    /// <summary>讀這位使用者的 PuTTY 工作階段（登錄檔，唯讀）。Skipped = 是 SSH 但沒有帳號而沒匯入的數量。</summary>
    public static (List<ServerProfile> Servers, int Skipped) FromPutty()
    {
        var list = new List<ServerProfile>();
        int skipped = 0;
        using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\SimonTatham\PuTTY\Sessions");
        foreach (string sub in root?.GetSubKeyNames() ?? [])
        {
            string name = Uri.UnescapeDataString(sub);
            if (name == "Default Settings") continue;
            using var key = root!.OpenSubKey(sub);
            if (key == null) continue;
            string? protocol = key.GetValue("Protocol") as string, host = key.GetValue("HostName") as string;
            var s = FromPuttySession(name, protocol, host, key.GetValue("PortNumber") as int? ?? 22, key.GetValue("UserName") as string);
            if (s != null) list.Add(s);
            else if (string.Equals(protocol, "ssh", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(host)) skipped++;
        }
        return (list, skipped);
    }
}
