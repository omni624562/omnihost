using System.Globalization;

namespace OmniHost;

/// <summary>
/// SSH 主機的 CPU、記憶體、磁碟用量，顯示在終端機底部的狀態列；滑鼠停在某一項上會浮出細節。
/// 用同一條 SSH 連線另外執行 Command（不經過終端機，畫面上看不到），再解析輸出；只支援 Linux（讀 /proc）。
/// </summary>
sealed record HostStatus(long CpuBusy, long CpuTotal, long MemTotalKb, long MemAvailableKb, int DiskPercent, double Load, double UptimeSeconds)
{
    /// <summary>只用分號串接最基本的指令，sh、bash、zsh、fish、csh 都能執行；內容固定，不含任何使用者或遠端給的文字。</summary>
    public const string Command = "cat /proc/loadavg; cat /proc/uptime; grep -E '^(MemTotal|MemAvailable|Buffers|Cached|SReclaimable|SwapTotal|SwapFree):' /proc/meminfo; " +
                                  "head -n 1 /proc/stat; grep -c '^cpu[0-9]' /proc/stat; df -Pk /";

    /// <summary>Watch 每一輪的最後一行。</summary>
    public const string End = "omnihost-end";

    /// <summary>
    /// 執行一次就持續回報的版本：先隔 1 秒，之後每 5 秒一輪，內容和 Command 相同。
    /// 數字由 sh 自己讀，每輪只啟動 sleep，df 每 12 輪（約 1 分鐘）一次。通道關閉後寫不出去，會自己結束。
    /// 整段在單引號裡，不管登入的 shell 是哪一種都交給 sh；所以裡面不能有單引號、反斜線和驚嘆號。
    /// </summary>
    public const string Watch = "sh -c 'd=0; s=1; while :; do read -r l </proc/loadavg && echo \"$l\"; read -r l </proc/uptime && echo \"$l\"; while read -r l; do case $l in MemTotal:*|MemAvailable:*|Buffers:*|Cached:*|SReclaimable:*|SwapTotal:*|SwapFree:*) echo \"$l\";; esac; done </proc/meminfo; " +
                                "n=0; while read -r l; do case $l in \"cpu \"*) echo \"$l\";; cpu*) n=$((n+1));; *) break;; esac; done </proc/stat; echo $n; if [ $d -le 0 ]; then f=$(df -Pk /); d=12; fi; d=$((d-1)); echo \"$f\"; echo " + End + "; sleep $s; s=5; done'";

    // 以下只給細節用，讀不到就是 -1（那一列不顯示）
    public long CpuUser { get; init; } = -1;
    public long CpuSystem { get; init; } = -1;
    public long CpuIoWait { get; init; } = -1;
    public long CpuSteal { get; init; } = -1;
    public int Cores { get; init; } = -1;
    public long CacheKb { get; init; } = -1;
    public long SwapTotalKb { get; init; } = -1;
    public long SwapFreeKb { get; init; } = -1;
    public long DiskTotalKb { get; init; } = -1;
    public long DiskUsedKb { get; init; } = -1;
    public long DiskFreeKb { get; init; } = -1;
    public double Load5 { get; init; } = -1;
    public double Load15 { get; init; } = -1;

    /// <summary>解析 Command 的輸出；看不出是 Linux（沒有 CPU 也沒有記憶體資料）就回傳 null。每一行依內容辨認，不依順序。</summary>
    public static HostStatus? Parse(string output)
    {
        long busy = -1, total = 0, memTotal = -1, memAvailable = -1;
        long user = -1, system = -1, ioWait = -1, steal = -1, buffers = -1, cached = -1, reclaimable = -1, swapTotal = -1, swapFree = -1;
        long diskTotal = -1, diskUsed = -1, diskFree = -1;
        int disk = -1, cores = -1;
        double load = -1, load5 = -1, load15 = -1, uptime = -1;
        long Kb(string[] f) => f.Length >= 2 && long.TryParse(f[1], out long n) ? n : -1;
        var inv = CultureInfo.InvariantCulture;
        foreach (string line in output.Split('\n'))
        {
            var f = line.Split([' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries);
            if (f.Length == 0) continue;
            if (f[0] == "cpu" && f.Length >= 5)
            {
                // user nice system idle iowait irq softirq steal；idle 與 iowait 算閒置
                var v = f.Skip(1).Take(8).Select(x => long.TryParse(x, out long n) ? n : 0).ToArray();
                total = v.Sum();
                busy = total - v[3] - (v.Length > 4 ? v[4] : 0);
                long At(int i) => v.Length > i ? v[i] : 0;
                (user, system, ioWait, steal) = (v[0] + v[1], v[2] + At(5) + At(6), At(4), At(7));
            }
            else if (f[0] == "MemTotal:" && f.Length >= 2) _ = long.TryParse(f[1], out memTotal);
            else if (f[0] == "MemAvailable:" && f.Length >= 2) _ = long.TryParse(f[1], out memAvailable);
            else if (f[0] == "Buffers:") buffers = Kb(f);
            else if (f[0] == "Cached:") cached = Kb(f);
            else if (f[0] == "SReclaimable:") reclaimable = Kb(f);
            else if (f[0] == "SwapTotal:") swapTotal = Kb(f);
            else if (f[0] == "SwapFree:") swapFree = Kb(f);
            else if (f.Length >= 6 && f[^1] == "/" && f[^2].EndsWith('%') && int.TryParse(f[^2].TrimEnd('%'), out int d))
            {
                disk = d;
                if (long.TryParse(f[^5], out long t) && long.TryParse(f[^4], out long us) && long.TryParse(f[^3], out long fr)) (diskTotal, diskUsed, diskFree) = (t, us, fr);
            }
            else if (f.Length == 5 && f[3].Contains('/') && double.TryParse(f[0], NumberStyles.Float, inv, out double l))
            {
                load = l;
                if (double.TryParse(f[1], NumberStyles.Float, inv, out double l5) && double.TryParse(f[2], NumberStyles.Float, inv, out double l15)) (load5, load15) = (l5, l15);
            }
            else if (f.Length == 2 && double.TryParse(f[0], NumberStyles.Float, inv, out double u) && double.TryParse(f[1], NumberStyles.Float, inv, out _)) uptime = u;
            else if (f.Length == 1 && int.TryParse(f[0], out int c) && c > 0) cores = c; // grep -c 的結果：CPU 核心數
        }
        if (busy < 0 && memTotal <= 0) return null;
        return new HostStatus(busy, total, memTotal, memAvailable, disk, load, uptime)
        {
            CpuUser = user, CpuSystem = system, CpuIoWait = ioWait, CpuSteal = steal, Cores = cores,
            CacheKb = buffers < 0 && cached < 0 ? -1 : Math.Max(0, buffers) + Math.Max(0, cached) + Math.Max(0, reclaimable),
            SwapTotalKb = swapTotal, SwapFreeKb = swapFree, DiskTotalKb = diskTotal, DiskUsedKb = diskUsed, DiskFreeKb = diskFree, Load5 = load5, Load15 = load15,
        };
    }

    /// <summary>
    /// 狀態列的一項：名稱、數值、顏色等級（ok、warn、bad，空白 = 不上色）；Right = 靠右。
    /// Kind 是這一項的代號（cpu、mem、disk、load、up）；Title、Rows、Note 是滑鼠停留時浮出的細節。
    /// More = 停留時再另外查的那一段的標題（程式排行、其他磁碟），空白 = 沒有。
    /// </summary>
    public sealed record Item(string Label, string Value, string Level, bool Right = false)
    {
        public string Kind { get; init; } = "";
        public string Title { get; init; } = "";
        public List<Row> Rows { get; init; } = [];
        public string Note { get; init; } = "";
        public string More { get; init; } = "";
    }

    /// <summary>細節裡的一列；Sub 是名稱後面的小字（例如 PID）。</summary>
    public sealed record Row(string Label, string Value, string Level = "", string Sub = "");

    static string Level(double percent) => percent >= 90 ? "bad" : percent >= 75 ? "warn" : "ok";

    /// <summary>容量：不到 1 GB 用 MB，1024 GB 以上用 TB。</summary>
    internal static string Size(long kb)
    {
        var inv = CultureInfo.InvariantCulture;
        const double Gb = 1024 * 1024;
        return kb >= Gb * 1024 ? (kb / Gb / 1024).ToString("0.0", inv) + " TB" : kb >= Gb ? (kb / Gb).ToString("0.0", inv) + " GB" : (kb / 1024.0).ToString("0", inv) + " MB";
    }

    /// <summary>「數值（百分比）」；括號跟著介面語言。</summary>
    static string Bracket(string value, string percent) => L.F($"{value}（{percent}）");

    static string Percent(double value) =>
        (value >= 10 ? Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) : value.ToString("0.0", CultureInfo.InvariantCulture)) + "%";

    /// <summary>要顯示的項目；CPU 用量是和上一次取樣之間的平均，所以需要上一次的資料。讀不到的項目不顯示。</summary>
    public List<Item> Items(HostStatus previous)
    {
        var inv = CultureInfo.InvariantCulture;
        var items = new List<Item>();
        if (CpuBusy >= 0 && previous.CpuBusy >= 0 && CpuTotal > previous.CpuTotal)
        {
            // 先四捨五入再決定顏色，顏色才會和顯示的數字一致
            double span = CpuTotal - previous.CpuTotal;
            double cpu = Math.Round(Math.Clamp((CpuBusy - previous.CpuBusy) * 100.0 / span, 0, 100), MidpointRounding.AwayFromZero);
            var rows = new List<Row> { new(L.T("使用率"), cpu.ToString("0", inv) + "%", Level(cpu)) };
            if (CpuUser >= 0 && previous.CpuUser >= 0)
            {
                string Part(long now, long before) => Percent(Math.Clamp((now - before) * 100.0 / span, 0, 100));
                rows.Add(new(L.T("使用者程式"), Part(CpuUser, previous.CpuUser)));
                rows.Add(new(L.T("系統"), Part(CpuSystem, previous.CpuSystem)));
                rows.Add(new(L.T("等待磁碟"), Part(CpuIoWait, previous.CpuIoWait)));
                if ((CpuSteal - previous.CpuSteal) * 100.0 / span >= 1) rows.Add(new(L.T("被其他虛擬機佔用"), Part(CpuSteal, previous.CpuSteal)));
            }
            if (Cores > 0) rows.Add(new(L.T("核心數"), Cores.ToString(inv)));
            items.Add(new Item("CPU", cpu.ToString("0", inv) + "%", Level(cpu)) { Kind = "cpu", Title = "CPU", Rows = rows, More = L.T("用量最高的程式") });
        }
        if (MemTotalKb > 0 && MemAvailableKb >= 0)
        {
            long used = Math.Max(0, MemTotalKb - MemAvailableKb);
            bool gb = MemTotalKb >= 1024 * 1024;
            double unit = gb ? 1024 * 1024 : 1024;
            string format = gb ? "0.0" : "0";
            double percent = used * 100.0 / MemTotalKb;
            var rows = new List<Row>
            {
                new(L.T("已使用"), Bracket(Size(used), Percent(percent)), Level(percent)),
                new(L.T("可用"), Size(MemAvailableKb)),
            };
            if (CacheKb >= 0) rows.Add(new(L.T("快取與緩衝"), Size(CacheKb)));
            if (SwapTotalKb > 0 && SwapFreeKb >= 0) rows.Add(new("Swap", $"{Size(Math.Max(0, SwapTotalKb - SwapFreeKb))} / {Size(SwapTotalKb)}"));
            else if (SwapTotalKb == 0) rows.Add(new("Swap", L.T("沒有設定")));
            rows.Add(new(L.T("全部"), Size(MemTotalKb)));
            items.Add(new Item(L.T("記憶體"), $"{(used / unit).ToString(format, inv)} / {(MemTotalKb / unit).ToString(format, inv)} {(gb ? "GB" : "MB")}",
                               Level(percent)) { Kind = "mem", Title = L.T("記憶體"), Rows = rows, More = L.T("用量最高的程式") });
        }
        if (DiskPercent >= 0)
        {
            var rows = new List<Row>();
            if (DiskTotalKb > 0)
            {
                rows.Add(new(L.T("已使用"), Bracket(Size(DiskUsedKb), DiskPercent + "%"), Level(DiskPercent)));
                rows.Add(new(L.T("可用"), Size(DiskFreeKb)));
                rows.Add(new(L.T("全部"), Size(DiskTotalKb)));
            }
            else rows.Add(new(L.T("已使用"), DiskPercent + "%", Level(DiskPercent)));
            items.Add(new Item(L.T("磁碟（/）"), DiskPercent + "%", Level(DiskPercent)) { Kind = "disk", Title = L.T("磁碟（/）"), Rows = rows, More = L.T("其他磁碟") });
        }
        if (Load >= 0)
        {
            var rows = new List<Row> { new(L.T("1 分鐘"), Load.ToString("0.00", inv)) };
            if (Load5 >= 0) { rows.Add(new(L.T("5 分鐘"), Load5.ToString("0.00", inv))); rows.Add(new(L.T("15 分鐘"), Load15.ToString("0.00", inv))); }
            if (Cores > 0) rows.Add(new(L.T("核心數"), Cores.ToString(inv)));
            items.Add(new Item(L.T("負載"), Load.ToString("0.00", inv), "")
                { Kind = "load", Title = L.T("負載"), Rows = rows, Note = L.T("同時在執行或排隊的工作數；比核心數高表示有工作在等 CPU") });
        }
        if (UptimeSeconds >= 0)
        {
            int minutes = (int)(UptimeSeconds / 60), hours = minutes / 60, days = hours / 24;
            string length = days >= 1 ? L.F($"{days} 天 {hours % 24} 小時") : hours >= 1 ? L.F($"{hours} 小時 {minutes % 60} 分鐘") : L.F($"{minutes} 分鐘");
            items.Add(new Item("", days >= 1 ? L.F($"已開機 {days} 天") : hours >= 1 ? L.F($"已開機 {hours} 小時") : L.F($"已開機 {minutes} 分鐘"), "", Right: true)
            {
                Kind = "up", Title = L.T("開機"),
                Rows = [new(L.T("開機時間"), DateTime.Now.AddSeconds(-UptimeSeconds).ToString("yyyy-MM-dd HH:mm", inv)), new(L.T("已經過"), length)],
            });
        }
        return items;
    }

    // ── 滑鼠停在某一項上才另外查的內容 ─────────────────────
    // 指令同樣是固定的。回應裡的程式名稱、掛載點是遠端給的文字：只當成文字顯示，去掉控制字元並限制長度。

    public const int TopCount = 5;
    /// <summary>所有程式累計用掉的 CPU 時間；要隔一下查兩次，相減才是目前的用量（ps 的 %CPU 是從程式啟動算起的平均，不準）。</summary>
    public const string TopCpuCommand = "head -n 1 /proc/stat; cat /proc/*/stat";
    /// <summary>所有程式佔用的實體記憶體（VmRSS，單位固定是 kB，不必猜分頁大小）。</summary>
    public const string TopMemCommand = "grep -E '^(Name|VmRSS):' /proc/*/status";
    /// <summary>所有掛載點。網路磁碟斷線時 df 可能卡住，所以不放在定時查詢裡，只在滑鼠停在磁碟上時查。</summary>
    public const string DisksCommand = "df -Pk";

    static string Clean(string text)
    {
        string s = new(text.Where(c => !char.IsControl(c)).ToArray());
        return s.Length > 40 ? s[..40] + "…" : s;
    }

    /// <summary>兩次 TopCpuCommand 的輸出 → 這段時間最佔 CPU 的程式（佔整台的百分比，和狀態列的 CPU 同一個算法）。看不懂就回傳 null。</summary>
    public static List<Row>? TopCpu(string before, string after)
    {
        static (long Total, Dictionary<int, (string Name, long Ticks)> Procs) Read(string output)
        {
            long total = -1;
            var procs = new Dictionary<int, (string, long)>();
            foreach (string line in output.Split('\n'))
            {
                if (line.StartsWith("cpu ", StringComparison.Ordinal))
                {
                    total = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).Sum(x => long.TryParse(x, out long n) ? n : 0);
                    continue;
                }
                // 「PID (名稱) 狀態 …」：名稱裡可能有空白或括號，所以從最後一個右括號往後數；第 14、15 欄是使用者與系統時間
                int open = line.IndexOf('('), close = line.LastIndexOf(')');
                if (open < 1 || close < open || !int.TryParse(line.AsSpan(0, open).Trim(), out int pid)) continue;
                var f = line[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (f.Length > 12 && long.TryParse(f[11], out long u) && long.TryParse(f[12], out long s)) procs[pid] = (line[(open + 1)..close], u + s);
            }
            return (total, procs);
        }
        var (total0, procs0) = Read(before);
        var (total1, procs1) = Read(after);
        if (total0 < 0 || total1 <= total0 || procs1.Count == 0) return null;
        double span = total1 - total0;
        return [.. procs1.Where(p => procs0.ContainsKey(p.Key))
                         .Select(p => (Pid: p.Key, p.Value.Name, Share: (p.Value.Ticks - procs0[p.Key].Ticks) * 100.0 / span))
                         .Where(p => p.Share >= 0.05).OrderByDescending(p => p.Share).Take(TopCount)
                         .Select(p => new Row(Clean(p.Name), Percent(Math.Min(p.Share, 100)), "", "PID " + p.Pid))];
    }

    /// <summary>TopMemCommand 的輸出（每行前面有「/proc/PID/status:」）→ 最佔記憶體的程式。看不懂就回傳 null。</summary>
    public static List<Row>? TopMem(string output)
    {
        var names = new Dictionary<int, string>();
        var sizes = new Dictionary<int, long>();
        foreach (string line in output.Split('\n'))
        {
            const string head = "/proc/", tail = "/status:";
            int end = line.IndexOf(tail, StringComparison.Ordinal);
            if (!line.StartsWith(head, StringComparison.Ordinal) || end < 0 || !int.TryParse(line.AsSpan(head.Length, end - head.Length), out int pid)) continue;
            string rest = line[(end + tail.Length)..];
            if (rest.StartsWith("Name:", StringComparison.Ordinal)) names[pid] = rest[5..].Trim();
            else if (rest.StartsWith("VmRSS:", StringComparison.Ordinal) && long.TryParse(rest[6..].Trim().Split(' ')[0], out long kb)) sizes[pid] = kb;
        }
        if (sizes.Count == 0) return null;
        return [.. sizes.OrderByDescending(p => p.Value).Take(TopCount)
                        .Select(p => new Row(Clean(names.GetValueOrDefault(p.Key, "?")), Size(p.Value), "", "PID " + p.Key))];
    }

    /// <summary>DisksCommand 的輸出 → 「/」以外的磁碟（不含記憶體、系統用的虛擬檔案系統；同一個裝置只列一次）。看不懂就回傳 null。</summary>
    public static List<Row>? Disks(string output) =>
        Mounts(output) is not { } disks ? null
            : [.. disks.Where(d => d.Mount != "/").Take(8).Select(d => new Row(d.Mount, Bracket($"{Size(d.UsedKb)} / {Size(d.TotalKb)}", d.Percent + "%"), Level(d.Percent)))];

    public sealed record Disk(string Device, string Mount, int Percent, long UsedKb, long TotalKb);

    /// <summary>df -Pk 的輸出 → 「/」和其他磁碟，不含虛擬檔案系統；看不懂就回傳 null。</summary>
    public static List<Disk>? Mounts(string output)
    {
        string[] skipDevice = ["tmpfs", "devtmpfs", "udev", "none", "overlay", "shm", "efivarfs", "run", "dev", "cgroup", "cgroup2", "squashfs", "/dev/loop"];
        string[] skipMount = ["/proc", "/sys", "/dev", "/run", "/snap", "/var/lib/docker", "/var/lib/containers"];
        var disks = new List<Disk>();
        var seen = new HashSet<string>();
        bool any = false;
        foreach (string line in output.Split('\n'))
        {
            var f = line.Split([' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 6 || !f[4].EndsWith('%') || !int.TryParse(f[4].TrimEnd('%'), out int percent) || !long.TryParse(f[1], out long total) || !long.TryParse(f[2], out long used)) continue;
            any = true;
            string mount = string.Join(' ', f.Skip(5));
            if (mount == "/") { disks.Add(new(f[0], mount, percent, used, total)); continue; }
            if (total <= 0 || skipDevice.Any(d => f[0].StartsWith(d, StringComparison.Ordinal))) continue;
            if (skipMount.Any(m => mount == m || mount.StartsWith(m + "/", StringComparison.Ordinal)) || !seen.Add(f[0])) continue;
            disks.Add(new(f[0], Clean(mount), percent, used, total));
        }
        return any ? disks : null;
    }
}
