namespace OmniHost;

/// <summary>主機總覽的自動更新設定，以及哪些狀況該通知。</summary>
sealed class HostWatch(DiskHistory? history = null, HostChanges? changes = null)
{
    /// <summary>每天的磁碟用量，查完一輪就記下。</summary>
    public DiskHistory History { get; } = history ?? new();
    /// <summary>每台主機和上次相比的變化。</summary>
    public HostChanges Changes { get; } = changes ?? new();
    /// <summary>可以選的間隔（分鐘），0 = 不自動更新。</summary>
    public static readonly int[] Choices = [0, 1, 5, 15, 30];
    public static string Name(int minutes) => minutes == 0 ? L.T("不自動更新") : L.F($"每 {minutes} 分鐘更新");
    const int Clear = 85; // 降到這個以下才算恢復，免得在 90% 上下時一直通知

    public int Minutes { get; private set; }
    public bool Notify { get; private set; } = true;
    /// <summary>登入被拒絕過的主機：自動更新時不再試。</summary>
    public readonly HashSet<Guid> Paused = [];
    /// <summary>設定改了（存檔、重設計時）。</summary>
    public event Action? Changed;
    /// <summary>要跳通知：標題、內容。</summary>
    public event Action<string, string>? Alert;

    readonly HashSet<(Guid, string)> _told = [];
    readonly HashSet<Guid> _busy = []; // 上一次 CPU 超過的主機
    readonly HashSet<Guid> _away = []; // 上一次連不上的主機
    readonly Dictionary<Guid, DateTime> _certs = []; // 上次查憑證的時間

    /// <summary>自動更新時憑證一天查一次就好。</summary>
    public bool CertsDue(Guid id) => !_certs.TryGetValue(id, out var asked) || DateTime.UtcNow - asked >= TimeSpan.FromDays(1);
    /// <summary>這台電腦有沒有網路：沒有的話每一台都連不上，不是主機的問題。</summary>
    internal Func<bool> Online = System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable;

    public void Set(int minutes, bool notify)
    {
        Minutes = Choices.Contains(minutes) ? minutes : 0;
        Notify = notify;
        Changed?.Invoke();
    }

    /// <summary>查完一輪：這次才發生的狀況通知一次，恢復後又發生才再通知。</summary>
    /// <param name="watched">使用者正看著總覽：畫面上已經標紅，不必通知。</param>
    public void Report(IReadOnlyCollection<OverviewView.Row> rows, bool watched)
    {
        History.Add(rows, DateOnly.FromDateTime(DateTime.Now));
        Changes.Add(rows);
        var found = new List<(string Name, string Text)>();
        bool online = Online();
        foreach (var row in rows)
        {
            var id = row.Server.Id;
            var texts = new List<string>();
            if (row.Unreachable)
            {
                if (online && !_away.Add(id) && _told.Add((id, "away"))) found.Add((row.Server.DisplayName, L.T("連續兩次都連不上")));
                continue;
            }
            if (row.Status == null) continue;
            _away.Remove(id);
            _told.Remove((id, "away"));
            void Check(string kind, double value, bool sure, Func<int, string> text)
            {
                int v = (int)Math.Round(value, MidpointRounding.AwayFromZero);
                if (v >= OverviewView.Bad && sure && _told.Add((id, kind))) texts.Add(text(v));
                else if (v is >= 0 and < Clear) _told.Remove((id, kind));
            }
            foreach (var disk in row.Disks) Check("disk " + disk.Mount, disk.Percent, true, v => L.F($"磁碟 {disk.Mount} 已用 {v}%"));
            Check("memory", row.Memory, true, v => L.F($"記憶體已用 {v}%"));
            bool busy = row.Cpu >= OverviewView.Bad - 0.5;
            Check("cpu", row.Cpu, busy && _busy.Contains(id), v => L.F($"CPU 用量 {v}%"));
            if (busy) _busy.Add(id); else _busy.Remove(id);
            // 名稱清單：還沒通知過的合成一句；gone = 已經恢復的
            void Names(string kind, IEnumerable<string> bad, Func<string, bool> gone, Func<string, string> text)
            {
                _told.RemoveWhere(t => t.Item1 == id && t.Item2.StartsWith(kind + " ", StringComparison.Ordinal) && gone(t.Item2[(kind.Length + 1)..]));
                var fresh = bad.Where(n => _told.Add((id, kind + " " + n))).ToList();
                if (fresh.Count > 0) texts.Add(text(string.Join(L.T("、"), fresh)));
            }
            Names("service", row.Failed, n => !row.Failed.Contains(n), n => L.F($"服務失敗：{n}"));
            if (row.Containers is { } boxes)
                Names("container", boxes.Where(c => c.State == OverviewView.ContainerState.Bad).Select(c => c.Name), n => boxes.FirstOrDefault(c => c.Name == n) is not { Settled: false }, n => L.F($"容器異常：{n}"));
            if (row.AskedCerts)
            {
                _certs[id] = DateTime.UtcNow;
                foreach (var c in row.Certs.Where(c => c.Ends != null))
                {
                    string kind = "cert " + c.Site + " " + c.Name;
                    if (!c.Urgent) _told.Remove((id, kind));
                    else if (_told.Add((id, kind))) texts.Add(OverviewView.CertText(row, c));
                }
            }
            if (texts.Count > 0) found.Add((row.Server.DisplayName, string.Join(L.T("、"), texts)));
        }
        if (found.Count == 0 || watched || !Notify || Minutes == 0) return;
        if (found.Count == 1) Alert?.Invoke(found[0].Name, found[0].Text);
        else Alert?.Invoke(L.F($"{found.Count} 台要注意"), string.Join("\n", found.Select(f => f.Name + L.T("：") + f.Text)));
    }
}
