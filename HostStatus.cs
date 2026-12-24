using System.Globalization;

namespace OmniHost;

/// <summary>
/// SSH 主機的 CPU、記憶體、磁碟用量，顯示在終端機底部的狀態列。
/// 用同一條 SSH 連線另外執行 Command（不經過終端機，畫面上看不到），再解析輸出；只支援 Linux（讀 /proc）。
/// </summary>
sealed record HostStatus(long CpuBusy, long CpuTotal, long MemTotalKb, long MemAvailableKb, int DiskPercent, double Load, double UptimeSeconds)
{
    /// <summary>只用分號串接最基本的指令，sh、bash、zsh、fish、csh 都能執行；內容固定，不含任何使用者或遠端給的文字。</summary>
    public const string Command = "cat /proc/loadavg; cat /proc/uptime; grep -E '^(MemTotal|MemAvailable):' /proc/meminfo; head -n 1 /proc/stat; df -Pk /";

    /// <summary>解析 Command 的輸出；看不出是 Linux（沒有 CPU 也沒有記憶體資料）就回傳 null。每一行依內容辨認，不依順序。</summary>
    public static HostStatus? Parse(string output)
    {
        long busy = -1, total = 0, memTotal = -1, memAvailable = -1;
        int disk = -1;
        double load = -1, uptime = -1;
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
            }
            else if (f[0] == "MemTotal:" && f.Length >= 2) _ = long.TryParse(f[1], out memTotal);
            else if (f[0] == "MemAvailable:" && f.Length >= 2) _ = long.TryParse(f[1], out memAvailable);
            else if (f.Length >= 6 && f[^1] == "/" && f[^2].EndsWith('%') && int.TryParse(f[^2].TrimEnd('%'), out int d)) disk = d;
            else if (f.Length == 5 && f[3].Contains('/') && double.TryParse(f[0], NumberStyles.Float, inv, out double l)) load = l;
            else if (f.Length == 2 && double.TryParse(f[0], NumberStyles.Float, inv, out double u) && double.TryParse(f[1], NumberStyles.Float, inv, out _)) uptime = u;
        }
        return busy < 0 && memTotal <= 0 ? null : new HostStatus(busy, total, memTotal, memAvailable, disk, load, uptime);
    }

    /// <summary>狀態列的一項：名稱、數值、顏色等級（ok、warn、bad，空白 = 不上色）；Right = 靠右。</summary>
    public sealed record Item(string Label, string Value, string Level, bool Right = false);

    static string Level(double percent) => percent >= 90 ? "bad" : percent >= 75 ? "warn" : "ok";

    /// <summary>要顯示的項目；CPU 用量是和上一次取樣之間的平均，所以需要上一次的資料。讀不到的項目不顯示。</summary>
    public List<Item> Items(HostStatus previous)
    {
        var inv = CultureInfo.InvariantCulture;
        var items = new List<Item>();
        if (CpuBusy >= 0 && previous.CpuBusy >= 0 && CpuTotal > previous.CpuTotal)
        {
            // 先四捨五入再決定顏色，顏色才會和顯示的數字一致
            double cpu = Math.Round(Math.Clamp((CpuBusy - previous.CpuBusy) * 100.0 / (CpuTotal - previous.CpuTotal), 0, 100), MidpointRounding.AwayFromZero);
            items.Add(new Item("CPU", cpu.ToString("0", inv) + "%", Level(cpu)));
        }
        if (MemTotalKb > 0 && MemAvailableKb >= 0)
        {
            long used = Math.Max(0, MemTotalKb - MemAvailableKb);
            bool gb = MemTotalKb >= 1024 * 1024;
            double unit = gb ? 1024 * 1024 : 1024;
            string format = gb ? "0.0" : "0";
            items.Add(new Item(L.T("記憶體"), $"{(used / unit).ToString(format, inv)} / {(MemTotalKb / unit).ToString(format, inv)} {(gb ? "GB" : "MB")}",
                               Level(used * 100.0 / MemTotalKb)));
        }
        if (DiskPercent >= 0) items.Add(new Item(L.T("磁碟") + " /", DiskPercent + "%", Level(DiskPercent)));
        if (Load >= 0) items.Add(new Item(L.T("負載"), Load.ToString("0.00", inv), ""));
        if (UptimeSeconds >= 0)
        {
            int minutes = (int)(UptimeSeconds / 60), hours = minutes / 60, days = hours / 24;
            items.Add(new Item("", days >= 1 ? L.F($"已開機 {days} 天") : hours >= 1 ? L.F($"已開機 {hours} 小時") : L.F($"已開機 {minutes} 分鐘"), "", Right: true));
        }
        return items;
    }
}
