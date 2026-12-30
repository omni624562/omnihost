using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace OmniHost;

/// <summary>一次查詢所有 SSH 主機的 CPU、記憶體、磁碟用量，要注意的排在最前面；按一下主機就連線。</summary>
public partial class OverviewView : UserControl
{
    /// <summary>一台的查詢結果。Status 是 null 代表沒有用量，原因在 Problem（空白 = 還在查）；Blocked = 根本不能查。</summary>
    internal sealed record Row(ServerProfile Server, bool Blocked, string Problem = "", HostStatus? Status = null, HostStatus? Before = null)
    {
        public double Cpu => Status!.CpuBusy >= 0 && Before is { CpuBusy: >= 0 } b && Status.CpuTotal > b.CpuTotal
            ? Math.Clamp((Status.CpuBusy - b.CpuBusy) * 100.0 / (Status.CpuTotal - b.CpuTotal), 0, 100) : -1;
        public double Memory => Status!.MemTotalKb > 0 && Status.MemAvailableKb >= 0 ? Math.Max(0, Status.MemTotalKb - Status.MemAvailableKb) * 100.0 / Status.MemTotalKb : -1;
        /// <summary>本機的磁碟，同一個裝置只算一次；光碟一定是滿的，不算。</summary>
        public List<HostStatus.Disk> Disks { get; init; } = [];
        /// <summary>失敗的服務，不含 .service。</summary>
        public List<string> Failed { get; init; } = [];
        public bool NeedsReboot { get; init; }
        /// <summary>可以更新的套件；自動更新時不查，沿用上次的。</summary>
        public List<Package> Updates { get; init; } = [];
        /// <summary>網站憑證；和套件一樣，自動更新時不查，沿用上次的。</summary>
        public List<Cert> Certs { get; init; } = [];
        public bool NoOpenSsl { get; init; }
        /// <summary>這次查了憑證，而且查得到用量。</summary>
        public bool AskedCerts { get; init; }
        /// <summary>Docker 或 Podman 的容器；null = 沒有安裝或讀不到。</summary>
        public List<Container>? Containers { get; init; }
        /// <summary>有 Docker 或 Podman，但是這個帳號不能查。</summary>
        public bool ContainersDenied { get; init; }
        /// <summary>和上次比對用的；自動更新時一天查一次，沒查就是 null。</summary>
        public HostFacts? Facts { get; init; }
        /// <summary>連不上（不是登入被拒絕，也不是不能查）。</summary>
        public bool Unreachable { get; init; }
        /// <summary>最滿的磁碟。</summary>
        public HostStatus.Disk? Fullest => Disks.OrderByDescending(d => d.Percent).FirstOrDefault();
        double Highest => Math.Round(Math.Max(Math.Max(Cpu, Memory), Fullest?.Percent ?? -1), MidpointRounding.AwayFromZero);

        /// <summary>排序用：0 = 90% 以上或憑證快到期（7 天內），1 = 連不上或讀不到，2 = 80% 以上、有服務失敗、容器異常或憑證 30 天內到期，3 = 正常，4 = 還在查，5 = 不能查。</summary>
        public int Rank => Blocked ? 5 : Status != null ? Highest >= Bad || Certs.Any(c => c.Urgent) ? 0 : Highest >= Warn || Failed.Count > 0 || Certs.Any(c => c.Soon) || Containers?.Any(c => c.State <= ContainerState.Failed) == true ? 2 : 3 : Problem.Length > 0 ? 1 : 4;
    }

    internal const int Warn = 80, Bad = 90;

    /// <summary>CPU 用量要隔一下查兩次相減，所以先取一次，過 1 秒再查全部。內容固定，不含任何使用者或遠端給的文字。</summary>
    internal const string Command = "head -n 1 /proc/stat; sleep 1; echo " + Mark + "; " + HostStatus.Command + "; " + LocalDisks + "; echo " + ServiceMark + "; " + Services + "; echo " + ContainerMark + "; " + ContainersCommand;
    /// <summary>使用者打開或按「重新查詢」時，再加上可以更新的套件、網站憑證，以及和上次比對用的資料。比較花時間，自動更新時不查。</summary>
    internal static string FullCommand(ServerProfile server) => Command + "; echo " + UpdateMark + "; " + Updates + "; echo " + CertMark + "; " + CertCommand(server) + "; echo " + FactMark + "; " + HostFacts.Command;
    /// <summary>只查本機的磁碟；舊版 df 遇到斷線的網路磁碟仍可能卡住，所以最多等 5 秒。查不到時還有 HostStatus.Command 的「/」。</summary>
    const string LocalDisks = "timeout -s KILL 5 df -Pkl";
    /// <summary>失敗的服務（systemd），以及 Debian、Ubuntu 更新後要重新開機時會有的檔案。</summary>
    const string Services = "timeout -s KILL 5 systemctl list-units --state=failed --type=service --no-legend --no-pager --full; ls " + RebootFile;
    const string RebootFile = "/var/run/reboot-required";
    const string Mark = "omnihost-next", ServiceMark = "omnihost-services", FactMark = "omnihost-facts";

    readonly IEnumerable<ServerProfile> _all; // 主視窗的伺服器清單，分頁開著的時候可能會改
    List<ServerProfile> _servers = [];
    readonly IReadOnlyList<TunnelProfile> _tunnels;
    readonly TunnelManager _manager;
    readonly string _knownHosts;
    readonly HostWatch _watch;
    CancellationTokenSource? _cts;
    Row[] _rows = [];
    string _summary = "";
    DateTime _asked = DateTime.Now; // 目前的結果是什麼時候查的

    /// <summary>使用者按了某一台主機：由主視窗連線，總覽留在自己的分頁，回來時結果還在。</summary>
    internal event Action<ServerProfile>? Open;

    internal OverviewView(IEnumerable<ServerProfile> servers, IReadOnlyList<TunnelProfile> tunnels, TunnelManager manager, string knownHosts, HostWatch? watch = null)
    {
        InitializeComponent();
        _watch = watch ?? new HostWatch();
        foreach (int minutes in HostWatch.Choices)
            Interval.Items.Add(new ComboBoxItem { Content = HostWatch.Name(minutes), Tag = minutes, IsSelected = minutes == _watch.Minutes });
        Notify.IsChecked = _watch.Notify;
        ShowWatch();
        Interval.SelectionChanged += (_, _) => SaveWatch();
        Notify.Click += (_, _) => SaveWatch();
        _watch.Changed += ShowWatch; // 設定視窗也能改
        (_all, _tunnels, _manager, _knownHosts) = (servers, tunnels, manager, knownHosts);
        Fill(Header, [L.T("主機"), "CPU", L.T("記憶體"), L.T("磁碟"), L.T("開機")]);
        foreach (TextBlock t in Header.Children) { t.FontSize = 12; Color(t, "TextFillColorSecondaryBrush"); }
        GroupBox.SelectionChanged += Filter_Changed;
        _ = QueryAsync();
    }

    List<ServerProfile> SshServers => [.. _all.Where(s => s.Kind == ServerKind.Ssh)];

    /// <summary>切到這個分頁：伺服器有增減才重新查，否則保留原本的結果。</summary>
    internal void Reopen()
    {
        if (_cts == null && !SshServers.SequenceEqual(_servers)) _ = QueryAsync();
    }

    /// <summary>關閉分頁：停掉還在進行的查詢。</summary>
    internal void Stop()
    {
        _watch.Changed -= ShowWatch;
        _cts?.Cancel();
        foreach (var d in _details.Values) d.Cts.Cancel();
    }

    void Refresh_Click(object sender, RoutedEventArgs e) => _ = QueryAsync();

    void SaveWatch()
    {
        int minutes = (int)((ComboBoxItem)Interval.SelectedItem).Tag;
        if (minutes != _watch.Minutes || Notify.IsChecked != _watch.Notify) _watch.Set(minutes, Notify.IsChecked == true);
    }

    void ShowWatch()
    {
        Notify.IsChecked = _watch.Notify; // 先改通知：改間隔會觸發 SaveWatch
        Interval.SelectedIndex = Array.IndexOf(HostWatch.Choices, _watch.Minutes);
        Notify.IsEnabled = WatchNote.IsEnabled = _watch.Minutes > 0;
    }

    /// <param name="auto">時間到了自動更新：查完才換掉畫面上的結果。</param>
    internal async Task QueryAsync(bool auto = false)
    {
        if (_cts != null) return;
        var cts = _cts = new CancellationTokenSource();
        RefreshButton.IsEnabled = ExportButton.IsEnabled = false;
        _servers = SshServers;
        FillGroups();
        if (!auto)
        {
            _watch.Paused.Clear();
            foreach (var s in _details.Keys.ToList()) Collapse(s);
        }
        var rows = await QueryAllAsync(_servers, _tunnels, _manager, MultiRun.KnownHosts(_knownHosts), _watch.Paused, auto, (now, finished, total) =>
        {
            if (auto || cts.IsCancellationRequested) return;
            _rows = now;
            Show(total > 0 ? L.F($"查詢中：{finished}/{total}") : "");
        }, cts.Token, _watch.CertsDue);
        _cts = null;
        bool closed = cts.IsCancellationRequested;
        cts.Dispose();
        if (closed) return;
        _rows = auto ? [.. rows.Select(r => _rows.FirstOrDefault(o => o.Server == r.Server) is { } old ? r with { Updates = old.Updates, Certs = r.AskedCerts ? r.Certs : old.Certs, NoOpenSsl = r.AskedCerts ? r.NoOpenSsl : old.NoOpenSsl } : r)] : rows;
        rows = _rows;
        _asked = DateTime.Now;
        _watch.Report(rows, IsVisible && Window.GetWindow(this)?.IsActive == true); // 先記下，畫面才列得出這次的變化
        string time = DateTime.Now.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        int attention = rows.Count(r => r.Rank <= 2);
        Show(_servers.Count == 0 ? L.T("還沒有 SSH 伺服器")
            : L.F($"{_servers.Count} 台") + " · " + (rows.All(r => r.Blocked) ? L.T("沒有可以查詢的主機") : (attention > 0 ? L.F($"{attention} 台要注意") : L.T("都正常")) + " · " + L.F($"{time} 查詢")));
        RefreshButton.IsEnabled = true;
        ExportButton.IsEnabled = rows.Length > 0;
    }

    /// <summary>查詢全部主機。progress：目前的結果、查完幾台、共幾台。</summary>
    /// <param name="certsDue">自動更新時，這一台的憑證今天還沒查過。</param>
    /// <param name="paused">登入被拒絕過的主機：自動更新時不再試，等使用者按「重新查詢」。</param>
    internal static async Task<Row[]> QueryAllAsync(IReadOnlyList<ServerProfile> servers, IReadOnlyList<TunnelProfile> tunnels, TunnelManager manager, IReadOnlyDictionary<string, string> known,
                                                    HashSet<Guid> paused, bool auto, Action<Row[], int, int>? progress, CancellationToken ct, Func<Guid, bool>? certsDue = null)
    {
        TunnelProfile? Via(ServerProfile s) => tunnels.FirstOrDefault(t => t.Id == s.TunnelId);
        Row First(ServerProfile s) => MultiRun.Blocked(s, known) is { Length: > 0 } why ? new(s, true, why)
            : !auto ? new(s, false)
            : paused.Contains(s.Id) ? new(s, false, L.T("登入失敗，已暫停自動更新；確認後按「重新查詢」"))
            : Via(s) is { } t && !manager.IsQuiet(t, known) ? new(s, true, L.T("跳板主機要輸入密碼，不自動更新")) : new(s, false);
        Row[] rows = [.. servers.Select(First)];
        var todo = Enumerable.Range(0, rows.Length).Where(i => rows[i] is { Blocked: false, Problem: "" }).ToList();
        int finished = 0;
        progress?.Invoke(rows, 0, todo.Count);
        using var gate = new SemaphoreSlim(MultiRun.AtOnce);
        await Task.WhenAll(todo.Select(async i =>
        {
            var s = servers[i];
            await gate.WaitAsync();
            try
            {
                if (ct.IsCancellationRequested) return;
                bool certs = !auto || certsDue?.Invoke(s.Id) == true;
                var r = await MultiRun.RunAsync(s, Via(s), manager, known, !auto ? FullCommand(s) : certs ? Command + "; echo " + CertMark + "; " + CertCommand(s) + "; echo " + FactMark + "; " + HostFacts.Command : Command, ct);
                if (r.Refused) paused.Add(s.Id);
                var row = Read(s, r);
                rows[i] = row with { AskedCerts = certs && row.Status != null };
            }
            finally { gate.Release(); }
            progress?.Invoke(rows, ++finished, todo.Count);
        }));
        return rows;
    }

    static Row Read(ServerProfile s, MultiRun.Result r)
    {
        if (r.ExitCode == null) return new(s, false, r.Problem) { Unreachable = !r.Refused };
        var parts = r.Output.Split(Mark, 2);
        var facts = parts[^1].Split(FactMark, 2);
        var certs = facts[0].Split(CertMark, 2);
        var updates = certs[0].Split(UpdateMark, 2);
        var containers = updates[0].Split(ContainerMark, 2);
        var services = containers[0].Split(ServiceMark, 2);
        parts[^1] = services[0];
        var lines = services.Length < 2 ? [] : services[1].Split('\n').Select(l => l.Trim()).ToList();
        return parts.Length == 2 && HostStatus.Parse(parts[1]) is { } now ? new(s, false, "", now, HostStatus.Parse(parts[0]))
        {
            Disks = [.. (HostStatus.Mounts(parts[1]) ?? []).Where(d => !d.Device.StartsWith("/dev/sr", StringComparison.Ordinal)).DistinctBy(d => d.Device)],
            // 一行是「● nginx.service loaded failed failed 說明」，舊版沒有前面的圓點
            Failed = [.. lines.Select(l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).SkipWhile(f => f is "●" or "*").ToArray())
                             .Where(f => f.Length >= 4 && f[0].EndsWith(".service", StringComparison.Ordinal) && f[2] == "failed").Select(f => f[0][..^".service".Length])],
            NeedsReboot = lines.Contains(RebootFile),
            Updates = updates.Length < 2 ? [] : Packages(updates[1]),
            Certs = certs.Length < 2 ? [] : Certs(s, certs[1]),
            Containers = containers.Length < 2 ? null : ParseContainers(containers[1]),
            ContainersDenied = containers.Length > 1 && Denied(containers[1]),
            Facts = facts.Length < 2 ? null : HostFacts.Parse(facts[1], DateTime.UtcNow),
            NoOpenSsl = certs.Length > 1 && certs[1].Contains(NoOpenSsl),
        } : new(s, false, L.T("讀不到用量，可能不是 Linux"));
    }

    void Show(string summary)
    {
        _summary = summary;
        var visible = Visible();
        Summary.Text = summary + (visible.Count < _rows.Length ? " · " + L.F($"列出 {visible.Count} 台") : "");
        bool timeline = ShowChanges.IsChecked == true;
        Header.Visibility = timeline ? Visibility.Collapsed : Visibility.Visible;
        OnlyAttention.IsEnabled = !timeline;
        if (timeline) { ShowTimeline(visible); return; }
        _timeline = "";
        // 重畫會讓鍵盤焦點不見：記住是哪一台，畫完放回去
        var focused = (System.Windows.Input.Keyboard.FocusedElement as FrameworkElement)?.Tag as ServerProfile;
        Rows.Children.Clear();
        if (visible.Count == 0 && _rows.Length > 0) Rows.Children.Add(Note(L.T("沒有符合的主機")));
        foreach (var row in visible.OrderBy(r => r.Rank).ThenBy(r => r.Server.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            var button = NewRow(row);
            Rows.Children.Add(button);
            if (_details.TryGetValue(row.Server, out var detail)) Rows.Children.Add(detail.Panel);
            if (focused == row.Server) button.Focus();
        }
    }

    Button NewRow(Row row)
    {
        var grid = new Grid();
        string name = row.Server.DisplayName;
        if (row.Status is { } s)
        {
            string Percent(double v) => v < 0 ? "—" : Math.Round(v, MidpointRounding.AwayFromZero).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "%";
            var disk = row.Fullest;
            Fill(grid, [name, Percent(row.Cpu), Percent(row.Memory), disk == null ? "—" : Percent(disk.Percent) + (disk.Percent >= Bad ? " " + L.T("快滿了") : "") + " · " + disk.Mount,
                        s.Items(s).FirstOrDefault(i => i.Kind == "up")?.Value ?? "—"]);
            foreach (var (i, value) in new[] { (1, row.Cpu), (2, row.Memory), (3, disk?.Percent ?? -1.0) })
                if (Math.Round(value, MidpointRounding.AwayFromZero) is >= Warn and var v)
                {
                    var cell = (TextBlock)grid.Children[i];
                    cell.FontWeight = FontWeights.SemiBold;
                    Color(cell, v >= Bad ? "SystemFillColorCriticalBrush" : "SystemFillColorCautionBrush");
                }
            if (disk != null)
            {
                var cell = (TextBlock)grid.Children[3];
                string shown = cell.Text;
                cell.Inlines.Clear();
                cell.Inlines.Add(Link(row.Server, "disk:" + disk.Mount, shown, L.T("按一下看哪些資料夾最佔空間") + "\n" + string.Join("\n", row.Disks.Select(d => $"{d.Mount}  {d.Percent}%")), // 位置太長時會被截斷
                                      disk.Percent >= Warn, b => OpenFolders(b, row.Server, disk.Mount)));
            }
            void AddNote(TextBlock note)
            {
                if (grid.RowDefinitions.Count == 0) grid.RowDefinitions.Add(new RowDefinition());
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetRow(note, grid.RowDefinitions.Count - 1);
                Grid.SetColumnSpan(note, 5);
                grid.Children.Add(note);
            }
            if (row.Failed.Count > 0 || row.NeedsReboot)
            {
                var note = new TextBlock { FontSize = 12, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
                if (row.Failed.Count > 0)
                {
                    const string names = "\u0001";
                    var around = L.F($"{row.Failed.Count} 個服務失敗：{names}").Split(names);
                    note.Inlines.Add("⚠ " + around[0]);
                    foreach (string service in row.Failed)
                    {
                        if (service != row.Failed[0]) note.Inlines.Add(L.T("、"));
                        note.Inlines.Add(ServiceName().IsMatch(service) ? Link(row.Server, "service:" + service, service, L.T("按一下看失敗的原因"), true, b => OpenService(b, row.Server, service)) : new System.Windows.Documents.Run(service));
                    }
                    note.Inlines.Add(around[^1]);
                }
                if (row.NeedsReboot) note.Inlines.Add((row.Failed.Count > 0 ? " · " : "") + L.T("需要重新開機"));
                Color(note, row.Failed.Count > 0 ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush");
                AddNote(note);
            }
            if (ContainerNote(row) is { } boxes) AddNote(boxes);
            if (CertNote(row) is { } expiring) AddNote(expiring);
            if (row.Updates.Count > 0) AddNote(UpdateNote(row));
            if (ChangeNote(row) is { } changes) AddNote(changes);
        }
        else
        {
            string text = row.Blocked ? L.T("沒有查詢：") + row.Problem : row.Problem.Length > 0 ? row.Problem : L.T("查詢中…");
            Fill(grid, [name, text]);
            Grid.SetColumnSpan(grid.Children[1], 4);
            ((TextBlock)grid.Children[1]).TextWrapping = TextWrapping.Wrap;
            Color((TextBlock)grid.Children[1], row.Rank == 1 ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
        }
        var button = new Button
        {
            Content = grid, Tag = row.Server, ToolTip = row.Server.Address, Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(button, string.Join("，", grid.Children.OfType<TextBlock>().Select((t, i) => i == 0 || i >= Header.Children.Count || row.Status == null ? Shown(t) : ((TextBlock)Header.Children[i]).Text + " " + Shown(t))));
        button.Click += (_, _) => Open?.Invoke(row.Server);
        return button;
    }

    static void Fill(Grid grid, string[] cells)
    {
        foreach (double width in new[] { 1.8, 0.7, 0.8, 1.9, 1.2 }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
        for (int i = 0; i < cells.Length; i++)
        {
            var t = new TextBlock { Text = cells[i], TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(t, i);
            grid.Children.Add(t);
        }
    }

    static void Color(TextBlock t, string brush) => t.SetResourceReference(TextBlock.ForegroundProperty, brush);
}
