namespace OmniHost;

/// <summary>主機總覽的自動更新設定，以及哪些用量該通知。</summary>
sealed class HostWatch(DiskHistory? history = null)
{
    /// <summary>每天的磁碟用量，查完一輪就記下。</summary>
    public DiskHistory History { get; } = history ?? new();
    /// <summary>可以選的間隔（分鐘），0 = 不自動更新。</summary>
    public static readonly int[] Choices = [0, 1, 5, 15, 30];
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

    public void Set(int minutes, bool notify)
    {
        Minutes = Choices.Contains(minutes) ? minutes : 0;
        Notify = notify;
        Changed?.Invoke();
    }

    /// <summary>查完一輪：這次才超過 90% 的通知一次。</summary>
    /// <param name="watched">使用者正看著總覽：畫面上已經標紅，不必通知。</param>
    public void Report(IReadOnlyCollection<OverviewDialog.Row> rows, bool watched)
    {
        History.Add(rows, DateOnly.FromDateTime(DateTime.Now));
        var found = new List<(string Name, string Text)>();
        foreach (var row in rows.Where(r => r.Status != null))
        {
            var id = row.Server.Id;
            var texts = new List<string>();
            void Check(string kind, double value, bool sure, Func<int, string> text)
            {
                int v = (int)Math.Round(value, MidpointRounding.AwayFromZero);
                if (v >= OverviewDialog.Bad && sure && _told.Add((id, kind))) texts.Add(text(v));
                else if (v is >= 0 and < Clear) _told.Remove((id, kind));
            }
            foreach (var disk in row.Disks) Check("disk " + disk.Mount, disk.Percent, true, v => L.F($"磁碟 {disk.Mount} 已用 {v}%"));
            Check("memory", row.Memory, true, v => L.F($"記憶體已用 {v}%"));
            bool busy = row.Cpu >= OverviewDialog.Bad - 0.5;
            Check("cpu", row.Cpu, busy && _busy.Contains(id), v => L.F($"CPU 用量 {v}%"));
            if (busy) _busy.Add(id); else _busy.Remove(id);
            if (texts.Count > 0) found.Add((row.Server.DisplayName, string.Join(L.T("、"), texts)));
        }
        if (found.Count == 0 || watched || !Notify || Minutes == 0) return;
        if (found.Count == 1) Alert?.Invoke(found[0].Name, found[0].Text);
        else Alert?.Invoke(L.F($"{found.Count} 台要注意"), string.Join("\n", found.Select(f => f.Name + L.T("：") + f.Text)));
    }
}
