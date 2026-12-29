using System.Windows;
using System.Windows.Interop;

namespace OmniHost;

/// <summary>主機總覽：打開視窗，以及關掉視窗後仍在背景定時更新、有狀況時通知。</summary>
public partial class MainWindow
{
    readonly HostWatch _watch = new(new DiskHistory(AppPaths.File("disk-history.json")));
    readonly System.Windows.Threading.DispatcherTimer _watchTimer = new();
    OverviewDialog? _overview;
    bool _watching;

    /// <summary>讀完設定後呼叫。</summary>
    void StartWatch(int minutes, bool notify)
    {
        _watch.Set(minutes, notify);
        _watch.Changed += () => { ResetWatchTimer(); SaveSettings(); };
        _watch.Alert += (title, text) => ShowNotice(title, text, () =>
        {
            ShowFromTray();
            if (!_locked && _overview == null && !ComponentDispatcher.IsThreadModal) OpenOverview();
        });
        _watchTimer.Tick += (_, _) => _ = WatchAsync();
        ResetWatchTimer();
    }

    void ResetWatchTimer()
    {
        _watchTimer.Stop();
        if (_watch.Minutes == 0) return;
        _watchTimer.Interval = TimeSpan.FromMinutes(_watch.Minutes);
        _watchTimer.Start();
    }

    async Task WatchAsync()
    {
        if (_watching || _locked && _tabBeforeLock == null) return; // 啟動後還沒解鎖過：不使用已存的密碼
        _watching = true;
        try
        {
            if (_overview != null) { await _overview.QueryAsync(auto: true); return; }
            var servers = _servers.Where(s => s.Kind == ServerKind.Ssh).ToList();
            _watch.Report(await OverviewDialog.QueryAllAsync(servers, _tunnels, _tunnelManager, MultiRun.KnownHosts(KnownHostsPath), _watch.Paused, true, null, CancellationToken.None, _watch.CertsDue), false);
        }
        finally { _watching = false; }
    }

    void Overview_Click(object sender, RoutedEventArgs e) => OpenOverview();

    void OpenOverview()
    {
        var dlg = _overview = new OverviewDialog(_servers, _tunnels, _tunnelManager, KnownHostsPath, _watch) { Owner = this };
        try { dlg.ShowDialog(); }
        finally { _overview = null; }
        if (dlg.Chosen is { } server) ConnectServer(server);
    }
}
