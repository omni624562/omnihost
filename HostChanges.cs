using System.Globalization;
using System.IO;
using System.Text.Json;

namespace OmniHost;

/// <summary>一台主機「現在是什麼樣子」：拿來和上次比。讀不到的項目是 null，不拿來比。</summary>
sealed record HostFacts
{
    public string? Boot { get; init; }
    public string? Kernel { get; init; }
    public string? Os { get; init; }
    /// <summary>其他電腦連得到的 TCP port，不含只給自己用的（127.0.0.1）和系統隨機分配的。</summary>
    public List<int>? Ports { get; init; }
    /// <summary>可以登入的帳號。</summary>
    public List<string>? Users { get; init; }
    /// <summary>sudo、wheel、admin 群組的成員，以及 root 以外 UID 是 0 的帳號。</summary>
    public List<string>? Admins { get; init; }
    /// <summary>容器名稱 → 映像檔。</summary>
    public Dictionary<string, string>? Boxes { get; init; }
    /// <summary>最後一筆套件記錄的時間，主機的寫法；之後的才是新的。</summary>
    public string? LastPackage { get; init; }
    /// <summary>什麼時候查的（UTC），以及當時的位址：改連到別台時就重新開始。</summary>
    public DateTime At { get; init; }
    public string Address { get; init; } = "";

    /// <summary>套件記錄。Stamp 是主機的寫法，At 已經換成這台電腦的時間。Kind：pkg 更新、pkg+ 安裝、pkg- 移除、rpm 分不出來。</summary>
    public sealed record Package(string Stamp, DateTime At, string Kind, string Name, string Old, string New);
    [System.Text.Json.Serialization.JsonIgnore] public List<Package> Packages { get; init; } = [];

    /// <summary>
    /// 全部只是讀取，內容固定，不含使用者或遠端給的文字，不用 sudo。整段在單引號裡，所以裡面不能有單引號和驚嘆號。
    /// 最後一行是 End：時間到而沒有做完的話整份不用，免得把沒讀到的當成不見了。
    /// </summary>
    public const string Command = "timeout -s KILL 10 sh -c 'exec 2>/dev/null; export LC_ALL=C PATH=\"$PATH:/usr/sbin:/sbin\"; date \"+now %s %Y-%m-%d %H:%M:%S\"; echo \"boot $(cat /proc/sys/kernel/random/boot_id)\"; echo \"kernel $(uname -r)\"; " +
        "grep ^PRETTY_NAME= /etc/os-release; echo \"range $(cat /proc/sys/net/ipv4/ip_local_port_range)\"; ss -tln; cut -d: -f1,3,7 /etc/passwd | sed \"s/^/user /\"; getent group sudo wheel admin | sed \"s/^/admin /\"; " +
        "if [ -r /var/log/dpkg.log ]; then cat /var/log/dpkg.log.1 /var/log/dpkg.log | grep -E \" (install|upgrade|remove) \" | tail -n 300 | sed \"s/^/deb /\"; " +
        "elif command -v rpm >/dev/null; then rpm -qa --qf \"rpm %{INSTALLTIME} %{NAME} %{VERSION}-%{RELEASE}\\n\" | sort -k2,2rn | head -n 300; fi; echo " + End + "'";
    const string End = "omnihost-facts-end";

    public static HostFacts? Parse(string output, DateTime utcNow)
    {
        int end = output.IndexOf(End, StringComparison.Ordinal);
        if (end < 0) return null;
        var inv = CultureInfo.InvariantCulture;
        string? boot = null, kernel = null, os = null;
        int low = 32768, high = 60999;
        long epoch = 0;
        DateTime local = default;
        SortedSet<int> ports = [];
        SortedSet<string> users = new(StringComparer.Ordinal), admins = new(StringComparer.Ordinal);
        bool anyPort = false, anyUser = false, anyAdmin = false;
        var packages = new List<Package>();
        foreach (string line in output[..end].Split('\n').Select(l => l.Trim()))
        {
            var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (line.StartsWith("PRETTY_NAME=", StringComparison.Ordinal)) { os = Clean(line[12..].Trim('"')); continue; }
            switch (f)
            {
                case ["now", var s, var d, var t]:
                    _ = long.TryParse(s, NumberStyles.None, inv, out epoch);
                    _ = DateTime.TryParseExact(d + " " + t, "yyyy-MM-dd HH:mm:ss", inv, DateTimeStyles.None, out local);
                    break;
                case ["boot", var id]: boot = Clean(id); break;
                case ["kernel", var v]: kernel = Clean(v); break;
                case ["range", var a, var b] when int.TryParse(a, out int lo) && int.TryParse(b, out int hi): (low, high) = (lo, hi); break;
                case ["LISTEN", _, _, var address, ..]:
                    anyPort = true;
                    int colon = address.LastIndexOf(':');
                    string host = colon > 0 ? address[..colon].Trim('[', ']') : "";
                    if (int.TryParse(address[(colon + 1)..], out int port) && !host.StartsWith("127.", StringComparison.Ordinal) && !host.StartsWith("::ffff:127.", StringComparison.Ordinal) && host != "::1") ports.Add(port);
                    break;
                case ["user", ..] when line[5..].Split(':') is [var name, var uid, var shell]:
                    anyUser = true;
                    if (uid == "0" && name != "root") admins.Add(Clean(name));
                    if (shell.Split('/')[^1] is not ("nologin" or "false" or "sync" or "shutdown" or "halt")) users.Add(Clean(name));
                    break;
                case ["admin", ..] when line[6..].Split(':') is [_, _, _, var members]:
                    anyAdmin = true;
                    foreach (string m in members.Split(',', StringSplitOptions.RemoveEmptyEntries)) admins.Add(Clean(m));
                    break;
                // deb 2026-12-28 06:12:33 upgrade curl:amd64 舊版 新版
                case ["deb", var d, var t, var what, var name, var old, var now] when DateTime.TryParseExact(d + " " + t, "yyyy-MM-dd HH:mm:ss", inv, DateTimeStyles.None, out var at) && local != default:
                    string kind = what == "remove" ? "pkg-" : old == "<none>" ? "pkg+" : "pkg";
                    if (kind == "pkg" && old == now) break; // 只是重新安裝
                    packages.Add(new(d + " " + t, utcNow - (local - at), kind, Clean(name.Split(':')[0]), kind == "pkg+" ? "" : Clean(old), kind == "pkg-" ? "" : Clean(now)));
                    break;
                case ["rpm", var s, var name, var version] when long.TryParse(s, NumberStyles.None, inv, out long at) && epoch > 0 && Math.Abs(epoch - at) < 4_000_000_000 && name != "gpg-pubkey":
                    packages.Add(new(s, utcNow - TimeSpan.FromSeconds(epoch - at), "rpm", Clean(name), "", Clean(version)));
                    break;
            }
        }
        ports.RemoveWhere(p => p >= low && p <= high);
        return new()
        {
            Boot = boot, Kernel = kernel, Os = os, Ports = anyPort ? [.. ports] : null, Users = anyUser ? [.. users] : null, Admins = anyAdmin ? [.. admins] : null,
            Packages = packages, LastPackage = packages.Max(p => p.Stamp), At = utcNow,
        };
    }

    /// <summary>主機給的文字只拿來顯示：去掉控制字元，太長就切掉。</summary>
    static string Clean(string text)
    {
        string s = new([.. text.Where(c => !char.IsControl(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format)]);
        return s.Length > 120 ? s[..120] + "…" : s;
    }
}

/// <summary>
/// 一項變化。At 是發生的時間（UTC）；Since 有值時只知道是在 Since 到 At 之間發生。
/// Kind：boot、kernel、os、port、user、admin、box、pkg；後面的 + 和 - 是多了和少了。
/// Items：名稱，或「名稱、舊的、新的」用 Tab 分開。
/// </summary>
sealed record HostChange(DateTime At, DateTime? Since, string Kind, List<string> Items)
{
    /// <summary>不是自己做的就該查清楚：多了能登入的帳號、管理員或別人連得到的 port。</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Check => Kind is "user+" or "admin+" or "port+";
}

/// <summary>每台主機上次的樣子，以及和更早之前相比的變化。只存在這台電腦，變化保留 90 天。</summary>
sealed class HostChanges(string? path = null)
{
    public const int Days = 90, Recent = 7;
    const int Most = 500; // 一台最多留幾項

    sealed class Host { public HostFacts Facts { get; set; } = new(); public List<HostChange> Changes { get; set; } = []; }

    Dictionary<Guid, Host>? _all;
    Dictionary<Guid, Host> All => _all ??= Load();

    Dictionary<Guid, Host> Load()
    {
        try { if (path != null && File.Exists(path)) return JsonSerializer.Deserialize<Dictionary<Guid, Host>>(File.ReadAllText(path)) ?? []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { } // 讀不到就重新開始比
        return [];
    }

    public void Add(IEnumerable<OverviewView.Row> rows)
    {
        bool changed = false;
        foreach (var row in rows)
        {
            if (row.Facts is not { } now) continue;
            string address = row.Server.Host + ":" + row.Server.Port;
            now = now with { Address = address, Boxes = row.Containers?.GroupBy(c => c.Name).ToDictionary(g => g.Key, g => g.First().Image) };
            if (!All.TryGetValue(row.Server.Id, out var host) || host.Facts.Address != address) All[row.Server.Id] = host = new();
            var before = host.Facts;
            if (before.At == now.At) continue; // 同一次查詢的結果
            host.Changes.AddRange(Compare(before.At == default ? null : before, now, row.Status!.UptimeSeconds));
            host.Facts = now with
            {
                // 這次讀不到的留著上次的，下次再比
                Boot = now.Boot ?? before.Boot, Kernel = now.Kernel ?? before.Kernel, Os = now.Os ?? before.Os, Ports = now.Ports ?? before.Ports, Users = now.Users ?? before.Users,
                Admins = now.Admins ?? before.Admins, Boxes = now.Boxes ?? before.Boxes, LastPackage = now.LastPackage ?? before.LastPackage,
            };
            changed = true;
        }
        if (!changed) return;
        var oldest = DateTime.UtcNow.AddDays(-Days);
        foreach (var (id, host) in All.ToList())
        {
            host.Changes = [.. host.Changes.Where(c => c.At >= oldest).OrderByDescending(c => c.At).Take(Most)];
            if (host.Facts.At < oldest) All.Remove(id); // 刪掉的主機
        }
        try { if (path != null) AppPaths.Write(path, JsonSerializer.Serialize(All)); }
        catch (IOException) { } // 寫不進去時，這次執行期間仍然看得到
    }

    /// <summary>新的在前。</summary>
    public List<HostChange> Of(Guid server) => All.TryGetValue(server, out var host) ? host.Changes : [];

    /// <summary>上次查到的樣子；還沒查過是 null。</summary>
    public HostFacts? FactsOf(Guid server) => All.TryGetValue(server, out var host) ? host.Facts : null;

    /// <summary>某個時間之前 24 小時內的變化。只知道大概時間的，只要可能在這段時間就算。</summary>
    public List<HostChange> Before(Guid server, DateTime time) =>
        [.. Of(server).Where(c => (c.Since ?? c.At) <= time && c.At >= time.AddDays(-1))];

    /// <summary>好幾台幾乎同時發生的同一件事。</summary>
    public sealed record Shared(HostChange Change, DateTime From, List<ServerProfile> Servers);

    /// <summary>15 分鐘內接連重新開機，或一天內多了同一個帳號、管理員、port 的主機。套件每台本來就會一起更新，不算。</summary>
    public static List<Shared> Together(IEnumerable<(ServerProfile Server, HostChange Change)> all)
    {
        var single = all.Where(c => c.Change.Kind is "boot" || c.Change.Check)
            .SelectMany(c => (c.Change.Items.Count > 0 ? c.Change.Items : [""]).Select(item => (c.Server, c.Change.At, c.Change.Kind, Item: item)));
        var found = new List<Shared>();
        foreach (var same in single.GroupBy(c => (c.Kind, c.Item)))
        {
            var gap = same.Key.Kind == "boot" ? TimeSpan.FromMinutes(15) : TimeSpan.FromDays(1);
            var run = new List<(ServerProfile Server, DateTime At)>();
            void Close()
            {
                var servers = run.Select(x => x.Server).Distinct().ToList();
                if (servers.Count > 1) found.Add(new(new(run[^1].At, null, same.Key.Kind, same.Key.Item.Length > 0 ? [same.Key.Item] : []), run[0].At, servers));
                run.Clear();
            }
            foreach (var c in same.OrderBy(c => c.At))
            {
                if (run.Count > 0 && c.At - run[0].At > gap) Close();
                run.Add((c.Server, c.At));
            }
            Close();
        }
        return [.. found.OrderByDescending(s => s.Change.At)];
    }

    /// <summary>和同一組的大多數不一樣的地方。Kind：kernel、os，或 port、user、admin 加上 -（只有它沒有）、+（只有它有）。Count 是和它不同的台數。</summary>
    public sealed record Odd(ServerProfile Server, string Kind, string Value, string Common, int Count);

    /// <summary>同一組至少 3 台、而且三分之二以上都相同時才算「大多數」；每台本來就不同的不列。</summary>
    public static List<Odd> Different(IEnumerable<(ServerProfile Server, HostFacts Facts)> hosts)
    {
        var found = new List<Odd>();
        foreach (var group in hosts.GroupBy(h => h.Server.Group))
        {
            void One(string kind, Func<HostFacts, string?> of)
            {
                var known = group.Where(h => of(h.Facts) != null).ToList();
                if (known.Count < 3) return;
                var most = known.GroupBy(h => of(h.Facts)!).MaxBy(g => g.Count())!;
                if (most.Count() * 3 < known.Count * 2) return;
                found.AddRange(known.Where(h => of(h.Facts) != most.Key).Select(h => new Odd(h.Server, kind, of(h.Facts)!, most.Key, most.Count())));
            }
            void Many(string kind, Func<HostFacts, IEnumerable<string>?> of)
            {
                var known = group.Select(h => (h.Server, Has: of(h.Facts)?.ToHashSet())).Where(h => h.Has != null).ToList();
                if (known.Count < 3) return;
                var counts = known.SelectMany(h => h.Has!).GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
                foreach (var (server, has) in known)
                {
                    foreach (var g in counts.Where(c => c.Value * 3 >= known.Count * 2 && !has!.Contains(c.Key)).GroupBy(c => c.Value))
                        found.Add(new(server, kind + "-", string.Join("\t", g.Select(c => c.Key)), "", g.Key));
                    // 多出來的只看管理員：port 和帳號本來就會因為用途不同而不同
                    if (kind == "admin" && has!.Where(x => counts[x] == 1).ToList() is { Count: > 0 } only) found.Add(new(server, kind + "+", string.Join("\t", only), "", known.Count - 1));
                }
            }
            One("os", f => f.Os);
            One("kernel", f => f.Kernel);
            Many("admin", f => f.Admins);
            Many("user", f => f.Users?.Except(f.Admins ?? [])); // 管理員那一項已經寫了
            Many("port", f => f.Ports?.Select(p => p.ToString(CultureInfo.InvariantCulture)));
        }
        return found;
    }

    /// <param name="before">null = 第一次查：只列主機自己有記時間的（重新開機、套件），而且是最近幾天的。</param>
    internal static List<HostChange> Compare(HostFacts? before, HostFacts now, double uptime)
    {
        var found = new List<HostChange>();
        void Found(string kind, IEnumerable<string> items)
        {
            if (items.ToList() is { Count: > 0 } list) found.Add(new(now.At, before!.At, kind, list));
        }
        void Set<T>(string kind, IEnumerable<T>? old, IEnumerable<T>? fresh)
        {
            if (old == null || fresh == null) return;
            Found(kind + "+", fresh.Except(old).Select(x => x!.ToString()!));
            Found(kind + "-", old.Except(fresh).Select(x => x!.ToString()!));
        }
        var recent = now.At.AddDays(-Recent);
        var booted = uptime >= 0 ? now.At.AddSeconds(-uptime) : now.At;
        bool rebooted = before == null ? uptime >= 0 && booted >= recent : before.Boot != null && now.Boot != null && before.Boot != now.Boot;
        if (rebooted) found.Add(new(booted, null, "boot", []));
        if (before != null)
        {
            // 核心要重新開機才會換，所以就是那個時間
            if (before.Kernel != null && now.Kernel != null && before.Kernel != now.Kernel) found.Add(new(rebooted ? booted : now.At, rebooted ? null : before.At, "kernel", [before.Kernel + "\t" + now.Kernel]));
            if (before.Os != null && now.Os != null && before.Os != now.Os) Found("os", [before.Os + "\t" + now.Os]);
            Set("port", before.Ports, now.Ports);
            Set("user", before.Users, now.Users);
            Set("admin", before.Admins, now.Admins);
            Set("box", before.Boxes?.Keys, now.Boxes?.Keys);
            if (before.Boxes is { } old && now.Boxes is { } boxes)
                Found("box", boxes.Where(b => old.TryGetValue(b.Key, out string? image) && image != b.Value).Select(b => b.Key + "\t" + old[b.Key] + "\t" + b.Value));
        }
        // 套件照主機自己的記錄，同一天的合成一項
        var packages = now.Packages.Where(p => before?.LastPackage is { } last ? string.CompareOrdinal(p.Stamp, last) > 0 : p.At >= (before?.At ?? recent));
        foreach (var g in packages.GroupBy(p => (p.Kind, p.At.ToLocalTime().Date)))
            found.Add(new(g.Max(p => p.At), null, g.Key.Kind,
                // 一天更新兩次的只留頭尾
                [.. g.GroupBy(p => p.Name).Select(n => n.OrderBy(p => p.Stamp, StringComparer.Ordinal).ToList()).Select(n => n[0].Name + "\t" + n[0].Old + "\t" + n[^1].New).Order(StringComparer.Ordinal)]));
        return [.. found.OrderByDescending(c => c.At)];
    }
}
