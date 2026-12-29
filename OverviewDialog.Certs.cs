using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace OmniHost;

/// <summary>主機總覽：網站（HTTPS）憑證什麼時候到期。由主機自己用 openssl 連過去看，不更改任何東西。</summary>
public partial class OverviewDialog
{
    /// <summary>Site 是使用者填的網址；空字串 = 主機自己的 443 port。Ends 是 null 代表讀不到。</summary>
    internal sealed record Cert(string Site, string Name, DateTimeOffset? Ends)
    {
        /// <summary>還有幾天；負數 = 已經過期。</summary>
        public int Days => (int)Math.Floor((Ends!.Value - DateTimeOffset.UtcNow).TotalDays);
        public bool Soon => Ends != null && Days <= CertWarn;
        public bool Urgent => Ends != null && Days <= CertBad;
    }

    internal const int CertWarn = 30, CertBad = 7;
    const string CertMark = "omnihost-certs", NoOpenSsl = "omnihost-no-openssl";

    /// <summary>
    /// 每個網址各印一行「編號 到期日 名稱」，同時查，最多等 5 秒。openssl 只讀憑證，不送出要求。
    /// 網址先檢查過只有英數字、點、減號和 Port，不會被當成指令。
    /// </summary>
    internal static string CertCommand(ServerProfile server)
    {
        static string One(int i, string host, string port, string name) =>
            "(o=$(echo | timeout -s KILL 5 openssl s_client -connect " + host + ":" + port + (name.Length > 0 ? " -servername " + name : "") + " 2>/dev/null | openssl x509 -noout -enddate -subject -nameopt RFC2253 2>/dev/null); echo cert " + i + " $o) & ";
        // 主機欄是名稱時當成網站名稱送過去；是 IP 時不送
        string self = Uri.CheckHostName(server.Host) == UriHostNameType.Dns && ServerProfile.ParseSites(server.Host) is { Count: 1 } ? server.Host : "";
        var sites = ServerProfile.ParseSites(server.CertSites) ?? [];
        return "sh -c 'set -f; export LC_ALL=C; if command -v openssl >/dev/null; then " + One(0, "127.0.0.1", "443", self) +
               string.Concat(sites.Select((s, i) => One(i + 1, s.Host, s.Port.ToString(CultureInfo.InvariantCulture), s.Host))) + "wait; else echo " + NoOpenSsl + "; fi 2>/dev/null'";
    }

    // cert 1 notAfter=Jan 9 12:00:00 2027 GMT subject=CN=www.example.com,O=Example
    [GeneratedRegex(@"^cert (\d+) notAfter=(\w{3} +\d+ [\d:]+ \d{4}) GMT(?:.*?CN ?= ?([^,/]+))?")] private static partial Regex CertLine();

    internal static List<Cert> Certs(ServerProfile server, string output)
    {
        var sites = ServerProfile.ParseSites(server.CertSites) ?? [];
        var found = new Dictionary<int, (string Name, DateTimeOffset Ends)>();
        foreach (string line in output.Split('\n'))
            if (CertLine().Match(line.Trim()) is { Success: true } m && int.TryParse(m.Groups[1].Value, out int i) &&
                DateTimeOffset.TryParseExact(Regex.Replace(m.Groups[2].Value, " +", " "), "MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ends))
                found[i] = (m.Groups[3].Value.Trim(), ends);
        var certs = sites.Select((s, i) => new Cert(s.Port == 443 ? s.Host : s.Host + ":" + s.Port, "", found.TryGetValue(i + 1, out var f) ? f.Ends : null)).ToList();
        // 主機自己的 443 port：和填的是同一張就不重複列
        if (found.TryGetValue(0, out var own) && !found.Any(f => f.Key > 0 && f.Value == own)) certs.Insert(0, new("", own.Name.Length > 0 ? own.Name : server.Host, own.Ends));
        return certs;
    }

    /// <summary>自己填的一律列出來；自動查到的快到期才列，免得每台多一行。</summary>
    static IEnumerable<Cert> Listed(Row row) => row.Certs.Where(c => c.Site.Length > 0 || c.Soon).OrderBy(c => c.Ends ?? DateTimeOffset.MaxValue);

    internal static string CertText(Row row, Cert c)
    {
        string name = c.Site.Length > 0 ? c.Site : c.Name;
        return c.Ends == null ? row.NoOpenSsl ? L.F($"主機沒有 openssl，查不到憑證 {name}") : L.F($"憑證 {name} 讀不到")
            : c.Days < 0 ? L.F($"憑證 {name} 已經過期") : c.Days == 0 ? L.F($"憑證 {name} 今天到期") : L.F($"憑證 {name} 還有 {c.Days} 天到期");
    }

    static TextBlock? CertNote(Row row)
    {
        var note = new TextBlock { FontSize = 12, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
        foreach (var c in Listed(row))
        {
            if (note.Inlines.Count > 0) note.Inlines.Add(new Run(" · "));
            var run = new Run((c.Soon ? "⚠ " : "") + CertText(row, c));
            run.SetResourceReference(TextElement.ForegroundProperty, c.Urgent ? "SystemFillColorCriticalBrush" : c.Soon ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush");
            note.Inlines.Add(run);
        }
        Color(note, "TextFillColorSecondaryBrush");
        return note.Inlines.Count > 0 ? note : null;
    }
}
