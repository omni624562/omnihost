using System.Globalization;
using System.IO;
using System.Text.Json;

namespace OmniHost;

/// <summary>每台主機每個磁碟每天的用量，只存在這台電腦，保留 31 天。主機總覽查到時順便記下，同一天留最後一次。</summary>
sealed class DiskHistory(string? path = null)
{
    public sealed record Point(DateOnly Day, double Percent);
    public const int Days = 31;

    // 主機識別碼 → 掛載位置 → 日期 → 百分比
    Dictionary<Guid, Dictionary<string, SortedDictionary<DateOnly, double>>>? _all;

    Dictionary<Guid, Dictionary<string, SortedDictionary<DateOnly, double>>> All => _all ??= Load();

    Dictionary<Guid, Dictionary<string, SortedDictionary<DateOnly, double>>> Load()
    {
        try { if (path != null && File.Exists(path)) return JsonSerializer.Deserialize<Dictionary<Guid, Dictionary<string, SortedDictionary<DateOnly, double>>>>(File.ReadAllText(path)) ?? []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { } // 讀不到就重新累積
        return [];
    }

    public void Add(IEnumerable<OverviewDialog.Row> rows, DateOnly today)
    {
        bool changed = false;
        foreach (var row in rows)
            foreach (var disk in row.Disks.Where(d => d.TotalKb > 0))
            {
                if (!All.TryGetValue(row.Server.Id, out var disks)) All[row.Server.Id] = disks = [];
                if (!disks.TryGetValue(disk.Mount, out var days)) disks[disk.Mount] = days = [];
                double now = Percent(disk);
                if (days.TryGetValue(today, out double before) && before == now) continue;
                days[today] = now;
                changed = true;
            }
        if (!changed) return;
        // 太舊的、已經刪掉的主機和拆掉的磁碟，過 31 天就不留
        var oldest = today.AddDays(1 - Days);
        foreach (var (id, disks) in All.ToList())
        {
            foreach (var (mount, days) in disks.ToList())
            {
                foreach (var day in days.Keys.Where(d => d < oldest || d > today).ToList()) days.Remove(day);
                if (days.Count == 0) disks.Remove(mount);
            }
            if (disks.Count == 0) All.Remove(id);
        }
        try { if (path != null) AppPaths.Write(path, JsonSerializer.Serialize(All)); }
        catch (IOException) { } // 寫不進去時，這次執行期間仍然看得到
    }

    /// <summary>比 df 的整數百分比細一點，用量慢慢增加時才看得出來。算法和 df 相同時才用，不然以 df 的為準。</summary>
    static double Percent(HostStatus.Disk d)
    {
        double exact = d.UsedKb * 100.0 / d.TotalKb;
        return Math.Abs(exact - d.Percent) <= 1 ? Math.Round(exact, 2) : d.Percent;
    }

    public List<Point> Of(Guid server, string mount) =>
        All.TryGetValue(server, out var disks) && disks.TryGetValue(mount, out var days) ? [.. days.Select(d => new Point(d.Key, d.Value))] : [];

    /// <summary>
    /// 照最近的速度，幾天後會滿。資料不到 5 天或沒有增加時是 null。
    /// 清理過（一次掉 5% 以上）就只看清理之後的。
    /// </summary>
    public static int? DaysLeft(IReadOnlyList<Point> points)
    {
        int from = 0;
        for (int i = 1; i < points.Count; i++) if (points[i - 1].Percent - points[i].Percent >= 5) from = i;
        var use = points.Skip(from).ToList();
        if (use.Count < 4 || use[^1].Day.DayNumber - use[0].Day.DayNumber < 5) return null;
        double x = use.Average(p => p.Day.DayNumber), y = use.Average(p => p.Percent);
        double slope = use.Sum(p => (p.Day.DayNumber - x) * (p.Percent - y)) / use.Sum(p => (p.Day.DayNumber - x) * (p.Day.DayNumber - x));
        if (slope < 0.01) return null;
        double left = (100 - use[^1].Percent) / slope;
        return left > 10_000 ? null : (int)Math.Ceiling(Math.Max(0, left));
    }

    /// <summary>圖上方的說明。</summary>
    public static string Forecast(IReadOnlyList<Point> points) => points.Count < 2 ? L.T("從今天開始記錄，過幾天就看得到變化")
        : DaysLeft(points) switch
        {
            null when points[^1].Day.DayNumber - points[0].Day.DayNumber < 5 => L.T("記錄滿 5 天後會估算什麼時候滿"),
            null => L.T("最近沒有明顯增加"),
            > 365 => L.T("照最近的速度，一年內不會滿"),
            var n => L.F($"照最近的速度，大約 {n.Value} 天後會滿"),
        };

    public static string Date(DateOnly day) => day.ToString("MM/dd", CultureInfo.InvariantCulture);
}
