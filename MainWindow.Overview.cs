using System.Windows;
using System.Windows.Interop;

namespace OmniHost;

/// <summary>主機總覽：打開分頁，以及關掉分頁後仍在背景定時更新、有狀況時通知。</summary>
public partial class MainWindow
{
    readonly HostWatch _watch = new(new DiskHistory(AppPaths.File("disk-history.json")), new HostChanges(AppPaths.File("host-changes.json")));
    readonly System.Windows.Threading.DispatcherTimer _watchTimer = new();
    bool _watching;

    /// <summary>讀完設定後呼叫。</summary>
    void StartWatch(int minutes, bool notify)
    {
        _watch.Set(minutes, notify);
        _watch.Changed += () => { ResetWatchTimer(); SaveSettings(); ShowWatchSettings(); };
        _watch.Alert += (title, text) => ShowNotice(title, text, () =>
        {
            ShowFromTray();
            if (!_locked && !ComponentDispatcher.IsThreadModal) OpenOverview();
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
            if (_tabs.Select(t => t.Content).OfType<OverviewView>().FirstOrDefault() is { } open) { await open.QueryAsync(auto: true); return; }
            var servers = _servers.Where(s => s.Kind == ServerKind.Ssh).ToList();
            _watch.Report(await OverviewView.QueryAllAsync(servers, _tunnels, _tunnelManager, MultiRun.KnownHosts(KnownHostsPath), _watch.Paused, true, null, CancellationToken.None, _watch.CertsDue), false);
        }
        finally { _watching = false; }
    }

    void Overview_Click(object sender, RoutedEventArgs e) => OpenOverview();

    const string OverviewIcon = "\uE9D9"; // 和首頁的「總覽」按鈕相同

    /// <summary>「主機總覽」分頁：只開一個，已經開著就切過去，結果還在。</summary>
    void OpenOverview()
    {
        if (_tabs.FirstOrDefault(t => t.Content is OverviewView) is { } open) { SelectTab(open); return; }
        var view = new OverviewView(_servers, _tunnels, _tunnelManager, KnownHostsPath, _watch);
        view.Open += ConnectServer;
        SelectTab(AddTab(L.T("主機總覽"), view, closable: true, icon: OverviewIcon));
    }
}
