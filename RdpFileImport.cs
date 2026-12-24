using System.IO;

namespace OmniHost;

/// <summary>
/// 讀取 Windows 遠端桌面（mstsc）存的 .rdp 檔，轉成 RDP 伺服器。
/// 只取主機、Port、帳號與幾個常用選項；密碼不在 .rdp 檔裡（或是加密過的），第一次連線時再輸入。
/// </summary>
static class RdpFileImport
{
    /// <summary>讀檔失敗或沒有主機時回傳 null。</summary>
    public static ServerProfile? Load(string path)
    {
        string[] lines;
        try { lines = File.ReadAllLines(path); } // .rdp 檔常是 UTF-16（有 BOM），ReadAllLines 會自動判斷
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }

        // 每行格式「名稱:型別:值」，例如 full address:s:pc01:3390、redirectclipboard:i:1
        var v = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            int a = line.IndexOf(':');
            int b = a < 0 ? -1 : line.IndexOf(':', a + 1);
            if (b < 0) continue;
            v[line[..a].Trim()] = line[(b + 1)..].Trim();
        }

        string address = v.GetValueOrDefault("full address") ?? v.GetValueOrDefault("alternate full address") ?? "";
        var (host, port) = SplitAddress(address);
        if (host.Length == 0) return null;

        if (v.TryGetValue("server port", out var sp) && int.TryParse(sp, out int p2) && port == 3389) port = p2;
        bool On(string key, bool dflt) => v.TryGetValue(key, out var s) ? s == "1" : dflt;
        return new ServerProfile
        {
            Kind = ServerKind.Rdp,
            Name = Path.GetFileNameWithoutExtension(path),
            Host = host,
            Port = port,
            User = v.GetValueOrDefault("username") ?? "",
            RdpClipboard = On("redirectclipboard", true),
            RdpFollowSize = On("dynamic resolution", true),
            RdpAudio = !v.TryGetValue("audiomode", out var am) || am == "0", // 0 = 在本機播放
            RdpDrives = v.TryGetValue("drivestoredirect", out var dr) && dr.Length > 0, // 沒寫就不分享（同 mstsc）
        };
    }

    /// <summary>「主機」「主機:Port」「[IPv6]:Port」拆成主機與 Port（沒寫 Port 就是 3389）。</summary>
    static (string host, int port) SplitAddress(string s)
    {
        if (s.StartsWith('['))
        {
            int end = s.IndexOf(']');
            if (end < 0) return ("", 3389);
            string h = s[1..end];
            return (h, s.Length > end + 2 && s[end + 1] == ':' && int.TryParse(s[(end + 2)..], out int p6) ? p6 : 3389);
        }
        int c = s.LastIndexOf(':');
        if (c > 0 && s.IndexOf(':') == c && int.TryParse(s[(c + 1)..], out int p) && p is > 0 and < 65536) return (s[..c], p);
        return (s, 3389);
    }
}
