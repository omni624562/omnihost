using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;

namespace OmniHost;

public partial class MainWindow : Window
{
    static readonly string KnownHostsPath = AppPaths.File("known_hosts.txt");
    static readonly string SettingsPath = AppPaths.File("settings.txt");

    string? _lastRemoteClipboard; // 最近一次從 Pi 收到的剪貼簿，用來避免回送造成迴圈

    readonly List<ServerProfile> _servers;
    readonly List<TunnelProfile> _tunnels;
    readonly TunnelManager _tunnelManager;

    /// <summary>一個分頁：標籤、內容，連線分頁另有 View（VNC 或 RDP）。</summary>
    sealed class Tab
    {
        public required Border Header;
        public required TextBlock Title;
        public Ellipse? Dot;
        public required FrameworkElement Content;
        public ISessionView? View;
        public required Button Select;
        /// <summary>頁籤上緣的顏色標籤色條（只有連線分頁有）。</summary>
        public Border? ColorStrip;
        /// <summary>SSH 終端機分頁的右側分割窗格（null = 沒分割）。</summary>
        public SshView? Split;
        /// <summary>這個分頁連線用的密碼（分割窗格再連一條用，只放在記憶體）。</summary>
        public string? Pass;
        /// <summary>同一台伺服器的第幾個分頁（SSH 可開多個）。</summary>
        public int Number = 1;
        /// <summary>離開分頁前拍下的縮圖（RDP、SSH）。</summary>
        public System.Windows.Media.Imaging.BitmapSource? Preview;
        /// <summary>移到獨立視窗時的視窗（null = 在主視窗的分頁裡）。</summary>
        public DetachedWindow? Window;
    }

    readonly List<Tab> _tabs = [];
    readonly Tab _home;
    Tab _active;

    public MainWindow()
    {
        InitializeComponent();
        TabStrip.OverflowChanged += () => TabListButton.Visibility = TabStrip.Overflow ? Visibility.Visible : Visibility.Collapsed;

        // 設定檔（v2）：第 1 行 "v2"、同步剪貼簿、解析度跟隨視窗、視窗位置大小、磚的排序（後兩項可省略）。伺服器清單另存 servers.json
        // 舊格式（主機、Port、帳號、同步剪貼簿、編碼、記住密碼、解析度跟隨）會轉成第一台伺服器
        _servers = ServerStore.Load();
        _tunnels = TunnelStore.Load();
        _tunnelManager = new TunnelManager
        {
            AskSecret = AskTunnelSecret,
            VerifyHostKey = (t, key, fp) => CheckFingerprint(key, fp, L.T("SSH 主機金鑰"),
                label: L.F($"跳板主機「{t.DisplayName}」（{t.Host}:{t.Port}）")),
        };
        string savedSort = "custom";
        try
        {
            var s = File.Exists(SettingsPath) ? File.ReadAllLines(SettingsPath) : [];
            if (s.Length >= 3 && s[0] == "v2")
            {
                ClipboardSync.IsChecked = s[1] == "1";
                FollowWindowSize.IsChecked = s[2] == "1";
                if (s.Length >= 4) RestorePlacement(s[3]);
                if (s.Length >= 5) savedSort = s[4];
                if (s.Length >= 6) RestoreHandlePosition(s[5]);
                if (s.Length >= 7) _collapsedGroups.UnionWith(s[6].Split('\t', StringSplitOptions.RemoveEmptyEntries));
                if (s.Length >= 8) RequireHello.IsChecked = s[7] == "1";
                if (s.Length >= 9) RestoreTabs.IsChecked = s[8] == "1";
                if (s.Length >= 10) _savedTabs = s[9];
                if (RestoreTabs.IsChecked) _tabsToRestore = _savedTabs;
                if (s.Length >= 11) IdleLock.IsChecked = s[10] == "1";
                if (s.Length >= 12) CloseToTray.IsChecked = s[11] == "1";
                if (s.Length >= 14) ShowHostStatus.IsChecked = s[13] == "1"; // 預設關閉。第 13 行是語言（見 Lang.cs）
                SshView.HostStatusEnabled = ShowHostStatus.IsChecked;
            }
            else if (s.Length >= 4)
            {
                ClipboardSync.IsChecked = s[3] == "1";
                if (s.Length >= 7) FollowWindowSize.IsChecked = s[6] == "1";
                if (_servers.Count == 0 && s[0].Trim().Length > 0)
                {
                    _servers.Add(new ServerProfile
                    {
                        Host = s[0].Trim(),
                        Port = int.TryParse(s[1], out int p) ? p : 5900,
                        User = s[2],
                        PreferTight = !(s.Length >= 5 && s[4] == "1"),
                        RememberPassword = s.Length >= 6 && s[5] == "1",
                    });
                    ServerStore.Save(_servers);
                }
            }
        }
        catch (IOException) { }

        _edgeTimer.Tick += EdgeTimer_Tick;
        // 標題列收起時的小按鈕是獨立的 Popup 視窗，切到其他程式時要藏起來，才不會浮在別的程式上面
        Activated += (_, _) => { if (_titleHidden && !TitleBarPopup.IsOpen) ShowHandle(true); };
        Deactivated += (_, _) => ShowHandle(false);
        TitleBar.SizeChanged += (_, _) => StatusText.MaxWidth = Math.Clamp(TitleBar.ActualWidth - 500, 60, 420); // 視窗窄時縮短狀態文字
        ContentHost.SizeChanged += (_, _) => { if (HandlePopup.IsOpen) PlaceHandle(); };
        ServerList.ItemsSource = _serverCards;
        TunnelList.ItemsSource = _tunnelCards;
        _home = AddTab(L.T("首頁"), HomePage, closable: false, icon: "", iconOnly: true);
        _active = _home;
        SelectTab(_home);
        SetSort(savedSort); // 也會更新磚

        // 工作列跳躍清單：最近連線的伺服器；其他程式（點跳躍清單啟動的）交過來的連線要求在這裡處理
        ServerStore.Saved += JumpListSupport.Update;
        JumpListSupport.Update(_servers);
        JumpListSupport.Listen(id => Dispatcher.BeginInvoke(() =>
        {
            ShowFromTray(); // 縮在通知區時也要開回來
            ConnectById(id);
        }));

        // 通知區圖示（有開「關閉視窗時縮到通知區」才顯示）；Windows 登出關機時要真的結束，不能縮到通知區
        UpdateTray();
        Application.Current.SessionEnding += (_, _) => _exiting = _loggingOff = true;

        // 啟動時用 Windows Hello 解鎖：先蓋住首頁，視窗顯示後跳出驗證
        if (RequireHello.IsChecked)
        {
            Lock();
            ContentRendered += (_, _) => _ = UnlockAsync();
        }
        // 重開上次的分頁：視窗顯示後再連（鎖定中就等解鎖後）
        ContentRendered += (_, _) => { if (!_locked) RestoreLastTabs(); };

        _idleTimer.Tick += (_, _) => CheckIdle();
        _idleTimer.Start();

        _onlineTimer.Tick += (_, _) => _ = CheckOnlineAsync();
        _onlineTimer.Start();
        _ = CheckOnlineAsync();

        // 自動更新：清掉上次更新留下的舊檔；到了該檢查的時間就在背景查一次
        Updater.CleanUp();
        ContentRendered += (_, _) => { if (!AppPaths.IsOverridden) ShowUpdatedNotes(); _ = AutoUpdateCheckAsync(); };
    }

    // ── 更新 ─────────────────────────────────────────────

    bool _updating; // 新版已經換上、使用者按了「立即重新啟動」：關閉時不再問連線，關完啟動新版

    /// <summary>啟動後過幾秒在背景檢查一次（有開自動檢查、到了間隔才查）；連不上就算了，下次再查。</summary>
    async Task AutoUpdateCheckAsync()
    {
        if (Updater.Ready != null || !Updater.Due(DateTime.UtcNow)) return;
        await Task.Delay(TimeSpan.FromSeconds(5));
        try
        {
            var latest = await Updater.CheckAsync();
            if (Updater.IsNewer(latest) && !_locked && IsVisible) await UpdateAsync(latest);
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException or InvalidDataException) { }
    }

    /// <summary>說明太長時只留前面幾行（詢問視窗放不下整篇）。</summary>
    static string Shorten(string notes, int maxLines = 12)
    {
        string[] lines = notes.Split('\n');
        return lines.Length <= maxLines ? notes : string.Join("\n", lines.Take(maxLines)) + "\n…";
    }

    /// <summary>剛更新到這一版：說明改了什麼（只在更新後第一次開啟時）。</summary>
    void ShowUpdatedNotes()
    {
        if (Updater.TakeUpdateNotes() is not { } notes) return;
        SetStatus(L.F($"已更新到 {AboutDialog.Version}"), DotOk);
        if (notes.Length == 0) return;
        MessageBox.Show(this, L.T("這一版改了這些：") + "\n\n" + Shorten(notes, 20), L.F($"已更新到 {AboutDialog.Version}"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    internal int LiveConnections => _tabs.Count(t => t.View?.State == SessionState.Connected);

    /// <summary>
    /// 有新版本：下載並核對，然後關閉程式、換掉執行檔、啟動新版，一次做完。
    /// ask：先問一次（啟動時自動檢查到的）；從「關於」視窗按「下載並更新」的不再問。report 收進度文字，owner 是訊息視窗要蓋在誰上面。
    /// </summary>
    internal async Task UpdateAsync(Updater.Release release, bool ask = true, Window? owner = null, Action<string>? report = null)
    {
        owner ??= this;
        void Say(string text, Brush dot) { SetStatus(text, dot); report?.Invoke(text); }
        if (Updater.Ready != null) { OfferRestart(owner, report); return; } // 已經換上新版，只差重新啟動
        string version = release.Version.ToString(3);
        if (!Updater.CanSelfUpdate)
        {
            if (ConfirmDialog.Ask(owner, L.T("更新 OmniHost"), L.F($"有新版本 {version}（目前是 {AboutDialog.Version}）。\n\n這是開發用的建置，不能自己更新。要開啟下載頁面嗎？"),
                                  L.T("開啟下載頁面"), defaultYes: true) == MessageBoxResult.Yes) Updater.OpenPage(release.PageUrl);
            return;
        }
        int live = LiveConnections;
        string notes = Updater.PlainNotes(release.Notes);
        string text = L.F($"有新版本 {version}（目前是 {AboutDialog.Version}）。") +
                      (notes.Length > 0 ? "\n\n" + L.T("這一版改了這些：") + "\n" + Shorten(notes) : "") +
                      "\n\n" + L.F($"要下載並更新嗎？大小約 {release.Size / 1048576.0:0} MB。更新時程式和連線照常執行，下載完再決定要不要重新啟動。");
        if (ask && ConfirmDialog.Ask(owner, L.T("更新 OmniHost"), text, L.T("下載並更新"), cancel: L.T("稍後"),
                                     after: L.T("下載的檔案會和 GitHub 公布的檢查碼核對，相符才會使用。"), defaultYes: live == 0) != MessageBoxResult.Yes) return;
        try
        {
            int shown = -1;
            var progress = new Progress<double>(p =>
            {
                int percent = (int)(p * 100);
                if (percent != shown) Say(L.F($"正在下載 OmniHost {version}… {shown = percent}%"), DotBusy);
            });
            Say(L.F($"正在下載 OmniHost {version}…"), DotBusy);
            await Updater.DownloadAsync(release, progress, CancellationToken.None);
            Updater.Swap(); // 下載、核對完就換上新檔：程式照常執行（連線不受影響），下次啟動就是新版
            Updater.Ready = release.Version;
            Updater.RememberUpdate(release); // 新版第一次開啟時說明改了什麼
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Say(L.T("更新沒有完成"), DotError);
            if (ConfirmDialog.Ask(owner, L.T("更新 OmniHost"), L.F($"更新沒有完成：{e.Message}\n\n要開啟下載頁面，自己下載新版嗎？"),
                                  L.T("開啟下載頁面"), defaultYes: true) == MessageBoxResult.Yes) Updater.OpenPage(release.PageUrl);
            return;
        }
        OfferRestart(owner, report);
    }

    /// <summary>新版已經換上：問要不要現在重新啟動。選「稍後」就繼續用，下次啟動自然是新版。</summary>
    internal void OfferRestart(Window? owner = null, Action<string>? report = null)
    {
        if (Updater.Ready is not { } ready) return;
        string version = ready.ToString(3), done = L.F($"OmniHost {version} 已下載，重新啟動即可更新");
        SetStatus(done, DotOk);
        report?.Invoke(done);
        int live = LiveConnections;
        if (ConfirmDialog.Ask(owner ?? this, L.T("更新 OmniHost"), L.F($"OmniHost {version} 已下載完成，重新啟動就會使用新版。") +
                              (live > 0 ? "\n\n" + L.F($"目前有 {live} 個連線開著，重新啟動時會中斷。") : ""),
                              L.T("立即重新啟動"), cancel: L.T("稍後"), defaultYes: live == 0) != MessageBoxResult.Yes) return;
        _updating = _exiting = true;
        Close();
        _updating = false; // 還在這裡表示關閉被取消（例如還有檔案沒存回）；新版已經換上，下次啟動就會用到
    }

    // ── 磚上的線上狀態 ─────────────────────────────

    readonly System.Windows.Threading.DispatcherTimer _onlineTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    bool _checkingOnline;

    /// <summary>
    /// 檢查直接連線的伺服器是否在線上：先 ping，沒回應（例如 Windows 預設擋 ping）再試連接埠。
    /// 能 ping 就不碰連接埠，避免在 SSH 伺服器的登入紀錄留下大量連線（也避免被 fail2ban 誤判）。
    /// 經由 tunnel 的伺服器不檢查。
    /// </summary>
    async Task CheckOnlineAsync()
    {
        if (_checkingOnline) return;
        _checkingOnline = true;
        try
        {
            var targets = _servers.Where(s => s.TunnelId == null && s.Host.Length > 0).ToList();
            var results = await Task.WhenAll(targets.Select(s => IsOnlineAsync(s.Host, s.Port)));
            bool changed = false;
            foreach (var (s, isOnline) in targets.Zip(results))
                if (s.Online != isOnline) { s.Online = isOnline; changed = true; }
            foreach (var s in _servers.Where(s => s.TunnelId != null && s.Online != null)) { s.Online = null; changed = true; }
            // 連不上的虛擬機磚：查 Hyper-V 狀態，關機時磚上顯示「已關機 · 點一下開機」
            var vms = _servers.Where(s => s.Online == false && s.CanStartVm).Select(s => s.VmTarget).Distinct().ToList();
            var states = vms.Count > 0 ? await GetVmStatesAsync(vms) : [];
            foreach (var s in _servers)
            {
                string? st = s.Online == false && s.CanStartVm ? states.GetValueOrDefault(s.VmTarget) : null;
                if (s.VmState != st) { s.VmState = st; changed = true; }
            }
            if (changed) RefreshServers();
        }
        finally { _checkingOnline = false; }
    }

    static async Task<bool> IsOnlineAsync(string host, int port)
    {
        try
        {
            using var ping = new System.Net.NetworkInformation.Ping();
            if ((await ping.SendPingAsync(host, 1500)).Status == System.Net.NetworkInformation.IPStatus.Success) return true;
        }
        catch (System.Net.NetworkInformation.PingException) { } // 名稱查不到等
        try
        {
            using var cts = new CancellationTokenSource(2500);
            using var tcp = new System.Net.Sockets.TcpClient();
            await tcp.ConnectAsync(host, port, cts.Token);
            return true;
        }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or OperationCanceledException) { return false; }
    }

    void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // 縮到通知區：只藏起視窗，連線在背景繼續
        if (CloseToTray.IsChecked && !_exiting && _tray != null)
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown) { _trayHintShown = true; _tray.ShowHint(); }
            SaveSettings();
            return;
        }
        // 直接編輯的遠端檔案還有修改沒存回：先問（Windows 登出時不問，暫存檔一樣會留著）
        if (!_loggingOff && RemoteEdits.Unsent() is { Count: > 0 } unsent &&
            !RemoteEdits.Ask(L.F($"這些檔案有修改還沒存回伺服器：\n\n{string.Join("\n", unsent.Select(u => u.LocalPath))}\n\n仍要關閉 OmniHost 嗎？上面的檔案會留在這台電腦上，但不會自動存回。"),
                L.T("還沒存回伺服器"), L.T("仍要關閉")))
        {
            e.Cancel = true;
            _exiting = false;
            return;
        }
        // 還有連線開著：先問（Windows 登出時不問）
        if (!_loggingOff && !_updating && !ConfirmClose(_tabs))
        {
            e.Cancel = true;
            _exiting = false;
            return;
        }
        _tray?.Dispose();
        _tray = null;
        // 記下開著的連線分頁（依分頁順序；檔案分頁加 f），下次啟動可重開
        _openTabsAtClose = string.Join("\t", _tabs.Where(t => t.View is { State: not SessionState.Ended })
                                                  .Select(t => t.View!.Profile.Id.ToString("N") + (t.View is SftpView ? ":f" : "")));
        foreach (var t in _tabs) { t.View?.Close(); t.Split?.Close(); TakeWindow(t)?.Dismiss(); }
        RemoteEdits.CleanUp();
        SaveSettings();
        if (_updating)
        {
            // 設定都存好了才啟動新版（執行檔在下載完時已經換好）
            try { Updater.StartNew(); }
            catch (System.ComponentModel.Win32Exception ex)
            {
                MessageBox.Show(L.F($"新版沒有啟動：{ex.Message}\n\n請自己再開一次 OmniHost。"), L.T("更新 OmniHost"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    // ── 通知區（系統匣） ─────────────────────────────────

    TrayIcon? _tray;
    bool _exiting;       // 從通知區選「結束」或 Windows 登出：真的關閉
    bool _loggingOff;    // Windows 登出或關機
    bool _trayHintShown; // 第一次縮到通知區才提示

    void UpdateTray()
    {
        if (CloseToTray.IsChecked)
        {
            _tray ??= new TrayIcon(
                () => _servers.OrderByDescending(s => s.LastConnected ?? DateTime.MinValue).Take(12),
                ShowFromTray,
                p => { ShowFromTray(); ConnectServer(p); },
                () => { _exiting = true; Close(); });
            _tray.Visible = true;
        }
        else
        {
            _tray?.Dispose();
            _tray = null;
        }
    }

    string _language = L.Setting; // 介面語言的選擇（"" = 跟隨 Windows），下次啟動生效

    void LanguageMenu_Opened(object sender, RoutedEventArgs e)
    {
        foreach (MenuItem m in LanguageMenu.Items) m.IsChecked = (string)m.Tag == _language;
    }

    void Language_Click(object sender, RoutedEventArgs e)
    {
        string language = (string)((MenuItem)sender).Tag;
        if (language == _language) return;
        _language = language;
        SaveSettings();
        MessageBox.Show(this, L.T("重新啟動 OmniHost 後會換成新的語言。"), L.T("語言"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    void CloseToTray_Click(object sender, RoutedEventArgs e)
    {
        UpdateTray();
        SaveSettings();
    }

    /// <summary>AI 設定；存好後直接打開目前 SSH 分頁的 AI 面板，不在 SSH 分頁時說明在哪裡使用。</summary>
    void AiSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!AiSettingsDialog.Open(this) || !AiSettings.Current.Enabled) return;
        if (_active.View is SshView { State: SessionState.Connected } ssh) ssh.OpenAi();
        else SetStatus(L.T("AI 助理已開啟：連上 SSH 後，按標題列的「AI」使用"), Brushes.LimeGreen);
    }
    void AiButton_Click(object sender, RoutedEventArgs e) => (_active.View as SshView)?.ToggleAi();

    void ShowHostStatus_Click(object sender, RoutedEventArgs e)
    {
        SshView.HostStatusEnabled = ShowHostStatus.IsChecked; // 開著的 SSH 分頁會跟著顯示或收起
        SaveSettings();
    }

    void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
        Activate();
    }

    // ── 啟動時重開上次的分頁 ─────────────────────────────

    string _savedTabs = "";   // 設定檔裡上次關閉時的分頁
    string? _tabsToRestore;   // 啟動時要重開的分頁（有開「啟動時重開上次的分頁」才有）
    string? _openTabsAtClose; // 這次關閉時開著的分頁（還沒關閉時沿用上次存的，避免中途存檔把清單清掉）

    void RestoreLastTabs()
    {
        if (_tabsToRestore is not { Length: > 0 } list) return;
        _tabsToRestore = null;
        foreach (var entry in list.Split('\t', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = entry.Split(':');
            if (!Guid.TryParse(f[0], out var id) || _servers.FirstOrDefault(s => s.Id == id) is not { } p) continue; // 已刪除的伺服器略過
            bool files = f.Length > 1 && f[1] == "f";
            if (files && !p.IsSsh) continue;
            _ = ConnectToAsync(p, files, select: false);
        }
    }

    // ── 閒置自動鎖定 ─────────────────────────────────────

    readonly System.Windows.Threading.DispatcherTimer _idleTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    static readonly TimeSpan IdleLockAfter = TimeSpan.FromMinutes(10);

    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize, dwTime; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

    /// <summary>這台電腦多久沒有鍵盤滑鼠輸入（整個系統，不只本程式）。</summary>
    static TimeSpan SystemIdleTime()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.dwTime)) : TimeSpan.Zero;
    }

    /// <summary>離開電腦超過 10 分鐘就鎖定：切回首頁蓋上鎖定畫面，連線在背景繼續，解鎖後回到原本的分頁。</summary>
    void CheckIdle()
    {
        if (!IdleLock.IsChecked || _locked || SystemIdleTime() < IdleLockAfter) return;
        _tabBeforeLock = _active;
        SelectTab(_home);
        Lock();
        LockText.Text = L.T("閒置超過 10 分鐘，已自動鎖定。\n連線仍在背景進行，解鎖後回到原本的分頁。");
        UnlockButton.Focus(); // 鍵盤焦點離開遠端畫面，鎖定時打字不會送到遠端
    }

    Tab? _tabBeforeLock;

    /// <summary>打開時先確認這台電腦能用 Windows Hello（鎖定後要靠它解鎖）。</summary>
    async void IdleLock_Click(object sender, RoutedEventArgs e)
    {
        if (!IdleLock.IsChecked) { SaveSettings(); return; }
        int available;
        try { available = await WindowsHello.CheckAvailabilityAsync(); }
        catch (Exception) { available = -1; }
        if (available != 0)
        {
            IdleLock.IsChecked = false;
            MessageBox.Show(this, HelloResultText(available), "Windows Hello", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SaveSettings();
    }

    void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllLines(SettingsPath,
                ["v2", ClipboardSync.IsChecked == true ? "1" : "0", FollowWindowSize.IsChecked == true ? "1" : "0", SavePlacement(), _sort,
                 string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:0.###},{1:0.###}", _handlePos.X, _handlePos.Y),
                 string.Join("\t", _collapsedGroups), RequireHello.IsChecked ? "1" : "0",
                 RestoreTabs.IsChecked ? "1" : "0", _openTabsAtClose ?? _savedTabs, IdleLock.IsChecked ? "1" : "0",
                 CloseToTray.IsChecked ? "1" : "0", _language, ShowHostStatus.IsChecked ? "1" : "0"]);
        }
        catch (IOException) { }
    }

    /// <summary>視窗位置大小存成「左,上,寬,高,是否最大化」。</summary>
    string SavePlacement()
    {
        var r = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        bool max = WindowState == WindowState.Maximized && !(_fullscreen && !_maximizedBeforeFullscreen);
        var c = System.Globalization.CultureInfo.InvariantCulture;
        return string.Join(",", ((double[])[r.Left, r.Top, r.Width, r.Height]).Select(v => Math.Round(v).ToString(c))) + (max ? ",1" : ",0");
    }

    /// <summary>還原上次的位置大小；位置不在任何螢幕上（例如螢幕拔掉了）就用預設位置。</summary>
    void RestorePlacement(string line)
    {
        var f = line.Split(',');
        var c = System.Globalization.CultureInfo.InvariantCulture;
        if (f.Length != 5 || !f.Take(4).All(x => double.TryParse(x, System.Globalization.NumberStyles.Float, c, out _))) return;
        double[] v = f.Take(4).Select(x => double.Parse(x, c)).ToArray();
        var r = new Rect(v[0], v[1], Math.Max(v[2], 480), Math.Max(v[3], 320)); // 太小的數值當成異常
        // 標題列至少要有一段落在螢幕範圍內，才拖得到
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                              SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var title = new Rect(r.Left + 40, r.Top, Math.Max(r.Width - 180, 1), 32);
        title.Intersect(screen);
        if (title.IsEmpty || title.Width < 100 || title.Height < 20) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        (Left, Top, Width, Height) = (r.Left, r.Top, r.Width, r.Height);
        // 視窗建立並放到該位置後才最大化，才會在原本那個螢幕上最大化（先設定會跑到主螢幕）
        if (f[4] == "1") SourceInitialized += (_, _) => WindowState = WindowState.Maximized;
    }

    // ── 分頁 ─────────────────────────────────────────────

    IEnumerable<ISessionView> Views => _tabs.Where(t => t.View != null).Select(t => t.View!);

    /// <summary>頁籤色條跟著伺服器的顏色標籤（編輯伺服器改了顏色時也呼叫）。</summary>
    static void UpdateTabColor(Tab tab)
    {
        if (tab.ColorStrip == null) return;
        var brush = tab.View?.Profile.ColorBrush;
        tab.ColorStrip.Background = brush;
        tab.ColorStrip.Visibility = brush != null ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <param name="iconOnly">只顯示圖示（首頁），名稱放在提示裡。</param>
    /// <param name="kind">連線分頁的類型圖示與顏色（同首頁磚），右下角小點顯示連線狀態。</param>
    Tab AddTab(string title, FrameworkElement content, bool closable, string? icon = null, bool iconOnly = false,
               (string glyph, string brushKey)? kind = null)
    {
        var titleText = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 180,
                                        TextTrimming = TextTrimming.CharacterEllipsis };
        var row = new DockPanel(); // 圖示在左，名稱用剩下的寬度（分頁縮短時名稱顯示「…」）
        Ellipse? dot = null;
        if (icon != null)
            row.Children.Add(new TextBlock { Text = icon, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                                             FontSize = 14, VerticalAlignment = VerticalAlignment.Center,
                                             Margin = new Thickness(0, 0, iconOnly ? 0 : 8, 0) });
        else
        {
            var badge = new Grid { Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            if (kind is { } k)
                badge.Children.Add(new TextBlock { Text = k.glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                                                   FontSize = 15, Foreground = (Brush)FindResource(k.brushKey),
                                                   Margin = new Thickness(0, 0, 3, 2) });
            dot = kind == null
                ? new Ellipse { Width = 8, Height = 8 }
                : new Ellipse { Width = 7, Height = 7, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
            badge.Children.Add(dot);
            row.Children.Add(badge);
        }
        if (!iconOnly) row.Children.Add(titleText);

        // 標題用透明按鈕，滑鼠、鍵盤與協助工具都能選取分頁；在標題列裡要設 IsHitTestVisibleInChrome 才點得到
        var select = new Button
        {
            Content = row, Style = (Style)FindResource("TitleButton"),
            Padding = new Thickness(iconOnly ? 10 : 12, 0, closable ? 4 : (iconOnly ? 10 : 12), 0),
            ToolTip = title,
        };
        AutomationProperties.SetName(select, L.T("分頁 ") + title);
        // 左欄至少留圖示的寬度：分頁很窄時先蓋掉關閉鈕，免得想切換分頁卻按到關閉
        var headerRow = new Grid { VerticalAlignment = VerticalAlignment.Center };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { MinWidth = closable ? 42 : 0 });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.Children.Add(select);
        // 連線分頁的頁籤上緣有顏色標籤色條（伺服器沒設定顏色時隱藏）
        var headerGrid = new Grid();
        headerGrid.Children.Add(headerRow);
        Border? strip = null;
        if (closable)
        {
            strip = new Border { Height = 3, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 0, 8, 0),
                                 CornerRadius = new CornerRadius(0, 0, 2, 2), IsHitTestVisible = false, Visibility = Visibility.Collapsed };
            headerGrid.Children.Add(strip);
        }
        // 頁籤貼齊標題列底部、上方圓角；作用中的頁籤與下方內容同色，看起來連成一塊
        var header = new Border
        {
            Margin = new Thickness(0, 0, 2, 0),
            CornerRadius = new CornerRadius(8, 8, 0, 0),
            Height = 34,
            Child = headerGrid,
            VerticalAlignment = VerticalAlignment.Bottom,
        };

        var tab = new Tab { Header = header, Title = titleText, Dot = dot, Content = content, View = content as ISessionView,
                            Select = select, ColorStrip = strip };
        UpdateTabColor(tab);
        select.Click += (_, _) => SelectTab(tab);
        if (closable)
        {
            var close = new Button
            {
                Content = "", Style = (Style)FindResource("TitleButton"),
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 9,
                Padding = new Thickness(6, 0, 6, 0), Height = 22, Margin = new Thickness(0, 0, 4, 0), ToolTip = L.T("關閉分頁"),
            };
            close.SetResourceReference(ForegroundProperty, "TextFillColorSecondaryBrush"); // 深色標題列時跟著變
            AutomationProperties.SetName(close, L.T("關閉 ") + title);
            close.Click += (_, _) => UserCloseTab(tab);
            Grid.SetColumn(close, 1);
            headerRow.Children.Add(close);
            EnableTabDrag(tab);
            EnableTabMenu(tab);
            EnableTabPreview(tab);
        }

        _tabs.Add(tab);
        TabStrip.Children.Add(header);
        if (content.Parent == null) ContentHost.Children.Add(content);
        return tab;
    }

    /// <summary>
    /// 拖曳頁籤調整順序（首頁固定在最前面）。拖曳中的頁籤抓著滑鼠，不能把它移出再放回（會失去滑鼠），
    /// 所以改成把旁邊的頁籤一格一格換到另一邊。
    /// </summary>
    void EnableTabDrag(Tab tab)
    {
        Point? start = null;
        bool dragging = false, off = false; // off = 已拖離標題列，放開就移到獨立視窗
        var header = tab.Header;
        void End()
        {
            dragging = off = false;
            ShowDetachHint(false);
            start = null;
            header.Opacity = 1;
        }
        header.PreviewMouseLeftButtonDown += (_, e) => { start = e.GetPosition(TabStrip); dragging = false; };
        header.PreviewMouseMove += (_, e) =>
        {
            if (start is not { } s || e.LeftButton != MouseButtonState.Pressed) { start = null; return; }
            var p = e.GetPosition(TabStrip);
            if (!dragging)
            {
                if (Math.Abs(p.X - s.X) < 8 && Math.Abs(p.Y - s.Y) < 16) return;
                dragging = true;
                if (_active != tab) SelectTab(tab);
                header.CaptureMouse(); // 頁籤上的按鈕失去滑鼠，放開時不會觸發點擊
                header.Opacity = 0.8;
            }
            off = IsOffTitleBar(e.GetPosition(TitleBar));
            ShowDetachHint(off);
            if (off) return;
            // 目標位置：滑鼠左邊有幾個其他頁籤（中線為準；在獨立視窗裡的不算）
            int target = _tabs.Skip(1).Count(t => t != tab && t.Window == null &&
                t.Header.TranslatePoint(new Point(t.Header.ActualWidth / 2, 0), TabStrip).X < p.X);
            int cur = _tabs.IndexOf(tab);
            int Left() => _tabs.Take(cur).Skip(1).Count(t => t.Window == null);
            while (Left() != target)
            {
                int other = Left() > target ? cur - 1 : cur + 1;
                var o = _tabs[other];
                _tabs.RemoveAt(other);
                _tabs.Insert(cur, o);
                TabStrip.Children.Remove(o.Header);
                TabStrip.Children.Insert(cur, o.Header);
                cur = other;
            }
        };
        header.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (dragging)
            {
                e.Handled = true;
                bool detach = off;
                var at = System.Windows.Forms.Cursor.Position;
                header.ReleaseMouseCapture();
                if (detach) Dispatcher.BeginInvoke(() => DetachTab(tab, new Point(at.X, at.Y))); // 等滑鼠事件處理完再搬
            }
            End();
        };
        // 只看頁籤自己失去滑鼠：開始拖曳時裡面的按鈕也會失去滑鼠，那個事件會傳上來，不能當成拖曳結束
        header.LostMouseCapture += (_, e) => { if (dragging && e.OriginalSource == header) End(); };
    }

    /// <summary>
    /// 分頁右鍵選單：重新連線、再開一個分頁（只有 SSH，VNC 與 RDP 一台只開一個）、關閉這個／其他／右邊的分頁。
    /// 選項依當下的分頁決定，所以每次打開前重建。
    /// </summary>
    void EnableTabMenu(Tab tab)
    {
        var menu = new ContextMenu { FontFamily = SystemFonts.MessageFontFamily, FontSize = 14 }; // 字型與圓鈕選單相同
        TextOptions.SetTextFormattingMode(menu, TextFormattingMode.Display);
        UseOpaqueMenuWindow(menu);
        void Item(string glyph, string header, Action click, bool enabled = true, bool check = false)
        {
            var item = new MenuItem
            {
                Header = header, IsEnabled = enabled, IsChecked = check,
                Icon = glyph.Length > 0 ? new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14 } : null,
            };
            item.Click += (_, _) => Dispatcher.BeginInvoke(click); // 等選單關好再動分頁
            menu.Items.Add(item);
        }
        tab.Header.ContextMenu = menu;
        tab.Header.ContextMenuOpening += (_, _) =>
        {
            menu.Items.Clear();
            if (tab.View is not { } view) return;
            Item("\uE72C", L.T("重新連線"), () => { if (ConfirmClose([tab])) ReconnectTab(tab); });
            if (view.Profile.IsSsh)
                Item(view is SftpView ? "\uE756" : "\uE8B7", view is SftpView ? L.T("開啟這台的終端機") : L.T("開啟這台的檔案（SFTP）"), () => OpenCounterpart(tab));
            if (view.Profile.IsSsh)
                Item("\uE710", L.T("再開一個分頁"), () => OpenAnother(tab));
            Item("\uE8A7", L.T("移到獨立視窗"), () => DetachTab(tab));
            if (view is VncView) Item("", L.T("唯讀（只看畫面，不操作）"), () => ToggleViewOnly(view.Profile), check: view.Profile.ViewOnly);
            if (view.Profile.Temporary) Item("\uE74E", L.T("儲存到伺服器清單…"), () => SaveTemporary(view.Profile));
            menu.Items.Add(new Separator());
            var others = _tabs.Where(t => t != _home && t != tab && t.Window == null).ToList();
            var right = _tabs.Skip(_tabs.IndexOf(tab) + 1).Where(t => t.Window == null).ToList();
            Item("\uE711", L.T("關閉分頁"), () => UserCloseTab(tab));
            Item("", L.T("關閉其他分頁"), () => { if (ConfirmClose(others)) CloseTabs(others, tab); }, others.Count > 0);
            Item("", L.T("關閉右邊的分頁"), () => { if (ConfirmClose(right)) CloseTabs(right, tab); }, right.Count > 0);
        };
    }

    /// <summary>同一台 SSH 再開一個分頁（終端機或檔案，和這個分頁相同），放在旁邊；連線中的話沿用密碼。</summary>
    void OpenAnother(Tab tab)
    {
        if (tab.View is { Profile.IsSsh: true } view)
            _ = ConnectToAsync(view.Profile, view is SftpView, knownPass: KnownPass(tab), at: _tabs.IndexOf(tab) + 1);
    }

    /// <summary>這台開著的終端機分頁（優先用連線成功的，可以沿用密碼）。</summary>
    Tab? OpenTerminal(ServerProfile p) => _tabs.Where(t => t.View is SshView { State: not SessionState.Ended } v && v.Profile == p)
        .OrderByDescending(t => t.View!.State == SessionState.Connected).FirstOrDefault();

    /// <summary>磚的選單「再開一個分頁」：這台已經有開著的終端機時才出現（點磚是切過去）。</summary>
    void ServerOpenAnother_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ServerProfile p && OpenTerminal(p) is { } tab) OpenAnother(tab);
    }

    /// <summary>「＋」旁邊的箭頭：同一台再開一個分頁，或連到別台。</summary>
    void NewTabMenuButton_Click(object sender, RoutedEventArgs e)
    {
        var tab = _active;
        if (tab.View is not { Profile.IsSsh: true } view) return;
        var menu = new ContextMenu { PlacementTarget = NewTabMenuButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        UseOpaqueMenuWindow(menu);
        string name = view.Profile.DisplayName;
        var again = new MenuItem { Header = L.F($"再開一個：{name}").Replace("_", "__") };
        again.Click += (_, _) => Dispatcher.BeginInvoke(() => OpenAnother(tab)); // 等選單關好再動分頁
        var other = new MenuItem { Header = L.T("新連線") };
        other.Click += (_, _) => Dispatcher.BeginInvoke(OpenQuickConnect);
        menu.Items.Add(again);
        menu.Items.Add(other);
        menu.IsOpen = true;
    }

    /// <summary>目前連線成功的分頁才沿用密碼；沒連上的可能是密碼打錯，要重新詢問。</summary>
    static string? KnownPass(Tab tab) => tab.View?.State == SessionState.Connected ? tab.Pass : null;

    /// <summary>中斷後在原本的位置重新連線。</summary>
    void ReconnectTab(Tab tab)
    {
        if (tab.View is not { } view || !_tabs.Contains(tab)) return;
        string? pass = KnownPass(tab);
        int index = _tabs.IndexOf(tab);
        CloseTab(tab);
        _ = ConnectToAsync(view.Profile, view is SftpView, knownPass: pass, at: index);
    }

    /// <summary>一次關閉多個分頁；目前的分頁也在裡面時，先切到 keep。</summary>
    void CloseTabs(List<Tab> tabs, Tab keep)
    {
        if (tabs.Contains(_active)) SelectTab(keep);
        RememberClosed(tabs.Where(_tabs.Contains));
        foreach (var t in tabs.Where(_tabs.Contains)) CloseTab(t);
    }

    void SelectTab(Tab tab)
    {
        if (_locked && tab != _home) return; // 鎖定中只能停在首頁（快速鍵、新分頁都不能切過去）
        if (tab.Window is { } win) { win.BringUp(); return; } // 在獨立視窗裡：把那個視窗叫到前面
        if (_active != tab) SavePreview(_active);
        _active = tab;
        TabStrip.Keep = tab.Header; // 分頁放不下時，目前的分頁一定看得到
        TabStrip.InvalidateMeasure();
        Title = tab == _home ? "OmniHost" : tab.Title.Text + " - OmniHost"; // 工作列與 Alt+Tab 看得出現在是哪一台
        foreach (var t in _tabs.Where(t => t.Window == null))
        {
            bool on = t == tab;
            t.Content.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            // 作用中頁籤與下方內容同色：遠端畫面是黑底（SSH 終端機 #0C0C0C），首頁與檔案是視窗底色
            if (!on) t.Header.Background = Brushes.Transparent;
            else if (t.View is SshView ssh) t.Header.Background = new SolidColorBrush(ssh.TerminalColor);
            else if (t.View is VncView or RdpView) t.Header.Background = Brushes.Black;
            else t.Header.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
            t.Title.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }
        // 遠端畫面分頁用深色標題列，跟畫面融為一體；首頁與檔案維持系統主題
        bool dark = tab.View is VncView or RdpView or SshView;
        if (dark) TitleBar.Background = DarkTitleBack;
        else TitleBar.SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseAltBrush");
        var merged = TitleBar.Resources.MergedDictionaries;
        if (dark && merged.Count == 0) merged.Add(DarkTitleBrushes);
        else if (!dark) merged.Clear();
        UpdateTitleAutoHide();
        if (_titleHidden && HandlePopup.IsOpen) PlaceHandle(); // 遠端分頁之間切換：圓鈕移到這台伺服器記住的位置
        UpdateResizeEdge();
        UpdateToolbar();
        tab.View?.FocusScreen();
    }

    internal static readonly Brush DarkTitleBack = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20));

    /// <summary>深色標題列上的文字與滑過底色（蓋過系統主題的同名資源）。</summary>
    internal static readonly ResourceDictionary DarkTitleBrushes = new()
    {
        ["TextFillColorPrimaryBrush"] = new SolidColorBrush(Colors.White),
        ["TextFillColorSecondaryBrush"] = new SolidColorBrush(Color.FromArgb(0xC5, 0xFF, 0xFF, 0xFF)),
        ["SubtleFillColorSecondaryBrush"] = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)),
        ["SubtleFillColorTertiaryBrush"] = new SolidColorBrush(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF)),
    };

    /// <summary>
    /// 使用者要關閉分頁（或重新連線）前確認。會問的情況：一次中斷好幾個連線、
    /// 關掉連線中的 SSH 終端機（裡面還在執行的程式會停掉）、關掉傳輸中的檔案分頁。
    /// </summary>
    bool ConfirmClose(IEnumerable<Tab> tabs)
    {
        var live = tabs.Where(t => t.View?.State == SessionState.Connected).ToList();
        if (live.Count == 0) return true;
        string text;
        if (live.Count > 1)
            text = L.F($"要中斷這 {live.Count} 個連線嗎？") + "\n\n" + string.Join("\n", live.Take(8).Select(t => "・" + t.Title.Text)) + (live.Count > 8 ? "\n…" : "");
        else if (live[0].View is SshView)
            text = L.F($"要中斷「{live[0].Title.Text}」的連線嗎？\n\n終端機裡還在執行的程式會停止。");
        else if (live[0].View is SftpView { Transferring: true })
            text = L.F($"「{live[0].Title.Text}」還在傳輸檔案，要中斷嗎？");
        else return true;
        return ConfirmDialog.Ask(live.Count == 1 && live[0].Window is Window w ? w : this, L.T("中斷連線"), text, L.T("中斷連線")) == MessageBoxResult.Yes;
    }

    /// <summary>使用者按了關閉分頁：需要時先確認。</summary>
    void UserCloseTab(Tab tab) { if (ConfirmClose([tab])) { RememberClosed([tab]); CloseTab(tab); } }

    void CloseTab(Tab tab)
    {
        if (tab == _home) return;
        tab.View?.Close();
        tab.Split?.Close();
        int index = _tabs.IndexOf(tab);
        _tabs.Remove(tab);
        TabStrip.Children.Remove(tab.Header);
        ContentHost.Children.Remove(tab.Content);
        TakeWindow(tab)?.Dismiss();
        if (_active == tab) SelectTab(NextTab(index));
        RefreshServers(); // 更新 tunnel 使用狀態
        UpdateHomeStatus();
        if (_fullscreen) _ = LeaveFullscreenIfEmptyAsync();
    }

    static readonly Brush DotOk = new SolidColorBrush(Color.FromRgb(0x1D, 0x9E, 0x75));

    static Brush StateBrush(ISessionView v) => v.State switch
    {
        SessionState.Connected => DotOk,
        SessionState.Connecting => DotBusy,
        _ => DotError,
    };

    /// <summary>依目前分頁切換標題列右側：首頁顯示狀態；連線分頁顯示精簡細節、中斷、截圖。</summary>
    void UpdateToolbar()
    {
        var v = _active.View;
        IdleStatus.Visibility = v == null || Environment.TickCount64 < _statusShownUntil ? Visibility.Visible : Visibility.Collapsed;
        DisconnectButton.Visibility = v != null ? Visibility.Visible : Visibility.Collapsed;
        ScreenshotButton.Visibility = v is VncView or RdpView && v.State == SessionState.Connected ? Visibility.Visible : Visibility.Collapsed;
        CadButton.Visibility = v != null && IsViewOnly(v.Profile) ? Visibility.Collapsed : ScreenshotButton.Visibility;
        SnippetButton.Visibility = v is SshView { State: SessionState.Connected } ? Visibility.Visible : Visibility.Collapsed;
        BroadcastButton.Visibility = SnippetButton.Visibility;
        AiButton.Visibility = AiSettings.Current.Enabled ? SnippetButton.Visibility : Visibility.Collapsed;
        // SSH 終端機顯示「檔案」、檔案分頁顯示「終端機」
        bool files = v is SftpView;
        PairButton.Visibility = v is SshView or SftpView && v.State == SessionState.Connected ? Visibility.Visible : Visibility.Collapsed;
        PairButton.Content = files ? "\uE756" : "\uE8B7";
        string pairTip = files ? L.T("開啟這台的終端機") : L.T("開啟這台的檔案（SFTP）");
        PairButton.ToolTip = pairTip;
        AutomationProperties.SetName(PairButton, pairTip);
        LogButton.Visibility = v is SshView { State: SessionState.Connected } or SshView { LogPath: not null } ? Visibility.Visible : Visibility.Collapsed;
        UpdateLogButton();
        FullscreenButton.Visibility = v is VncView or RdpView or SshView ? Visibility.Visible : Visibility.Collapsed;
        NewTabMenuButton.Visibility = v is { Profile.IsSsh: true } ? Visibility.Visible : Visibility.Collapsed;
        SplitButton.Visibility = v is SshView { State: SessionState.Connected } || _active.Split != null ? Visibility.Visible : Visibility.Collapsed;
        string splitTip = _active.Split != null ? L.T("關閉右邊窗格") : L.T("分割窗格（右邊再開一個終端機）");
        SplitButton.ToolTip = splitTip;
        AutomationProperties.SetName(SplitButton, splitTip);
        if (v == null) return;
        string action = v.State switch
        {
            SessionState.Connecting => L.T("取消連線"),
            SessionState.Ended => L.T("關閉分頁"),
            _ => L.T("中斷連線並關閉分頁"),
        };
        DisconnectButton.ToolTip = action;
        AutomationProperties.SetName(DisconnectButton, action);
    }

    void UpdateHomeStatus()
    {
        int n = Views.Count(v => v.State == SessionState.Connected);
        SetStatus(n > 0 ? L.F($"已連線 {n} 個") : "", n > 0 ? DotOk : DotIdle, message: false); // 沒有連線時不顯示，免得看起來像程式離線
    }

    void DisconnectButton_Click(object sender, RoutedEventArgs e) => UserCloseTab(_active);

    void PairButton_Click(object sender, RoutedEventArgs e) => OpenCounterpart(_active);

    /// <summary>
    /// SSH 終端機 ↔ 檔案（SFTP）：開同一台的另一種分頁，放在這個分頁旁邊，沿用這個分頁的密碼（不必再輸入）；
    /// 那種分頁已經開著就切過去。
    /// </summary>
    void OpenCounterpart(Tab tab)
    {
        if (tab.View is not { Profile.IsSsh: true } view) return;
        bool files = view is not SftpView;
        if (_tabs.FirstOrDefault(t => t.View?.Profile == view.Profile && (t.View is SftpView) == files && t.View.State != SessionState.Ended) is { } open) SelectTab(open);
        else _ = ConnectToAsync(view.Profile, files, knownPass: KnownPass(tab), at: _tabs.IndexOf(tab) + 1);
    }

    void CadButton_Click(object sender, RoutedEventArgs e) => SendCtrlAltDel();

    void SendCtrlAltDel() => SendCtrlAltDel(_active.View);

    static void SendCtrlAltDel(ISessionView? view)
    {
        if (view is RdpView rdp) rdp.SendCtrlAltDel();
        else if (view is VncView vnc) vnc.SendCtrlAltDel();
    }

    // ── SSH 分割窗格 ─────────────────────────────────────

    /// <summary>分割按鈕：右邊再開一個連到同一台的終端機；再按一次關閉右邊窗格。</summary>
    void SplitButton_Click(object sender, RoutedEventArgs e)
    {
        if (_active.Split != null) CloseSplit(_active);
        else OpenSplit(_active);
    }

    void OpenSplit(Tab tab)
    {
        if (tab.View is not SshView main || tab.Content is not Grid host || tab.Split != null) return;
        var split = new SshView(main.Profile, main.Tunnel)
        {
            VerifyHostKey = (key, label, fp) => CheckFingerprint(key, fp, L.T("SSH 主機金鑰"), label),
            AskPassphrase = () => AskKeyPassphrase(main.Profile),
        };
        split.ProfileChanged += () => ServerStore.Save(_servers);
        split.CloseRequested += () => CloseSplit(tab);
        split.ReconnectRequested += () => { CloseSplit(tab); OpenSplit(tab); };
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        // 中間的分隔線可以拖曳調整左右寬度
        var splitter = new GridSplitter { Width = 5, HorizontalAlignment = HorizontalAlignment.Stretch, Cursor = Cursors.SizeWE,
                                          ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                                          Background = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A)) };
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(split, 2);
        host.Children.Add(splitter);
        host.Children.Add(split);
        tab.Split = split;
        UpdateToolbar();
        _ = split.RunAsync(tab.Pass, _tunnelManager);
    }

    void CloseSplit(Tab tab)
    {
        if (tab.Split is not { } split || tab.Content is not Grid host) return;
        tab.Split = null;
        split.Close();
        foreach (var child in host.Children.OfType<UIElement>().Where(c => c != tab.View).ToList()) host.Children.Remove(child);
        host.ColumnDefinitions.Clear();
        if (_active == tab) { UpdateToolbar(); tab.View?.FocusScreen(); }
    }

    /// <summary>記錄按鈕：開始或停止目前 SSH 分頁的工作階段記錄。</summary>
    void LogButton_Click(object sender, RoutedEventArgs e)
    {
        if (_active.View is not SshView ssh) return;
        if (ssh.LogPath is { } path)
        {
            ssh.StopLog();
            ssh.ShowNotice(L.T("記錄已存到 ") + path, false);
        }
        else if (ssh.StartLog() is { } started) ssh.ShowNotice(L.T("開始記錄終端機輸出：") + started, false);
        else ssh.ShowNotice(L.T("無法建立記錄檔（文件資料夾無法寫入）"), false);
        UpdateToolbar();
    }

    void UpdateLogButton()
    {
        string? path = (_active.View as SshView)?.LogPath;
        string tip = path != null ? L.T("停止記錄（記錄中：") + path + L.T("）") : L.T("開始記錄終端機輸出（存成文字檔）");
        LogButton.ToolTip = tip;
        AutomationProperties.SetName(LogButton, path != null ? L.T("停止記錄") : L.T("開始記錄"));
        if (path != null) LogButton.Foreground = new SolidColorBrush(Color.FromRgb(0xE2, 0x4B, 0x4A));
        else LogButton.ClearValue(ForegroundProperty);
    }

    /// <summary>指令片段選單：點一下送出並執行；最後一項編輯清單。</summary>
    void SnippetButton_Click(object sender, RoutedEventArgs e)
    {
        if (_active.View is not SshView ssh) return;
        var menu = new ContextMenu
        {
            FontFamily = SystemFonts.MessageFontFamily, FontSize = SystemFonts.MessageFontSize,
            PlacementTarget = SnippetButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        var snippets = SnippetStore.Load();
        foreach (var cmd in snippets)
        {
            // 標題用 TextBlock，指令裡的底線才不會被當成快速鍵
            var item = new MenuItem { Header = new TextBlock { Text = cmd, MaxWidth = 420, TextTrimming = TextTrimming.CharacterEllipsis },
                                      ToolTip = cmd };
            AutomationProperties.SetName(item, cmd);
            item.Click += (_, _) =>
            {
                ssh.SendCommand(cmd);
                foreach (var other in BroadcastTargets(ssh)) other.SendInput(cmd + "\r");
            };
            menu.Items.Add(item);
        }
        if (snippets.Count == 0) menu.Items.Add(new MenuItem { Header = L.T("還沒有指令片段"), IsEnabled = false });
        menu.Items.Add(new Separator());
        var edit = new MenuItem { Header = L.T("編輯指令片段…") };
        edit.Click += (_, _) => new SnippetsDialog { Owner = this }.ShowDialog();
        menu.Items.Add(edit);
        menu.IsOpen = true;
    }

    // ── 截圖（VNC、RDP）────────────────────────────────────

    void ScreenshotButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            FontFamily = SystemFonts.MessageFontFamily, FontSize = SystemFonts.MessageFontSize,
            PlacementTarget = ScreenshotButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        var copy = new MenuItem { Header = L.T("複製到剪貼簿") };
        copy.Click += (_, _) => _ = TakeScreenshotAsync(save: false);
        var save = new MenuItem { Header = L.T("存成圖檔…") };
        save.Click += (_, _) => _ = TakeScreenshotAsync(save: true);
        menu.Items.Add(copy);
        menu.Items.Add(save);
        menu.IsOpen = true;
    }

    /// <param name="owner">獨立視窗截圖時的視窗與畫面；省略 = 主視窗目前的分頁。</param>
    async Task TakeScreenshotAsync(bool save, Window? owner = null, ISessionView? view = null)
    {
        owner ??= this;
        view ??= _active.View;
        if (view == null) return;
        // 選單、浮出的標題列、小按鈕都收起來再擷取（RDP 是從螢幕擷取，蓋到就會拍進去）
        TitleBarPopup.IsOpen = false;
        ShowHandle(false);
        await Task.Delay(250);
        var image = view.CaptureScreen();
        if (_titleHidden) ShowHandle(IsActive);
        if (image == null) { MessageBox.Show(owner, L.T("無法擷取遠端畫面。"), L.T("截圖"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        if (!save)
        {
            try { Clipboard.SetImage(image); SetStatus(L.T("已複製遠端畫面到剪貼簿"), DotOk); }
            catch (ExternalException) { MessageBox.Show(owner, L.T("剪貼簿被其他程式占用，請再試一次。"), L.T("截圖"), MessageBoxButton.OK, MessageBoxImage.Warning); }
            return;
        }
        var name = string.Concat(view.Profile.DisplayName.Split(System.IO.Path.GetInvalidFileNameChars()));
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = L.T("儲存截圖"),
            FileName = $"{name} {DateTime.Now:yyyyMMdd-HHmmss}.png",
            Filter = L.T("PNG 圖檔|*.png"),
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        };
        if (dlg.ShowDialog(owner) != true) return;
        try
        {
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
            using var file = File.Create(dlg.FileName);
            encoder.Save(file);
            SetStatus(L.T("已儲存截圖：") + System.IO.Path.GetFileName(dlg.FileName), DotOk);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(owner, L.T("無法儲存截圖：") + ex.Message, L.T("截圖"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ── 同步輸入（同時對多台 SSH 下指令）──────────────────

    bool _broadcast;
    /// <summary>同步輸入只限這幾台伺服器的分頁（打開時有取消勾選的）；null = 全部，之後新開的也加入。記伺服器而不是分頁，重新連線後還是算在內。</summary>
    HashSet<ServerProfile>? _broadcastOnly;

    bool InBroadcast(SshView v) => _broadcastOnly == null || _broadcastOnly.Contains(v.Profile);

    /// <summary>同步輸入打開時，從 source 打的字要轉送到的其他已連線 SSH 終端機分頁（source 自己不在同步的範圍裡就不轉送）。</summary>
    IEnumerable<SshView> BroadcastTargets(SshView source) =>
        !_broadcast || _active.View != source || !InBroadcast(source) ? []
            : Views.OfType<SshView>().Where(v => v != source && v.State == SessionState.Connected && InBroadcast(v));

    void BroadcastButton_Click(object sender, RoutedEventArgs e)
    {
        // 打開前先列出會收到的分頁：一按就會把打的字送到每一台
        if (!_broadcast)
        {
            var tabs = _tabs.Where(t => t.View is SshView { State: SessionState.Connected }).ToList();
            var choices = tabs.Select(t => new ConfirmDialog.Choice(t.Title.Text)).ToList();
            if (ConfirmDialog.Ask(this, L.T("同步輸入"),
                    L.T("打開後，你在下面勾選的任何一個 SSH 分頁打的字、貼上的內容和指令片段，都會同時送到其他勾選的分頁："),
                    L.T("開始同步輸入"), choices: choices, minChoices: 1,
                    after: L.T("全部勾選時，之後新開的 SSH 分頁也會加入。再按一次這顆按鈕就會關閉。")) != MessageBoxResult.Yes)
            {
                _active.View?.FocusScreen();
                return;
            }
            // 同一台伺服器開了好幾個分頁、只取消其中一個時，那一台整台都不算（寧可少送，不要送到取消勾選的分頁）
            _broadcastOnly = choices.All(c => c.On) ? null
                : [.. tabs.Where((_, i) => choices[i].On).Select(t => t.View!.Profile).Except(tabs.Where((_, i) => !choices[i].On).Select(t => t.View!.Profile))];
        }
        _broadcast = !_broadcast;
        ShowBroadcastState();
        _active.View?.FocusScreen();
    }

    /// <summary>按鈕變藍色；每個 SSH 終端機上方一直顯示提示（獨立一塊，不會被其他訊息蓋掉），避免忘了關。</summary>
    void ShowBroadcastState()
    {
        var terminals = Views.OfType<SshView>().Where(v => v.State == SessionState.Connected).ToList();
        if (_broadcast) BroadcastButton.Foreground = new SolidColorBrush(Color.FromRgb(0x37, 0x8A, 0xDD));
        else BroadcastButton.ClearValue(ForegroundProperty);
        string tip = _broadcast ? L.T("同步輸入到所有 SSH 分頁（目前開啟）") : L.T("同步輸入到所有 SSH 分頁（目前關閉）");
        BroadcastButton.ToolTip = tip;
        AutomationProperties.SetName(BroadcastButton, tip);
        int count = terminals.Count(InBroadcast);
        foreach (var v in terminals)
            v.ShowBroadcast(!_broadcast || !InBroadcast(v) ? null
                : _broadcastOnly == null ? L.F($"同步輸入中：打的字會送到全部 {count} 個 SSH 分頁") : L.F($"同步輸入中：打的字會送到選取的 {count} 個 SSH 分頁"));
    }

    // ── 剪貼簿 ───────────────────────────────────────────

    [DllImport("user32.dll")]
    static extern bool AddClipboardFormatListener(IntPtr hwnd);

    const int WM_CLIPBOARDUPDATE = 0x031D;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var source = (HwndSource)PresentationSource.FromVisual(this);
        AddClipboardFormatListener(source.Handle);
        source.AddHook((IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled) =>
        {
            if (msg == WM_CLIPBOARDUPDATE) SendLocalClipboard();
            if (msg == WM_HOTKEY && w == QuickHotkeyId) { OpenQuickConnect(); handled = true; }
            else if (msg == WM_HOTKEY && (w == PrevTabHotkeyId || w == NextTabHotkeyId)) { StepTab(w == NextTabHotkeyId ? 1 : -1); handled = true; }
            else if (msg == WM_HOTKEY && w == FullscreenHotkeyId)
            {
                if (_fullscreen) ExitFullscreen();
                else if (FullscreenButton.Visibility == Visibility.Visible) EnterFullscreen();
                handled = true;
            }
            return IntPtr.Zero;
        });
        // 快速鍵只在本程式是前景視窗時註冊，不影響其他程式
        Activated += (_, _) =>
        {
            RegisterHotKey(source.Handle, QuickHotkeyId, MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, 0x4B /* K */);
            RegisterHotKey(source.Handle, PrevTabHotkeyId, MOD_CONTROL | MOD_ALT, 0x25 /* ← */);
            RegisterHotKey(source.Handle, NextTabHotkeyId, MOD_CONTROL | MOD_ALT, 0x27 /* → */);
            RegisterHotKey(source.Handle, FullscreenHotkeyId, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x0D /* Enter */);
        };
        Deactivated += (_, _) =>
        {
            foreach (int id in new[] { QuickHotkeyId, PrevTabHotkeyId, NextTabHotkeyId, FullscreenHotkeyId }) UnregisterHotKey(source.Handle, id);
        };
    }

    /// <summary>切到上一個或下一個分頁（Ctrl+Alt+←／→；含首頁，不含移到獨立視窗的分頁）。</summary>
    /// <summary>「所有分頁」清單（分頁放不下時才有按鈕）：每個分頁一列，前面是連線狀態，目前的分頁打勾。</summary>
    void TabListButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = TabListButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        UseOpaqueMenuWindow(menu);
        foreach (var tab in _tabs.Where(t => t != _home))
        {
            var item = new MenuItem
            {
                Header = tab.Title.Text.Replace("_", "__"), FontWeight = tab == _active ? FontWeights.SemiBold : FontWeights.Normal,
                Icon = tab.View is { } view ? new Ellipse { Width = 8, Height = 8, Fill = StateBrush(view) } : null,
            };
            item.Click += (_, _) => Dispatcher.BeginInvoke(() => SelectTab(tab));
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    void StepTab(int step)
    {
        var shown = _tabs.Where(t => t.Window == null).ToList();
        if (shown.Count > 1) SelectTab(shown[(shown.IndexOf(_active) + step + shown.Count) % shown.Count]);
    }

    // ── 快速連線（Ctrl+Shift+K） ─────────────────────────
    // 遠端畫面分頁的鍵盤由 RDP、終端機元件直接接收，視窗收不到按鍵，所以用系統快速鍵

    const int WM_HOTKEY = 0x0312, QuickHotkeyId = 0x5148, PrevTabHotkeyId = 0x5149, NextTabHotkeyId = 0x514A, FullscreenHotkeyId = 0x514B;
    const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_NOREPEAT = 0x4000;
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    void OpenQuickConnect()
    {
        if (_locked || QuickPopup.IsOpen) return;
        QuickBox.Text = "";
        FilterQuickList();
        QuickPopup.IsOpen = true;
        QuickBox.Focus();
        Keyboard.Focus(QuickBox);
    }

    /// <summary>剛關掉的分頁（最新的在最後），可以從快速連線面板或 Ctrl+Shift+T 重新開啟。</summary>
    readonly List<(ServerProfile Profile, bool Files)> _closed = [];

    void RememberClosed(IEnumerable<Tab> tabs)
    {
        foreach (var t in tabs.Where(t => t.View != null))
        {
            var entry = (t.View!.Profile, t.View is SftpView);
            _closed.Remove(entry);
            _closed.Add(entry);
        }
        if (_closed.Count > 10) _closed.RemoveRange(0, _closed.Count - 10);
    }

    /// <summary>還能重新開啟的：伺服器還在清單裡（或是沒儲存的直接連線），而且現在沒有開著。最新關的排前面。</summary>
    List<(ServerProfile Profile, bool Files)> Reopenable() =>
        [.. _closed.Where(c => (c.Profile.Temporary || _servers.Contains(c.Profile)) &&
                               !_tabs.Any(t => t.View?.Profile == c.Profile && (t.View is SftpView) == c.Files && t.View.State != SessionState.Ended)).Reverse()];

    void ReopenClosed((ServerProfile Profile, bool Files) entry)
    {
        _closed.Remove(entry);
        _ = ConnectToAsync(entry.Profile, entry.Files);
    }

    /// <summary>
    /// 快速連線面板輸入「帳號@主機」或「帳號@主機:Port」時，可以不儲存直接連線的選項。
    /// Port 是 22、3389、5900 就只給對應的類型，否則三種都列（各用預設 Port 或輸入的 Port）。
    /// </summary>
    internal static List<ServerProfile> DirectTargets(string text)
    {
        var (host, user, portText) = ServerProfile.SplitHost(text);
        if (string.IsNullOrEmpty(user) || host.Length == 0 || host.Any(char.IsWhiteSpace) || user.Any(char.IsWhiteSpace)) return [];
        int port = 0;
        if (portText != null && (!int.TryParse(portText, out port) || port is < 1 or > 65535)) return [];
        ServerKind[] kinds = port switch
        {
            22 => [ServerKind.Ssh], 3389 => [ServerKind.Rdp], >= 5900 and <= 5909 => [ServerKind.Vnc],
            _ => [ServerKind.Ssh, ServerKind.Rdp, ServerKind.Vnc],
        };
        return [.. kinds.Select(k => new ServerProfile { Temporary = true, Kind = k, Host = host, User = user, Port = port > 0 ? port : ServerProfile.DefaultPort(k) })];
    }

    /// <summary>
    /// 快速連線面板的內容，依序：開著的其他分頁（切換）、剛關掉的（重新開啟）、伺服器（最近連線的排前面；開著的 SSH 是再開一個分頁）、
    /// 輸入的是「帳號@主機」時的直接連線。名稱、位址或群組含有搜尋文字的才列。
    /// </summary>
    void FilterQuickList()
    {
        string q = QuickBox.Text.Trim();
        bool Match(params string[] texts) => q.Length == 0 || texts.Any(t => t.Contains(q, StringComparison.CurrentCultureIgnoreCase));
        var list = new List<QuickItem>();
        var switchable = _tabs.Where(t => t != _home && t != _active && t.View != null && Match(t.Title.Text, t.View.Profile.Address, t.View.Profile.Group)).ToList();
        foreach (var t in switchable)
            list.Add(new QuickItem(t.Title.Text, t.View!.Profile.Address, L.T("切換到分頁"), t.View.Profile.ColorBrush, () => SelectTab(t)));
        foreach (var c in Reopenable().Where(c => Match(c.Profile.DisplayName, c.Profile.Address)).Take(3))
            list.Add(new QuickItem(TabTitle(c.Profile, c.Files), c.Profile.Address, L.T("重新開啟"), c.Profile.ColorBrush, () => ReopenClosed(c)));
        // 開著的 SSH 選了就再開一個分頁；VNC、RDP 一台只開一個，已經列在「切換到分頁」的不再列一次
        foreach (var s in _servers.Where(s => Match(s.DisplayName, s.Address, s.Group) && (s.IsSsh || !switchable.Any(t => t.View!.Profile == s)))
                                  .OrderByDescending(s => s.LastConnected ?? DateTime.MinValue))
        {
            var open = s.IsSsh ? OpenTerminal(s) : null;
            bool current = !s.IsSsh && _active.View is { State: not SessionState.Ended } v && v.Profile == s;
            list.Add(new QuickItem(s.DisplayName, s.Address, open != null ? L.T("再開一個分頁") : current ? L.T("目前的分頁") : s.KindText, s.ColorBrush,
                                   () => { if (open != null && _tabs.Contains(open)) OpenAnother(open); else ConnectServer(s); }));
        }
        foreach (var d in DirectTargets(q))
            list.Add(new QuickItem(L.F($"直接連線到 {d.Address}"), L.T("不儲存到伺服器清單"), d.KindText, null, () => _ = ConnectToAsync(d)));
        QuickList.ItemsSource = list;
        QuickList.SelectedIndex = list.Count > 0 ? 0 : -1;
        QuickList.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        QuickEmpty.Visibility = list.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void QuickBox_TextChanged(object sender, TextChangedEventArgs e) => FilterQuickList();

    void QuickBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        int n = QuickList.Items.Count;
        switch (e.Key)
        {
            case Key.Down when n > 0: QuickList.SelectedIndex = (QuickList.SelectedIndex + 1) % n; QuickList.ScrollIntoView(QuickList.SelectedItem); break;
            case Key.Up when n > 0: QuickList.SelectedIndex = (QuickList.SelectedIndex - 1 + n) % n; QuickList.ScrollIntoView(QuickList.SelectedItem); break;
            case Key.Enter: QuickConnectSelected(); break;
            case Key.Escape: QuickPopup.IsOpen = false; break;
            default: return;
        }
        e.Handled = true;
    }

    void QuickList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => QuickConnectSelected();

    void QuickConnectSelected()
    {
        if (QuickList.SelectedItem is not QuickItem item) return;
        QuickPopup.IsOpen = false;
        item.Run();
    }

    /// <summary>關閉後把鍵盤焦點還給目前的分頁。</summary>
    void QuickPopup_Closed(object? sender, EventArgs e) => _active.View?.FocusScreen();

    /// <summary>本機複製的文字送到所有已連線的分頁，切換分頁後也能直接貼上。</summary>
    void SendLocalClipboard()
    {
        if (ClipboardSync.IsChecked != true) return;
        string? text = null;
        try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); }
        catch (ExternalException) { } // 剪貼簿被其他程式鎖住時略過
        if (text == null || text == _lastRemoteClipboard) return;
        foreach (var v in Views.OfType<VncView>()) v.SendClipboard(text); // RDP 由元件自己處理剪貼簿
    }

    void SetLocalClipboard(string text)
    {
        if (ClipboardSync.IsChecked != true) return;
        _lastRemoteClipboard = text;
        try { Clipboard.SetText(text); }
        catch (ExternalException) { }
    }

    // ── 連線 ─────────────────────────────────────────────

    /// <summary>
    /// 在新分頁連線到一台伺服器。沒有記住密碼時先詢問。
    /// VNC、RDP 一台只開一個分頁，已開著就切過去；SSH 終端機與檔案分頁可以開多個（有中斷的分頁先重用）。
    /// files = true 時開 SFTP 檔案分頁（SSH 伺服器）。retry：重問密碼時顯示在密碼視窗最上面的說明。
    /// knownPass、attempt：自動重連用（沿用上次的密碼、第幾次重試）。
    /// </summary>
    /// <param name="at">新分頁放在第幾個位置（-1 = 最後）；select = false 時不切換過去。自動重連用。</param>
    /// <param name="window">重新連線時沿用的獨立視窗；沒有開成新分頁就關掉它。</param>
    async Task ConnectToAsync(ServerProfile profile, bool files = false, string? retry = null,
                              string? knownPass = null, int attempt = 0, int at = -1, bool select = true,
                              System.Runtime.CompilerServices.StrongBox<string?>? usedPass = null, DetachedWindow? window = null)
    {
        profile.Booting = false; // 自己按了連線，就不用等開機後自動連線
        var same = _tabs.Where(t => t.View?.Profile == profile && (t.View is SftpView) == files).ToList();
        var ended = same.FirstOrDefault(t => t.View!.State == SessionState.Ended);
        if (!profile.IsSsh && same.FirstOrDefault(t => t.View!.State != SessionState.Ended) is { } open) { window?.Dismiss(); SelectTab(open); return; }
        if (ended != null) // 已結束的舊分頁換成新的，放在原本的位置
        {
            if (at < 0) at = _tabs.IndexOf(ended);
            window ??= TakeWindow(ended);
            CloseTab(ended);
        }

        TunnelProfile? tunnel = null;
        if (profile.TunnelId is { } tid && (tunnel = _tunnels.FirstOrDefault(t => t.Id == tid)) == null)
        {
            SetStatus(L.F($"找不到「{profile.DisplayName}」設定的跳板主機，請編輯伺服器重新選擇"), DotError);
            window?.Dismiss();
            return;
        }

        string keyHost = profile.KeyHost;
        int port = profile.Port;
        string? pass = knownPass ?? (profile.RememberPassword ? CredentialStore.Load(keyHost, port) : null);
        if (pass == null && !profile.UsesKeyFile) // SSH 用金鑰檔登入時不需要密碼
        {
            var dlg = new PasswordDialog((retry != null ? retry + "\n" : "") + L.F($"連線到「{profile.DisplayName}」（{profile.Address}）"),
                                         profile.RememberPassword, showRemember: !profile.Temporary) { Owner = this };
            if (dlg.ShowDialog() != true) { window?.Dismiss(); return; }
            pass = dlg.Password;
            if (!profile.Temporary && profile.RememberPassword != dlg.Remember)
            {
                profile.RememberPassword = dlg.Remember;
                ServerStore.Save(_servers);
            }
        }

        if (usedPass != null) usedPass.Value = pass;

        // 依伺服器類型開出 VNC、RDP 或 SSH 分頁
        ISessionView view;
        Func<Task> run;
        if (profile.Kind == ServerKind.Rdp)
        {
            var rdp = new RdpView(profile, tunnel) { FollowWindowSize = () => FollowWindowSize.IsChecked == true };
            view = rdp;
            run = () => rdp.RunAsync(pass!, _tunnelManager);
        }
        else if (files)
        {
            var sftp = new SftpView(profile, tunnel)
            {
                VerifyHostKey = (key, label, fp) => CheckFingerprint(key, fp, L.T("SSH 主機金鑰"), label),
                AskPassphrase = () => AskKeyPassphrase(profile),
            };
            view = sftp;
            run = () => sftp.RunAsync(pass, _tunnelManager);
        }
        else if (profile.Kind == ServerKind.Ssh)
        {
            var ssh = new SshView(profile, tunnel)
            {
                VerifyHostKey = (key, label, fp) => CheckFingerprint(key, fp, L.T("SSH 主機金鑰"), label),
                AskPassphrase = () => AskKeyPassphrase(profile),
            };
            view = ssh;
            run = () => ssh.RunAsync(pass, _tunnelManager);
        }
        else
        {
            var vnc = new VncView(profile, tunnel) { FollowWindowSize = () => FollowWindowSize.IsChecked == true };
            vnc.RemoteClipboard += SetLocalClipboard;
            view = vnc;
            run = () => vnc.RunAsync(pass!, _tunnelManager, fp => CheckFingerprint($"{keyHost}:{port}", fp,
                label: tunnel == null ? (profile.Name.Length > 0 ? L.F($"「{profile.Name}」（{profile.Host}:{port}）") : $"{profile.Host}:{port}") : L.F($"{profile.DisplayName}（{profile.Host}:{port}，經由 {tunnel.DisplayName}）")));
        }
        // 同一台開多個分頁時編號：SSH 77、SSH 77 (2)…
        var used = _tabs.Where(t => t.View?.Profile == profile && (t.View is SftpView) == files).Select(t => t.Number).ToHashSet();
        int number = Enumerable.Range(1, used.Count + 1).First(i => !used.Contains(i));
        // SSH 終端機外面包一層 Grid，之後可以在右邊加分割窗格（不必搬動終端機本身）
        FrameworkElement content = view is SshView ? new Grid { Children = { (UIElement)view } } : (FrameworkElement)view;
        var tab = AddTab(TabTitle(profile, files, number), content, closable: true, kind: TabKind(profile, files));
        tab.View = view;
        UpdateTabColor(tab);
        tab.Pass = pass;
        tab.Number = number;
        view.Changed += () =>
        {
            tab.Dot!.Fill = StateBrush(view);
            tab.Window?.Refresh(tab.Title.Text, StateBrush(view));
            if (_active == tab) UpdateToolbar();
            if (view.State != SessionState.Connecting) { RefreshServers(); UpdateHomeStatus(); }
        };
        bool loggedIn = false;
        view.LoggedIn += () =>
        {
            loggedIn = true;
            // 登入成功才儲存密碼，避免存到打錯的密碼
            if (profile.RememberPassword && pass != null) CredentialStore.Save(keyHost, port, profile.User, pass);
            profile.LastConnected = DateTime.Now;
            ServerStore.Save(_servers);
            if (tunnel != null) TunnelStore.Save(_tunnels); // 可能更新了 tunnel 的「記住密碼」
            if (profile.MacAddress.Length == 0 && profile.TunnelId == null && !profile.CanStartVm) _ = LearnMacAsync(profile);
        };
        view.CloseRequested += () => CloseTab(tab);
        if (view is SshView sshView)
        {
            sshView.ProfileChanged += () => ServerStore.Save(_servers); // 終端機裡調整了字型大小
            sshView.Typed += data => { foreach (var other in BroadcastTargets(sshView)) other.SendInput(data); };
            sshView.LoggedIn += () => { if (_broadcast) ShowBroadcastState(); };
            sshView.OtherTargets = () => BroadcastTargets(sshView).Count();
        }
        view.ReconnectRequested += () =>
        {
            int index = _tabs.IndexOf(tab);
            var win = TakeWindow(tab);
            CloseTab(tab);
            _ = ConnectToAsync(profile, files, at: index, window: win); // 新分頁放回原位
        };
        tab.Dot!.Fill = StateBrush(view);
        if (at >= 0 && at < _tabs.Count - 1) // 放回原本的位置
        {
            _tabs.Remove(tab);
            _tabs.Insert(at, tab);
            TabStrip.Children.Remove(tab.Header);
            TabStrip.Children.Insert(at, tab.Header);
        }
        if (window != null)
        {
            PutInWindow(tab, window);
            if (attempt == 0 && !_locked) window.BringUp(); // 自動重連時不搶走前景
        }
        else if (select) SelectTab(tab);
        else tab.Content.Visibility = Visibility.Collapsed; // 在背景連線，不搶走目前的分頁
        RefreshServers(); // 磚顯示「連線中」

        await run();

        // 帳號或密碼錯誤：刪掉存著的（錯誤）密碼，用 OmniHost 的視窗重問；登入成功才會再記住。
        // 不這樣做的話，記住的密碼失效後每次重新連線都拿同一組舊密碼去試，永遠不會再問。（金鑰檔登入沒有密碼可問）
        bool logonFailed = view is RdpView { LogonFailed: true } ||
                           (!profile.UsesKeyFile && view is SshView { LogonFailed: true } or SftpView { LogonFailed: true } or VncView { LogonFailed: true });
        if (logonFailed && _tabs.Contains(tab))
        {
            if (!profile.Temporary) CredentialStore.Delete(keyHost, port);
            await ConnectToAsync(profile, files, L.T("帳號或密碼錯誤，請重新輸入密碼（帳號不對請按取消，再編輯伺服器）。"));
        }
        // VNC、RDP、SSH 終端機登入過後意外中斷（或自動重連中又失敗）：自動重新連線
        // （RDP 元件自己會先試著重連短暫的斷線，放棄後才會走到這裡）
        else if (view is VncView or RdpView or SshView && view.EndedWithError && (loggedIn || attempt > 0) && _tabs.Contains(tab))
            _ = AutoReconnectAsync(tab, view, profile, files, pass, loggedIn ? 1 : attempt + 1);
    }

    static readonly int[] RetryDelays = [3, 5, 10, 20, 30]; // 秒；最多重試 5 次

    /// <summary>在結束畫面倒數後重新連線；使用者關掉分頁或自己按了「重新連線」就停止。</summary>
    async Task AutoReconnectAsync(Tab tab, ISessionView view, ServerProfile profile, bool files, string? pass, int attempt)
    {
        if (attempt > RetryDelays.Length)
        {
            view.ShowRetry(L.T("自動重新連線失敗，請按「重新連線」再試"));
            return;
        }
        for (int s = RetryDelays[attempt - 1]; s > 0; s--)
        {
            if (!_tabs.Contains(tab)) return;
            view.ShowRetry(L.F($"{s} 秒後自動重新連線（第 {attempt} 次，共 {RetryDelays.Length} 次）"));
            await Task.Delay(1000);
        }
        if (!_tabs.Contains(tab)) return;
        // SSH 終端機要看得到才建得起來（WebView2 隱藏時量不出終端機大小），但也不能為了重連把使用者從別的分頁拉過來
        // （打到一半的字會送錯台）：在背景時先等著，切到這個分頁才重新連線
        if (view is SshView && _active != tab && tab.Window == null)
        {
            view.ShowRetry(L.T("切到這個分頁時會自動重新連線"));
            while (_tabs.Contains(tab) && _active != tab && tab.Window == null) await Task.Delay(300);
            if (!_tabs.Contains(tab)) return;
        }
        // 新分頁放回原位；原本不在這個分頁就不切換過去
        int index = _tabs.IndexOf(tab);
        bool select = _active == tab || view is SshView;
        var win = TakeWindow(tab);
        CloseTab(tab);
        await ConnectToAsync(profile, files, knownPass: pass, attempt: attempt, at: index, select: select, window: win);
    }

    // 首頁的狀態點：灰 = 未連線、琥珀 = 連線中、紅 = 錯誤、綠 = 有連線
    static readonly Brush DotIdle = Brushes.Gray;
    static readonly Brush DotBusy = new SolidColorBrush(Color.FromRgb(0xEF, 0x9F, 0x27));
    static readonly Brush DotError = new SolidColorBrush(Color.FromRgb(0xE2, 0x4B, 0x4A));

    long _statusShownUntil;

    /// <summary>
    /// 標題列的狀態文字。平常只在首頁顯示；message 是要讓使用者看到的結果或錯誤（例如「已複製畫面」），
    /// 在連線分頁也暫時顯示幾秒，否則按了看不出有沒有成功。
    /// </summary>
    void SetStatus(string text, Brush dot, bool message = true)
    {
        StatusText.Text = text;
        StatusDot.Fill = dot;
        StatusDot.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!message || text.Length == 0) return;
        _statusShownUntil = Environment.TickCount64 + 6000;
        IdleStatus.Visibility = Visibility.Visible;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(6100);
            if (Environment.TickCount64 >= _statusShownUntil && _active.View != null) IdleStatus.Visibility = Visibility.Collapsed;
        });
    }

    void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = SettingsButton.ContextMenu;
        menu.PlacementTarget = SettingsButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    // ── 伺服器與 tunnel 清單 ─────────────────────────────

    void RefreshServers()
    {
        foreach (var s in _servers)
            s.ViaText = s.KindText + " · " + (s.TunnelId is { } id
                ? L.T("經由：") + (_tunnels.FirstOrDefault(t => t.Id == id)?.DisplayName ?? L.T("（已刪除的跳板主機）"))
                : L.T("直接連線"));
        foreach (var s in _servers) SetTileStatus(s);
        foreach (var t in _tunnels)
        {
            int users = _tunnelManager.UsersOf(t.Id);
            t.StatusText = (t.UseKeyFile ? L.T("金鑰檔驗證") : L.T("密碼驗證")) + (users > 0 ? L.F($"　● 使用中（{users}）") : "");
        }
        foreach (var s in _servers) s.Notify();
        foreach (var t in _tunnels) t.Notify();
        // 搜尋時只列符合的伺服器，不顯示「新增伺服器」磚
        string q = SearchBox.Text.Trim();
        var sorted = SortedServers();
        var shown = q.Length == 0 ? GroupedCards(sorted)
            : sorted.Where(s => s.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
                               || s.Address.Contains(q, StringComparison.OrdinalIgnoreCase)
                               || s.KindText.Contains(q, StringComparison.OrdinalIgnoreCase)
                               || s.Group.Contains(q, StringComparison.OrdinalIgnoreCase)
                               || s.Note.Contains(q, StringComparison.OrdinalIgnoreCase)).Cast<object>().ToList();
        Sync(_serverCards, shown);
        Sync(_tunnelCards, _tunnels.Cast<object>().Append(AddTunnelItem.Instance).ToList());
        NoMatch.Visibility = q.Length > 0 && shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyHome.Visibility = _servers.Count == 0 && q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        int online = _servers.Count(s => s.Online == true);
        // 搜尋中：寫出按 Enter 會連到哪一台（第一台符合的），免得連錯
        ServerSummary.Text = _servers.Count == 0 ? ""
            : q.Length > 0 ? (shown.FirstOrDefault() is ServerProfile first ? L.F($"符合 {shown.Count} 台 · 按 Enter 連線「{first.DisplayName}」") : "")
            : L.F($"{_servers.Count} 台") + (_servers.Any(s => s.Online != null) ? L.F($" · {online} 台線上") : "");
        // 沒有跳板主機時整區縮成一行「新增跳板主機」；搜尋中不顯示（不然看起來像搜尋結果）
        TunnelSection.Visibility = _tunnels.Count > 0 && q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        TunnelAddLink.Visibility = _tunnels.Count > 0 || q.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // ── 匯出／匯入伺服器清單 ─────────────────────────────

    /// <summary>匯出檔的內容：伺服器與 SSH tunnel 設定（密碼存在認證管理員，不會匯出）。</summary>
    sealed class ExportFile
    {
        public int Version { get; set; } = 1;
        public List<ServerProfile> Servers { get; set; } = [];
        public List<TunnelProfile> Tunnels { get; set; } = [];
    }

    static readonly System.Text.Json.JsonSerializerOptions ExportOptions = new() { WriteIndented = true };
    /// <summary>匯入時不接受把文字欄位寫成 null 的檔案（當成格式錯誤）；程式裡這些欄位一律不是 null。</summary>
    static readonly System.Text.Json.JsonSerializerOptions ImportOptions = new() { RespectNullableAnnotations = true };

    void ExportServers_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = L.T("匯出伺服器清單"), Filter = L.T("OmniHost 伺服器清單 (*.json)|*.json"),
            FileName = L.F($"OmniHost 伺服器清單 {DateTime.Now:yyyyMMdd}.json"),
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, System.Text.Json.JsonSerializer.Serialize(
                new ExportFile { Servers = _servers, Tunnels = _tunnels }, ExportOptions));
            SetStatus(L.F($"已匯出 {_servers.Count} 台伺服器、{_tunnels.Count} 台跳板主機（不含密碼）"), DotOk);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, L.T("匯出失敗"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>匯入：加入清單裡還沒有的伺服器與 tunnel（類型、主機、Port、帳號、經由都相同的伺服器視為已存在）。</summary>
    void ImportServers_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.T("匯入伺服器清單"),
            Filter = L.T("伺服器清單或遠端桌面檔 (*.json;*.rdp)|*.json;*.rdp|OmniHost 伺服器清單 (*.json)|*.json|遠端桌面連線 (*.rdp)|*.rdp"),
            Multiselect = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        if (dlg.FileNames.Any(f => f.EndsWith(".rdp", StringComparison.OrdinalIgnoreCase)))
        {
            ImportRdpFiles(dlg.FileNames);
            return;
        }
        if (dlg.FileNames.Length > 1)
        {
            MessageBox.Show(this, L.T("伺服器清單（.json）一次只能匯入一個檔案。"), L.T("匯入"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ImportJsonFile(dlg.FileName);
    }

    void ImportJsonFile(string path)
    {
        ExportFile? file;
        try
        {
            file = System.Text.Json.JsonSerializer.Deserialize<ExportFile>(File.ReadAllText(path), ImportOptions);
            file?.Servers.RemoveAll(s => s is null); // 清單裡的 null 不算一台
            file?.Tunnels.RemoveAll(t => t is null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            MessageBox.Show(this, L.T("無法讀取這個檔案：") + ex.Message, L.T("匯入失敗"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (file == null || (file.Servers.Count == 0 && file.Tunnels.Count == 0))
        {
            MessageBox.Show(this, L.T("這個檔案裡沒有伺服器。"), L.T("匯入"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        bool Exists(ServerProfile s) =>
            _servers.Any(x => x.Kind == s.Kind && x.Port == s.Port && x.TunnelId == s.TunnelId &&
                              string.Equals(x.Host, s.Host, StringComparison.OrdinalIgnoreCase) &&
                              string.Equals(x.User, s.User, StringComparison.OrdinalIgnoreCase));
        if (!ConfirmImport(file.Servers.Where(s => !Exists(s)).ToList(), file.Tunnels.Where(t => !_tunnels.Any(x => x.Id == t.Id)).ToList(),
                           L.T("匯入伺服器清單"))) return;
        int addedT = 0, addedS = 0, skipped = 0;
        foreach (var t in file.Tunnels)
        {
            if (_tunnels.Any(x => x.Id == t.Id)) { skipped++; continue; }
            _tunnels.Add(t);
            addedT++;
        }
        foreach (var s in file.Servers)
        {
            if (Exists(s)) { skipped++; continue; }
            if (s.TunnelId is { } tid && !_tunnels.Any(x => x.Id == tid)) s.TunnelId = null; // 找不到 tunnel 就改直接連線
            _servers.Add(s);
            addedS++;
        }
        ServerStore.Save(_servers);
        TunnelStore.Save(_tunnels);
        RefreshServers();
        _ = CheckOnlineAsync();
        MessageBox.Show(this, L.F($"已加入 {addedS} 台伺服器、{addedT} 台跳板主機") + (skipped > 0 ? L.F($"，略過 {skipped} 項已存在的。") : L.T("。")) +
                              L.T("\n\n密碼不會匯出，第一次連線時需要再輸入。"),
                        L.T("匯入伺服器清單"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// 要匯入的伺服器若帶有連線時會自動生效的設定（見 ImportReview），先列出來請使用者決定：
    /// 是 = 照原樣匯入、否 = 匯入但清除這些設定、取消 = 不匯入（回傳 false）。
    /// 項目多的時候分成幾個視窗問，每個回答只管那個視窗列出來的項目（沒列出來的不會被「是」一起放行）。
    /// tunnels 是這次會一起加入的 SSH tunnel。
    /// </summary>
    bool ConfirmImport(List<ServerProfile> incoming, List<TunnelProfile> tunnels, string title)
    {
        foreach (var s in incoming) ImportReview.Normalize(s);
        var entries = ImportReview.Find(incoming, tunnels);
        var clear = new List<ImportReview.Entry>();
        int pages = (entries.Count + ImportReview.PageSize - 1) / ImportReview.PageSize;
        for (int page = 0; page < pages; page++)
        {
            var shown = entries.Skip(page * ImportReview.PageSize).Take(ImportReview.PageSize).ToList();
            var answer = ConfirmDialog.Ask(this, pages > 1 ? title + L.F($"（第 {page + 1}／{pages} 頁）") : title, ImportReview.Describe(shown, entries.Count),
                                           L.T("照原樣匯入"), L.T("清除這些設定後匯入"), L.T("不匯入"));
            if (answer is not (MessageBoxResult.Yes or MessageBoxResult.No)) return false;
            if (answer == MessageBoxResult.No) clear.AddRange(shown);
        }
        foreach (var entry in clear) entry.Clear();
        return true;
    }

    void ImportOpenSsh_Click(object sender, RoutedEventArgs e)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path = System.IO.Path.Combine(home, ".ssh", "config");
        if (!File.Exists(path))
        {
            MessageBox.Show(this, L.T("找不到 OpenSSH 的設定檔：") + "\n" + path, L.T("從 OpenSSH 設定檔匯入"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        List<ServerProfile> found;
        try { found = SshImport.FromOpenSsh(File.ReadAllText(path), home); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, L.F($"讀不到設定檔：{ex.Message}"), L.T("從 OpenSSH 設定檔匯入"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ImportSshServers(found, L.T("從 OpenSSH 設定檔匯入"), L.T("設定檔裡沒有寫明名稱的 Host。"),
                         L.T("只匯入主機、Port、帳號與金鑰檔；ProxyJump、轉送等其他設定沒有匯入。"));
    }

    void ImportPutty_Click(object sender, RoutedEventArgs e)
    {
        var (found, noUser) = SshImport.FromPutty();
        ImportSshServers(found, L.T("從 PuTTY 匯入"), L.T("這台電腦的 PuTTY 沒有儲存 SSH 工作階段。"),
                         L.T("只匯入主機、Port 與帳號；PuTTY 格式（.ppk）的金鑰檔沒有匯入，這些伺服器會用密碼登入。") +
                         (noUser > 0 ? "\n" + L.F($"另外有 {noUser} 個工作階段沒有設定帳號，沒有匯入。") : ""));
    }

    /// <summary>把從別的 SSH 用戶端讀到的伺服器加入清單：同主機、Port、帳號的 SSH 伺服器已存在就略過；加入前列出名稱讓使用者確認。</summary>
    void ImportSshServers(List<ServerProfile> found, string title, string none, string note)
    {
        var loaded = new List<ServerProfile>();
        foreach (var s in found)
            if (!_servers.Concat(loaded).Any(x => x.Kind == ServerKind.Ssh && x.Port == s.Port && x.TunnelId == null &&
                                                  string.Equals(x.Host, s.Host, StringComparison.OrdinalIgnoreCase) &&
                                                  string.Equals(x.User, s.User, StringComparison.OrdinalIgnoreCase))) loaded.Add(s);
        int skipped = found.Count - loaded.Count;
        if (loaded.Count == 0)
        {
            MessageBox.Show(this, found.Count == 0 ? none : L.F($"找到的 {found.Count} 台都已經在清單裡了。"), title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string names = string.Join("\n", loaded.Take(15).Select(s => "・" + s.DisplayName + (s.Name.Length > 0 ? "　" + s.Address : ""))) + (loaded.Count > 15 ? "\n…" : "");
        if (ConfirmDialog.Ask(this, title, L.F($"找到 {loaded.Count} 台可以加入的 SSH 伺服器：") + "\n\n" + names +
                              (skipped > 0 ? "\n\n" + L.F($"另外 {skipped} 台已經在清單裡，會略過。") : ""),
                              L.T("加入清單"), after: note, defaultYes: true) != MessageBoxResult.Yes) return;
        if (!ConfirmImport(loaded, [], title)) return;
        _servers.AddRange(loaded);
        ServerStore.Save(_servers);
        RefreshServers();
        _ = CheckOnlineAsync();
        SetStatus(L.F($"已加入 {loaded.Count} 台 SSH 伺服器"), DotOk);
    }

    /// <summary>匯入 Windows 遠端桌面的 .rdp 檔（可一次選多個）；同主機、Port、帳號的 RDP 伺服器已存在就略過。</summary>
    void ImportRdpFiles(string[] files)
    {
        int added = 0, skipped = 0, failed = 0;
        var loaded = new List<ServerProfile>();
        foreach (var f in files.Where(f => f.EndsWith(".rdp", StringComparison.OrdinalIgnoreCase)))
        {
            if (RdpFileImport.Load(f) is not { } s) { failed++; continue; }
            if (_servers.Concat(loaded).Any(x => x.Kind == ServerKind.Rdp && x.Port == s.Port && x.TunnelId == null &&
                                  string.Equals(x.Host, s.Host, StringComparison.OrdinalIgnoreCase) &&
                                  string.Equals(x.User, s.User, StringComparison.OrdinalIgnoreCase))) { skipped++; continue; }
            loaded.Add(s);
        }
        if (!ConfirmImport(loaded, [], L.T("匯入遠端桌面檔"))) return;
        _servers.AddRange(loaded);
        added = loaded.Count;
        if (added > 0)
        {
            ServerStore.Save(_servers);
            RefreshServers();
            _ = CheckOnlineAsync();
        }
        MessageBox.Show(this, L.F($"已加入 {added} 台遠端桌面伺服器") + (skipped > 0 ? L.F($"，略過 {skipped} 台已存在的") : "") +
                              (failed > 0 ? L.F($"，{failed} 個檔案讀不到主機") : "") + L.T("。\n\n密碼不會從 .rdp 檔匯入，第一次連線時需要再輸入。"),
                        L.T("匯入遠端桌面檔"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ── 磚的排序 ─────────────────────────────────────────

    /// <summary>磚的排列：custom = servers.json 的順序（可拖曳磚調整）、name = 名稱、recent = 最近連線。</summary>
    string _sort = "custom";

    void SetSort(string mode)
    {
        _sort = mode is "name" or "recent" ? mode : "custom";
        SortText.Text = _sort switch { "name" => L.T("名稱"), "recent" => L.T("最近連線"), _ => L.T("自訂順序") };
        SortCustom.IsChecked = _sort == "custom";
        SortName.IsChecked = _sort == "name";
        SortRecent.IsChecked = _sort == "recent";
        RefreshServers();
    }

    void SortButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = SortButton.ContextMenu;
        menu.PlacementTarget = SortButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    void SortMode_Click(object sender, RoutedEventArgs e) => SetSort((string)((MenuItem)sender).Tag);

    List<ServerProfile> SortedServers() => _sort switch
    {
        "name" => _servers.OrderBy(s => s.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList(),
        "recent" => _servers.OrderByDescending(s => s.LastConnected ?? DateTime.MinValue).ToList(),
        _ => _servers,
    };

    // ── 磚的群組 ─────────────────────────────────────────

    readonly HashSet<string> _collapsedGroups = [];
    readonly Dictionary<string, GroupHeader> _groupHeaders = [];

    /// <summary>沒有群組的伺服器與「新增伺服器」在最上面，下面依名稱列出各群組（收合的群組只顯示標題）。</summary>
    List<object> GroupedCards(List<ServerProfile> sorted)
    {
        var cards = sorted.Where(s => s.Group.Length == 0).Cast<object>().Append(AddServerItem.Instance).ToList();
        foreach (var g in Groups(sorted))
        {
            if (!_groupHeaders.TryGetValue(g.Key, out var h)) _groupHeaders[g.Key] = h = new GroupHeader(g.Key);
            h.Collapsed = _collapsedGroups.Contains(g.Key);
            int online = g.Count(s => s.Online == true);
            h.CountText = L.F($"{g.Count()} 台") + (g.Any(s => s.Online != null) ? L.F($" · {online} 台線上") : "");
            h.Notify();
            cards.Add(h);
            if (!h.Collapsed) cards.AddRange(g);
        }
        return cards;
    }

    static IEnumerable<IGrouping<string, ServerProfile>> Groups(IEnumerable<ServerProfile> servers) =>
        servers.Where(s => s.Group.Length > 0).GroupBy(s => s.Group).OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase);

    /// <summary>畫面上的順序（含收合群組裡的磚）：未分組的在前，再依群組。</summary>
    List<ServerProfile> GroupedOrder() =>
        SortedServers().Where(s => s.Group.Length == 0).Concat(Groups(SortedServers()).SelectMany(g => g)).ToList();

    void GroupHeader_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not GroupHeader h) return;
        if (!_collapsedGroups.Remove(h.Name)) _collapsedGroups.Add(h.Name);
        RefreshServers();
    }

    /// <summary>群組右鍵「全部連線」：依畫面順序連線整組；已有連線中分頁的跳過（SSH 也不重複開）。</summary>
    void GroupConnectAll_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not GroupHeader h) return;
        foreach (var p in GroupedOrder().Where(s => s.Group == h.Name).ToList())
            if (!_tabs.Any(t => t.View?.Profile == p && t.View is not SftpView && t.View.State != SessionState.Ended))
                ConnectServer(p);
    }

    Point? _tileDown;

    void Tile_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => _tileDown = e.GetPosition(ServerList);

    /// <summary>按住磚拖曳超過一點距離就開始拖曳（搜尋中不能排序）。</summary>
    void Tile_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_tileDown is not { } d || e.LeftButton != MouseButtonState.Pressed ||
            sender is not FrameworkElement { DataContext: ServerProfile p } tile) return;
        var pos = e.GetPosition(ServerList);
        if (Math.Abs(pos.X - d.X) < 10 && Math.Abs(pos.Y - d.Y) < 10) return;
        _tileDown = null;
        if (SearchBox.Text.Trim().Length > 0) return;
        DragDrop.DoDragDrop(tile, p, DragDropEffects.Move);
    }

    void Tile_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(ServerProfile)) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>
    /// 放在別的磚上：放到那塊磚的前面（放在右半邊就放到後面），並移進那塊磚的群組；
    /// 放在群組標題上：移進該群組的最後；放在「新增伺服器」上：移出群組，排到未分組的最後。
    /// 目前畫面上的順序成為新的自訂順序。
    /// </summary>
    void Tile_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(ServerProfile)) is not ServerProfile src || sender is not FrameworkElement target ||
            ReferenceEquals(target.DataContext, src) || SearchBox.Text.Trim().Length > 0) return; // 搜尋中不能排序
        var order = GroupedOrder();
        order.Remove(src);
        int at;
        switch (target.DataContext)
        {
            case ServerProfile t:
                at = order.IndexOf(t) + (e.GetPosition(target).X > target.ActualWidth / 2 ? 1 : 0);
                src.Group = t.Group;
                break;
            case GroupHeader h:
                src.Group = h.Name;
                at = order.FindLastIndex(s => s.Group == h.Name) + 1;
                break;
            default:
                src.Group = "";
                at = order.FindLastIndex(s => s.Group.Length == 0) + 1;
                break;
        }
        order.Insert(Math.Clamp(at, 0, order.Count), src);
        _servers.Clear();
        _servers.AddRange(order);
        ServerStore.Save(_servers);
        SetSort("custom");
        e.Handled = true;
    }

    void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) RefreshServers();
    }

    /// <summary>搜尋框按 Enter 連線第一台符合的伺服器，Esc 清除搜尋。</summary>
    void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && SearchBox.Text.Trim().Length > 0 && _serverCards.OfType<ServerProfile>().FirstOrDefault() is { } first)
        {
            e.Handled = true;
            SearchBox.Clear();
            ConnectServer(first);
        }
        else if (e.Key == Key.Escape && SearchBox.Text.Length > 0)
        {
            e.Handled = true;
            SearchBox.Clear();
        }
    }

    /// <summary>
    /// 依開著的分頁決定磚的狀態：已連線（綠）、連線中（琥珀）、連線中斷（紅）。
    /// VNC、RDP 只會有一個分頁，已連線時點磚是切換過去；SSH 點磚是再開一個；中斷時點磚是重連。
    /// </summary>
    void SetTileStatus(ServerProfile s)
    {
        var views = _tabs.Select(t => t.View).Where(v => v?.Profile == s).Select(v => v!).ToList();
        var live = views.Where(v => v.State == SessionState.Connected).ToList();
        s.HasTerminal = OpenTerminal(s) != null;
        if (live.Count > 0)
        {
            s.TileStatus = "Connected";
            if (s.IsSsh)
            {
                // SSH 可開多個分頁，列出各有幾個；點磚會切到開著的終端機（要再開一個用磚或分頁的選單）
                static string Part(string name, int n) => n == 0 ? "" : n == 1 ? name : $"{name} ×{n}";
                var parts = new[] { Part(L.T("終端機"), live.Count(v => v is not SftpView)), Part(L.T("檔案"), live.Count(v => v is SftpView)) }
                            .Where(x => x.Length > 0);
                s.TileText = L.T("已連線（") + string.Join(L.T("、"), parts) + L.T("）");
            }
            else s.TileText = L.T("已連線 · 按一下切換");
        }
        else if (views.Any(v => v.State == SessionState.Connecting)) (s.TileStatus, s.TileText) = ("Connecting", L.T("連線中…"));
        // 出錯中斷才用紅色；自己登出、正常結束的不算錯誤
        else if (views.Any(v => v.EndedWithError)) (s.TileStatus, s.TileText) = ("Ended", L.T("連線中斷 · 按一下重新連線"));
        else if (views.Count > 0) (s.TileStatus, s.TileText) = ("", L.T("已結束 · 按一下重新連線"));
        else if (s.Booting) (s.TileStatus, s.TileText) = ("Connecting", L.T("開機中，完成後自動連線"));
        else (s.TileStatus, s.TileText) = ("", "");
    }

    readonly System.Collections.ObjectModel.ObservableCollection<object> _serverCards = [];
    readonly System.Collections.ObjectModel.ObservableCollection<object> _tunnelCards = [];

    /// <summary>只增刪有變動的項目，保留其他卡片（不整個重建清單）。</summary>
    static void Sync(System.Collections.ObjectModel.ObservableCollection<object> cards, List<object> wanted)
    {
        for (int i = cards.Count - 1; i >= 0; i--)
            if (!wanted.Contains(cards[i])) cards.RemoveAt(i);
        for (int i = 0; i < wanted.Count; i++)
        {
            int at = cards.IndexOf(wanted[i]);
            if (at < 0) cards.Insert(i, wanted[i]);
            else if (at != i) cards.Move(at, i);
        }
    }

    void AddTunnel_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new TunnelDialog(null) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        _tunnels.Add(dlg.Profile);
        TunnelStore.Save(_tunnels);
        RefreshServers();
    }

    void TunnelEdit_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not TunnelProfile t) return;
        var dlg = new TunnelDialog(t, _servers.Count(s => s.TunnelId == t.Id)) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (dlg.Deleted)
        {
            _tunnels.Remove(t);
            foreach (var s in _servers.Where(s => s.TunnelId == t.Id)) s.TunnelId = null; // 改為直接連線
            ServerStore.Save(_servers);
        }
        TunnelStore.Save(_tunnels);
        RefreshServers();
    }

    /// <summary>SSH tunnel 需要密碼（或金鑰密語）時詢問；可能從背景執行緒呼叫。</summary>
    (string secret, bool remember)? AskTunnelSecret(TunnelProfile t, bool passphrase) => Dispatcher.Invoke(() =>
    {
        string prompt = passphrase
            ? L.F($"跳板主機「{t.DisplayName}」的金鑰檔需要密碼（passphrase）")
            : L.F($"跳板主機「{t.DisplayName}」（{t.Address}）的密碼");
        var dlg = new PasswordDialog(prompt, t.RememberPassword, showRemember: !passphrase) { Owner = this, Title = "SSH tunnel" };
        return dlg.ShowDialog() == true ? (dlg.Password, dlg.Remember) : ((string, bool)?)null;
    });

    void AddServer_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ServerDialog(null, _tunnels, Groups(_servers).Select(g => g.Key)) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        _servers.Add(dlg.Profile);
        ServerStore.Save(_servers);
        RefreshServers();
        _ = CheckOnlineAsync();
        if (dlg.ConnectAfter) ConnectServer(dlg.Profile);
    }

    /// <summary>把快速連線面板「直接連線」開的那台存進伺服器清單（開編輯視窗讓使用者取名字、調設定）。</summary>
    void SaveTemporary(ServerProfile p)
    {
        var dlg = new ServerDialog(p, _tunnels, Groups(_servers).Select(g => g.Key)) { Owner = this, Title = L.T("儲存到伺服器清單") };
        dlg.DeleteButton.Visibility = dlg.SaveConnectButton.Visibility = Visibility.Collapsed; // 還沒加入清單不需要刪除；已經連著也不必再連
        if (dlg.ShowDialog() != true) return;
        p.Temporary = false;
        _servers.Add(p);
        ServerStore.Save(_servers);
        RefreshServers();
        _ = CheckOnlineAsync();
        foreach (var t in _tabs.Where(t => t.View?.Profile == p))
        {
            t.Title.Text = TabTitle(p, t.View is SftpView, t.Number);
            UpdateTabColor(t);
        }
    }

    void ServerEdit_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ServerProfile p) return;
        var dlg = new ServerDialog(p, _tunnels, Groups(_servers).Select(g => g.Key)) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (dlg.Deleted) _servers.Remove(p);
        ServerStore.Save(_servers);
        p.Online = null; // 主機可能改了，重新檢查
        RefreshServers();
        _ = CheckOnlineAsync();
        foreach (var t in _tabs.Where(t => t.View?.Profile == p))
        {
            t.Title.Text = TabTitle(p, t.View is SftpView, t.Number); // 開著的分頁跟著改名
            UpdateTabColor(t); // 顏色標籤可能改了
        }
        foreach (var ssh in _tabs.Select(t => t.View).OfType<SshView>().Where(v => v.Profile == p)) ssh.ApplyAppearance(); // 字型、配色可能改了
        foreach (var vnc in _tabs.Select(t => t.View).OfType<VncView>().Where(v => v.Profile == p)) vnc.ApplyViewOnly(); // 唯讀可能改了
        foreach (var t in _tabs.Where(t => t.View?.Profile == p)) t.Window?.Refresh(t.Title.Text, StateBrush(t.View!));
        if (_tabs.Any(t => t.View is SshView v && v.Profile == p)) SelectTab(_active);
        if (dlg.ConnectAfter && !dlg.Deleted) ConnectServer(p);
    }

    /// <summary>磚的選單「刪除…」：和編輯視窗裡的刪除相同（先確認，已儲存的密碼一併刪除）。開著的分頁不受影響。</summary>
    void ServerDelete_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ServerProfile p) return;
        if (ConfirmDialog.Ask(this, L.T("刪除伺服器"), L.F($"要刪除「{p.DisplayName}」嗎？已儲存的密碼也會一併刪除。"), L.T("刪除")) != MessageBoxResult.Yes) return;
        CredentialStore.Delete(p.KeyHost, p.Port);
        _servers.Remove(p);
        ServerStore.Save(_servers);
        RefreshServers();
    }

    /// <summary>
    /// 複製一份伺服器：設定全部照抄（新的識別碼、名稱加「（複本）」、沒有連線紀錄），放在原本那台後面，
    /// 接著打開編輯視窗改帳號或 Port 等；按取消就不加入。
    /// </summary>
    void ServerDuplicate_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ServerProfile p) return;
        var copy = System.Text.Json.JsonSerializer.Deserialize<ServerProfile>(System.Text.Json.JsonSerializer.Serialize(p))!;
        copy.Id = Guid.NewGuid();
        copy.Name = p.DisplayName + L.T("（複本）");
        copy.LastConnected = null;
        copy.HandleX = copy.HandleY = null;
        var dlg = new ServerDialog(copy, _tunnels, Groups(_servers).Select(g => g.Key)) { Owner = this, Title = L.T("複製伺服器") };
        dlg.DeleteButton.Visibility = Visibility.Collapsed; // 還沒加入清單，不需要刪除
        if (dlg.ShowDialog() != true) return;
        _servers.Insert(_servers.IndexOf(p) + 1, copy);
        ServerStore.Save(_servers);
        RefreshServers();
        _ = CheckOnlineAsync();
        if (dlg.ConnectAfter) ConnectServer(copy);
    }

    /// <summary>分頁的類型圖示與顏色：與首頁磚相同；SFTP 檔案分頁用資料夾圖示。</summary>
    static (string glyph, string brushKey) TabKind(ServerProfile p, bool files) => p.Kind switch
    {
        ServerKind.Ssh => (files ? "" : "", "SshBrush"),
        ServerKind.Rdp => ("", "RdpBrush"),
        _ => ("", "VncBrush"),
    };

    internal static bool IsViewOnly(ServerProfile p) => p.Kind == ServerKind.Vnc && p.ViewOnly;

    /// <summary>切換 VNC 唯讀，記在這台伺服器上；開著的分頁立刻生效。</summary>
    void ToggleViewOnly(ServerProfile p)
    {
        p.ViewOnly = !p.ViewOnly;
        ServerStore.Save(_servers);
        foreach (var t in _tabs.Where(t => t.View?.Profile == p))
        {
            t.Title.Text = TabTitle(p, false, t.Number);
            t.Window?.Refresh(t.Title.Text, StateBrush(t.View!));
            (t.View as VncView)?.ApplyViewOnly();
        }
        if (_active.View?.Profile == p) SelectTab(_active); // 視窗標題與工具列
    }

    static string TabTitle(ServerProfile p, bool files, int number = 1) =>
        (files ? L.F($"{p.DisplayName}（檔案）") : IsViewOnly(p) ? L.F($"{p.DisplayName}（唯讀）") : p.DisplayName) + (number > 1 ? $" ({number})" : "");

    /// <summary>SSH 金鑰檔需要密語時詢問（可能從背景執行緒呼叫）。</summary>
    string? AskKeyPassphrase(ServerProfile profile) => Dispatcher.Invoke(() =>
    {
        var dlg = new PasswordDialog(L.F($"金鑰檔「{System.IO.Path.GetFileName(profile.SshKeyFile)}」需要密碼（passphrase）"),
                                     false, showRemember: false) { Owner = this, Title = L.T("SSH 金鑰") };
        return dlg.ShowDialog() == true ? dlg.Password : null;
    });

    void ServerFiles_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ServerProfile p) _ = ConnectToAsync(p, files: true);
    }

    /// <summary>
    /// 設定免密碼登入：用密碼登入一次，把這台電腦的公鑰加進伺服器；
    /// 再用金鑰重新登入確認成功，才改為金鑰登入並刪除已存的密碼。
    /// </summary>
    async void ServerSetupKey_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ServerProfile p || !p.CanSetupKey) return;
        string keyPath = SshKeySetup.KeyPath;
        if (MessageBox.Show(this,
                L.F($"把這台電腦的 SSH 金鑰裝到「{p.DisplayName}」（{p.Address}），之後連線不必再輸入密碼。\n\n") +
                L.F($"金鑰：{keyPath}") + (File.Exists(keyPath) ? L.T("（使用現有的）") : L.T("（還沒有，會自動產生）")) + "\n" +
                L.T("需要輸入一次這台伺服器的密碼；設定成功後會刪除已儲存的密碼。"),
                L.T("設定免密碼登入"), MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;

        TunnelProfile? tunnel = null;
        if (p.TunnelId is { } tid && (tunnel = _tunnels.FirstOrDefault(t => t.Id == tid)) == null)
        {
            SetStatus(L.F($"找不到「{p.DisplayName}」設定的跳板主機，請編輯伺服器重新選擇"), DotError);
            return;
        }
        string? pass = p.RememberPassword ? CredentialStore.Load(p.KeyHost, p.Port) : null;
        if (pass == null)
        {
            var dlg = new PasswordDialog(L.F($"「{p.DisplayName}」（{p.Address}）的密碼（只用這一次）"), false, showRemember: false) { Owner = this };
            if (dlg.ShowDialog() != true) return;
            pass = dlg.Password;
        }

        SetStatus(L.F($"正在設定「{p.DisplayName}」的免密碼登入…"), DotBusy);
        Func<string, string, string, bool> verify = (key, label, fp) => Dispatcher.Invoke(() => CheckFingerprint(key, fp, L.T("SSH 主機金鑰"), label));
        TunnelLease? lease = null;
        try
        {
            string pub = await SshKeySetup.EnsureKeyAsync(keyPath);
            string host = p.Host;
            int port = p.Port;
            if (tunnel != null)
            {
                lease = await _tunnelManager.ForwardAsync(tunnel, host, port, CancellationToken.None);
                (host, port) = ("127.0.0.1", lease.LocalPort);
            }
            // 1. 用密碼登入，把公鑰加進 authorized_keys
            using (var ssh = new Renci.SshNet.SshClient(SshLogin.Info(p, host, port, pass, null)))
            {
                await SshLogin.ConnectAsync(ssh, p, tunnel, verify);
                var cmd = await Task.Run(() => ssh.RunCommand(SshKeySetup.InstallScript(pub)));
                if (cmd.ExitStatus != 0) throw new IOException(L.T("伺服器上加入公鑰失敗：") + cmd.Error.Trim());
            }
            // 2. 改用金鑰重新登入，確認真的可以免密碼
            var keyed = new ServerProfile
            {
                Kind = ServerKind.Ssh, Name = p.Name, Host = p.Host, Port = p.Port, User = p.User, TunnelId = p.TunnelId, SshKeyFile = keyPath,
            };
            using (var ssh = new Renci.SshNet.SshClient(SshLogin.Info(keyed, host, port, null, () => AskKeyPassphrase(p))))
                await SshLogin.ConnectAsync(ssh, keyed, tunnel, verify);
            // 3. 確認成功才改設定：改用金鑰、刪除已存的密碼
            p.SshKeyFile = keyPath;
            p.RememberPassword = false;
            CredentialStore.Delete(p.KeyHost, p.Port);
            ServerStore.Save(_servers);
            RefreshServers();
            SetStatus(L.F($"「{p.DisplayName}」已設定免密碼登入"), DotOk);
            MessageBox.Show(this, L.F($"「{p.DisplayName}」已改用金鑰登入，之後連線不必再輸入密碼。\n已儲存的密碼已刪除。"),
                            L.T("設定免密碼登入"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            string msg = ex is OperationCanceledException ? L.T("已取消") : ex.Message;
            SetStatus(L.F($"「{p.DisplayName}」免密碼登入設定失敗：{msg}"), DotError);
            MessageBox.Show(this, L.F($"沒有變更任何設定。\n\n{msg}"), L.T("設定免密碼登入失敗"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { lease?.Dispose(); }
    }

    void ServerConnect_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ServerProfile p) ConnectServer(p);
    }

    /// <summary>工作列跳躍清單點選的伺服器（找不到就不做事，例如已刪除）。</summary>
    public void ConnectById(Guid id)
    {
        if (_locked) { _pendingConnect = id; return; } // 解鎖後再連
        if (_servers.FirstOrDefault(s => s.Id == id) is { } p) ConnectServer(p);
    }

    // ── 啟動時用 Windows Hello 解鎖 ───────────────────────

    bool _locked;
    Guid? _pendingConnect; // 鎖定時從工作列跳躍清單要求的連線，解鎖後再連

    void Lock()
    {
        _locked = true;
        LockScreen.Visibility = Visibility.Visible;
        HomePage.IsEnabled = SettingsButton.IsEnabled = TabStrip.IsEnabled = false; // 鎖定時不能操作首頁、切換分頁，也不能從設定關掉解鎖
        foreach (var t in _tabs) t.Window?.Hide(); // 獨立視窗的遠端畫面也不能露出
    }

    void Unlock_Click(object sender, RoutedEventArgs e) => _ = UnlockAsync();

    async Task UnlockAsync()
    {
        if (!_locked || !UnlockButton.IsEnabled) return;
        UnlockButton.IsEnabled = false;
        LockText.Text = L.T("請在 Windows 安全性視窗完成驗證");
        int result = await VerifyHelloAsync(L.T("解鎖 OmniHost"));
        UnlockButton.IsEnabled = true;
        if (result != WindowsHello.Verified)
        {
            LockText.Text = HelloResultText(result) + L.T("\n按「解鎖」再試一次。");
            return;
        }
        _locked = false;
        LockScreen.Visibility = Visibility.Collapsed;
        HomePage.IsEnabled = SettingsButton.IsEnabled = TabStrip.IsEnabled = true;
        foreach (var t in _tabs) t.Window?.Show();
        if (_tabBeforeLock is { } back && _tabs.Contains(back)) SelectTab(back); // 閒置鎖定前的分頁
        _tabBeforeLock = null;
        RestoreLastTabs();
        if (_pendingConnect is { } id) { _pendingConnect = null; ConnectById(id); }
    }

    /// <summary>設定選單的開關：打開或關閉都要先通過 Windows Hello 驗證，通過後立刻存檔。</summary>
    async void RequireHello_Click(object sender, RoutedEventArgs e)
    {
        bool want = RequireHello.IsChecked;
        RequireHello.IsChecked = !want; // 驗證通過才改
        if (want)
        {
            int available;
            try { available = await WindowsHello.CheckAvailabilityAsync(); }
            catch (Exception) { available = -1; }
            if (available != 0)
            {
                MessageBox.Show(this, HelloResultText(available), "Windows Hello", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        int result = await VerifyHelloAsync(want ? L.T("開啟啟動時解鎖") : L.T("關閉啟動時解鎖"));
        if (result != WindowsHello.Verified)
        {
            if (result != WindowsHello.Canceled)
                MessageBox.Show(this, HelloResultText(result), "Windows Hello", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        RequireHello.IsChecked = want;
        SaveSettings();
        SetStatus(want ? L.T("下次啟動時需要用 Windows Hello 解鎖") : L.T("已關閉啟動時解鎖"), DotOk);
    }

    /// <summary>跳出 Windows Hello 驗證視窗；出錯時回傳 -1。</summary>
    async Task<int> VerifyHelloAsync(string message)
    {
        try { return await WindowsHello.VerifyAsync(new System.Windows.Interop.WindowInteropHelper(this).Handle, message); }
        catch (Exception) { return -1; } // WinRT 回傳的錯誤可能是各種例外
    }

    static string HelloResultText(int code) => code switch
    {
        1 => L.T("這台電腦沒有可用的 Windows Hello 裝置。"),
        2 => L.T("尚未設定 Windows Hello。請到「設定 → 帳戶 → 登入選項」設定 PIN、臉部或指紋。"),
        3 => L.T("Windows Hello 已被系統原則停用。"),
        4 => L.T("Windows Hello 裝置忙碌中，請稍後再試。"),
        5 => L.T("驗證失敗次數過多，請稍後再試。"),
        6 => L.T("已取消驗證。"),
        _ => L.T("無法使用 Windows Hello 驗證。"),
    };

    /// <summary>點磚連線。</summary>
    void ConnectServer(ServerProfile p)
    {
        // 虛擬機關機中：問要不要開機，好了自動連線
        if (p.VmCanBoot && !p.Booting && !_tabs.Any(t => t.View?.Profile == p))
        {
            if (ConfirmDialog.Ask(this, L.T("啟動虛擬機"), L.F($"虛擬機「{p.VmTarget}」目前{(p.VmState == "Saved" ? L.T("已儲存（休眠）") : L.T("已關機"))}。\n\n要開機，並在開機完成後自動連線嗎？"),
                                  L.T("開機並連線"), defaultYes: true) == MessageBoxResult.Yes)
                _ = StartVmAndConnectAsync(p);
            return;
        }
        // 能喚醒的電腦離線中：問要不要喚醒，好了自動連線
        if (p.WakeCanBoot && !p.Booting && !_tabs.Any(t => t.View?.Profile == p))
        {
            var wake = ConfirmDialog.Ask(this, L.T("喚醒電腦"),
                L.F($"「{p.DisplayName}」沒有回應，可能關機了，或不在同一個網路上。\n\n要送出喚醒訊號（Wake-on-LAN），等它開機完成後自動連線嗎？對方要先開啟 Wake-on-LAN 才有作用。"),
                L.T("喚醒並等待"), L.T("直接連線"), defaultYes: true);
            if (wake == MessageBoxResult.Yes) _ = WakeAndConnectAsync(p);
            if (wake != MessageBoxResult.No) return;
        }
        // SSH 已經有開著的終端機：切過去，不再多開一個（要再開一個用分頁右鍵的「再開一個分頁」）
        if (p.IsSsh && _tabs.FirstOrDefault(t => t.View is SshView { State: not SessionState.Ended } v && v.Profile == p) is { } open)
        {
            SelectTab(open);
            return;
        }
        _ = ConnectToAsync(p);
    }

    void ServerWake_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ServerProfile p && p.CanWake) _ = WakeAndConnectAsync(p);
    }

    /// <summary>送出喚醒封包，磚顯示「開機中」，等連接埠開了自動連線。</summary>
    async Task WakeAndConnectAsync(ServerProfile p)
    {
        if (p.Booting || WakeOnLan.ParseMac(p.MacAddress) is not { } mac) return;
        try { await WakeOnLan.SendAsync(mac); }
        catch (System.Net.Sockets.SocketException ex)
        {
            MessageBox.Show(this, L.T("無法送出喚醒封包：") + ex.Message, L.T("喚醒電腦"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SetStatus(L.F($"已送出喚醒封包給「{p.DisplayName}」"), DotOk);
        _ = ConnectWhenBootedAsync(p);
    }

    /// <summary>連上同一個區域網路的電腦後，從 ARP 表記下它的網路卡位址，之後就能喚醒。</summary>
    async Task LearnMacAsync(ServerProfile p)
    {
        if (await WakeOnLan.LearnMacAsync(p.Host) is not { } mac || p.MacAddress.Length > 0 || !_servers.Contains(p)) return;
        p.MacAddress = mac;
        ServerStore.Save(_servers);
    }

    void ServerStartVm_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ServerProfile p && p.CanStartVm) _ = StartVmAndConnectAsync(p);
    }

    async Task StartVmAndConnectAsync(ServerProfile p)
    {
        string name = p.VmTarget;
        if (p.Booting) return;
        p.VmState = null;
        int code = await StartVmAsync(name);
        if (code == 0) { _ = ConnectWhenBootedAsync(p); return; } // 磚顯示「開機中」，好了自動連線
        if (code == 4) { _ = ConnectToAsync(p); return; }         // 原本就在執行：直接連線
        string? text = code switch
        {
            2 => L.F($"找不到名為「{name}」的 Hyper-V 虛擬機。\n\n請按磚的「編輯」，在「虛擬機」欄填入 Hyper-V 管理員裡顯示的名稱。"),
            -1 => null, // 使用者在 UAC 按了取消
            _ => L.F($"無法啟動虛擬機「{name}」。請確認 Hyper-V 已啟用，或在 Hyper-V 管理員裡手動啟動。"),
        };
        if (text != null)
            MessageBox.Show(this, text, L.T("啟動虛擬機"), MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>
    /// 虛擬機啟動後每 3 秒看一次連線的 Port 有沒有開（Ping 通時遠端桌面服務常還沒好），
    /// 開了再等幾秒讓服務就緒，然後自動連線；3 分鐘都沒開就放棄。
    /// </summary>
    async Task ConnectWhenBootedAsync(ServerProfile p)
    {
        p.Booting = true;
        RefreshServers();
        var deadline = DateTime.Now.AddMinutes(3);
        bool up = false;
        while (DateTime.Now < deadline && p.Booting && _servers.Contains(p))
        {
            try
            {
                using var cts = new CancellationTokenSource(2000);
                using var tcp = new System.Net.Sockets.TcpClient();
                await tcp.ConnectAsync(p.Host, p.Port, cts.Token);
                up = true;
                break;
            }
            catch (Exception e) when (e is System.Net.Sockets.SocketException or OperationCanceledException) { }
            await Task.Delay(3000);
        }
        if (up) await Task.Delay(5000);
        bool wasBooting = p.Booting;
        p.Booting = false;
        if (up) p.Online = true;
        RefreshServers();
        if (!_servers.Contains(p) || !wasBooting) return;
        if (!up) { SetStatus(L.F($"「{p.DisplayName}」開機 3 分鐘仍無法連線，請稍後再試"), DotError); return; }

        // 剛開機的 Windows 網路還在辨識、遠端桌面服務還沒就緒，頭一兩次常連不上：
        // 沒登入過就失敗（帳密錯誤除外）時，每 10 秒重試，最多 6 次；使用者關掉分頁或自己連線就停止
        var pass = new System.Runtime.CompilerServices.StrongBox<string?>();
        for (int i = 1; ; i++)
        {
            await ConnectToAsync(p, knownPass: pass.Value, usedPass: pass); // 重試沿用剛才輸入的密碼
            var tab = _tabs.FirstOrDefault(t => t.View is RdpView v && v.Profile == p);
            if (tab?.View is not RdpView rdp || rdp.State != SessionState.Ended || !rdp.EndedWithError ||
                rdp.EverLoggedIn || rdp.LogonFailed || i > 6) return;
            for (int s = 10; s > 0; s--)
            {
                if (!_tabs.Contains(tab) || tab.View != rdp) return;
                rdp.ShowRetry(L.F($"剛開機，{s} 秒後再試（第 {i} 次，共 6 次）"));
                await Task.Delay(1000);
            }
            if (!_tabs.Contains(tab)) return;
        }
    }

    /// <summary>
    /// 把文字安全地放進 PowerShell 指令：編成 Base64，執行時再解開，內容不會被當成指令。
    /// 只把單引號變兩個不夠，PowerShell 也把彎引號（‘ ’ ‚ ‛）當成單引號；名稱可能來自匯入的檔案。
    /// </summary>
    static string PsString(string s) =>
        $"([Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('{Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(s))}')))";

    /// <summary>
    /// 查詢 Hyper-V 虛擬機的狀態（一般權限；帳號不在 Hyper-V Administrators 群組時查不到，回傳空的）。
    /// names 是空的就列出全部。回傳：虛擬機名稱 → 狀態（Off、Running、Saved、Paused…）。
    /// </summary>
    internal static async Task<Dictionary<string, string>> GetVmStatesAsync(IEnumerable<string> names)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string list = string.Join(",", names.Select(PsString));
        string script = "[Console]::OutputEncoding = [Text.Encoding]::UTF8; " +
                        $"Get-VM {(list.Length > 0 ? "-Name " + list : "")} -ErrorAction SilentlyContinue | ForEach-Object {{ $_.Name + \"`t\" + $_.State }}";
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe",
                "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            string output = await proc.StandardOutput.ReadToEndAsync();
            await proc.WaitForExitAsync();
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (line.Split('\t') is [var n, var st]) result[n] = st;
        }
        catch (System.ComponentModel.Win32Exception) { }
        return result;
    }

    /// <summary>
    /// 用 PowerShell 的 Start-VM 啟動這台電腦上的 Hyper-V 虛擬機。先用一般權限試（帳號在 Hyper-V Administrators
    /// 群組時就夠），沒權限再以系統管理員身分執行（會跳 UAC）。
    /// 回傳：0 已啟動、4 原本就在執行、2 找不到、1 其他失敗、-1 UAC 取消。
    /// </summary>
    static async Task<int> StartVmAsync(string name)
    {
        string script =
            $"try {{ $vm = Get-VM -Name {PsString(name)} -ErrorAction Stop }} " +
            // 名稱不存在時 Get-VM 回報 InvalidParameter（不是 ObjectNotFound）
            "catch { if ($_.FullyQualifiedErrorId -like 'InvalidParameter*' -or $_.CategoryInfo.Category -eq 'ObjectNotFound') { exit 2 } exit 3 } " +
            "if (-not $vm) { exit 2 } " +
            "if ($vm.State -eq 'Running') { exit 4 } " +
            "try { Start-VM -VM $vm -ErrorAction Stop; exit 0 } catch { exit 1 }";
        string args = "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));

        static async Task<int> Run(string args, bool elevated)
        {
            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe", args)
            {
                UseShellExecute = elevated, CreateNoWindow = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            };
            if (elevated) psi.Verb = "runas";
            using var proc = System.Diagnostics.Process.Start(psi)!;
            await proc.WaitForExitAsync();
            return proc.ExitCode;
        }

        try
        {
            int code = await Run(args, elevated: false);
            if (code != 3) return code;
            code = await Run(args, elevated: true); // 3 = 沒權限（或 Hyper-V 無法存取），改用系統管理員再試
            return code == 3 ? 1 : code;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { return -1; } // UAC 取消
        catch (System.ComponentModel.Win32Exception) { return 1; }
    }

    /// <summary>磚右上角「⋯」：在磚上打開與右鍵相同的選單。</summary>
    void TileMore_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Parent is not Grid g || g.Children[0] is not Button tile || tile.ContextMenu is not { } menu) return;
        menu.PlacementTarget = tile; // 以磚為目標：選單沿用磚的字型與資料
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Relative;
        menu.HorizontalOffset = tile.ActualWidth - 34;
        menu.VerticalOffset = 34;
        menu.IsOpen = true;
    }

    // ── 自訂標題列的視窗控制 ─────────────────────────────

    void NewTab_Click(object sender, RoutedEventArgs e) => OpenQuickConnect();
    void Minimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    void Maximize_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    void CloseWindow_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Normal) _fullscreen = false; // 還原視窗就不再是全螢幕；最小化不算，開回來還是全螢幕
        UpdateMaximizedLayout();
    }

    // ── 全螢幕：最大化保留標題列與工作列，全螢幕才收起來 ─────────

    bool _fullscreen;                // 使用者按了全螢幕；首頁與檔案分頁照樣顯示標題列，切回遠端畫面再收起
    bool _maximizedBeforeFullscreen; // 離開全螢幕時要回到最大化還是一般大小

    static bool IsScreen(ISessionView? v) => v is VncView or RdpView or SshView;

    // 按鈕可能在浮出的標題列上，等點擊處理完再移動標題列
    void Fullscreen_Click(object sender, RoutedEventArgs e) => Dispatcher.BeginInvoke(() => { if (_fullscreen) ExitFullscreen(); else EnterFullscreen(); });

    void EnterFullscreen()
    {
        _maximizedBeforeFullscreen = WindowState == WindowState.Maximized;
        _fullscreen = true;
        if (_maximizedBeforeFullscreen) UpdateTitleAutoHide();
        else SystemCommands.MaximizeWindow(this); // 最大化後在 Window_StateChanged 收起標題列
    }

    /// <summary>
    /// 最後一個遠端畫面關掉就離開全螢幕。重新連線是先關再開同一台，不算：
    /// 等這次操作做完、輸入密碼的視窗也關掉後再看。
    /// </summary>
    async Task LeaveFullscreenIfEmptyAsync()
    {
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        while (OwnedWindows.Count > 0) await Task.Delay(200);
        if (_fullscreen && !_tabs.Any(t => t.Window == null && IsScreen(t.View))) ExitFullscreen();
    }

    /// <summary>離開全螢幕，回到進入前的視窗大小。</summary>
    void ExitFullscreen()
    {
        _fullscreen = false;
        UpdateTitleAutoHide();
        if (!_maximizedBeforeFullscreen) SystemCommands.RestoreWindow(this);
    }

    [DllImport("user32.dll")]
    static extern int GetSystemMetrics(int index);

    /// <summary>最大化時視窗超出螢幕邊緣的寬度（縮放框＋外框）。</summary>
    internal static double MaximizedInset(Visual v) =>
        (GetSystemMetrics(32 /* SM_CXSIZEFRAME */) + GetSystemMetrics(92 /* SM_CXPADDEDBORDER */)) / VisualTreeHelper.GetDpi(v).DpiScaleX;

    /// <summary>
    /// 自訂標題列的視窗最大化時，視窗會超出螢幕邊緣一圈（縮放框＋外框），內容要內縮才不會被切掉。
    /// 最大化／還原鈕的圖示也在這裡切換。
    /// </summary>
    void UpdateMaximizedLayout()
    {
        bool max = WindowState == WindowState.Maximized;
        MaximizeButton.Content = max ? "" : "";
        MaximizeButton.ToolTip = max ? L.T("還原") : L.T("最大化");
        AutomationProperties.SetName(MaximizeButton, max ? L.T("還原") : L.T("最大化"));
        if (max && PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
        {
            const int SM_CXSIZEFRAME = 32, SM_CXPADDEDBORDER = 92;
            double px = GetSystemMetrics(SM_CXSIZEFRAME) + GetSystemMetrics(SM_CXPADDEDBORDER);
            double dip = px / target.TransformToDevice.M11;
            Root.Margin = new Thickness(dip);
        }
        else Root.Margin = new Thickness(0);
        UpdateTitleAutoHide();
        UpdateResizeEdge();
    }

    /// <summary>
    /// RDP、SSH 分頁的畫面是 Win32 子視窗（RDP 元件、WebView2），貼到視窗邊緣時滑鼠訊息送到子視窗，
    /// 邊框就拉不動。一般大小時左、右、下各留出調整大小的邊框寬度，填上跟畫面同色的底。
    /// </summary>
    void UpdateResizeEdge()
    {
        if (_active == null) return;
        bool edge = WindowState == WindowState.Normal && _active.View is RdpView or SshView;
        double b = WindowChrome.GetWindowChrome(this).ResizeBorderThickness.Left;
        foreach (var t in _tabs.Where(t => t.Window == null)) t.Content.Margin = edge && t == _active ? new Thickness(b, 0, b, b) : new Thickness(0);
        ContentHost.Background = !edge ? null : _active.View is SshView ssh ? new SolidColorBrush(ssh.TerminalColor) : Brushes.Black;
    }

    bool _titleHidden;

    /// <summary>
    /// 遠端畫面分頁（VNC、RDP、SSH）在全螢幕時收起標題列：標題列移進 Popup，點浮動小按鈕才浮出。
    /// 遠端畫面多出標題列的高度，也不會跟遠端程式的視窗按鈕疊成兩排。
    /// </summary>
    void UpdateTitleAutoHide()
    {
        string tip = _fullscreen ? L.T("離開全螢幕（Ctrl+Alt+Enter）") : L.T("全螢幕（Ctrl+Alt+Enter）");
        FullscreenButton.Content = _fullscreen ? "\uE73F" : "\uE740";
        FullscreenButton.ToolTip = tip;
        AutomationProperties.SetName(FullscreenButton, tip);
        bool hide = _fullscreen && WindowState == WindowState.Maximized && IsScreen(_active?.View);
        if (hide == _titleHidden) return;
        _titleHidden = hide;
        var chrome = WindowChrome.GetWindowChrome(this);
        if (hide)
        {
            Root.Children.Remove(TitleBar);
            TitleBarPopup.Child = TitleBar;
            chrome.CaptionHeight = 0; // 畫面最上方不能被當成拖曳區
            _edgeTimer.Start();
            CoverTaskbar(true);
            ShowHandle(IsActive);
        }
        else
        {
            CoverTaskbar(false);
            ShowHandle(false);
            TitleBarPopup.IsOpen = false;
            TitleBarPopup.Child = null;
            TitleBar.Width = double.NaN;
            Root.Children.Insert(0, TitleBar);
            chrome.CaptionHeight = TitleBar.Height;
            _edgeTimer.Stop();
        }
    }

    [ComImport, Guid("602D4995-B13A-429b-A66E-1935E44F4317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITaskbarList2
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo { public int Size; public Int32Rect32 Monitor, Work; public int Flags; }
    [StructLayout(LayoutKind.Sequential)]
    struct Int32Rect32 { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, int flags);

    [DllImport("user32.dll")] static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    /// <summary>
    /// 遠端畫面分頁全螢幕時蓋住工作列：視窗撐到整個螢幕（加上最大化時超出邊緣的那圈），
    /// 並告訴工作列這是全螢幕視窗，視窗在前景時工作列退到後面。cover = false 時回到一般最大化的範圍。
    /// 有 WS_CAPTION 的視窗最大化時會被 Windows 限制在工作區域內，所以蓋住期間暫時拿掉。
    /// </summary>
    void CoverTaskbar(bool cover)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var taskbar = (ITaskbarList2)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11d0-958A-006097C9A090"))!)!;
            taskbar.HrInit();
            taskbar.MarkFullscreenWindow(hwnd, cover);
        }
        catch (COMException) { }
        const int GWL_STYLE = -16, WS_CAPTION = 0x00C00000;
        const int SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20;
        long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
        if (cover) style &= ~WS_CAPTION;
        else style |= WS_CAPTION;
        SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style));
        const int flags = SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (WindowState != WindowState.Maximized || !GetMonitorInfo(MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */), ref info))
        {
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, flags | SWP_NOMOVE | SWP_NOSIZE);
            return;
        }
        var r = cover ? info.Monitor : info.Work;
        const int SM_CXSIZEFRAME = 32, SM_CXPADDEDBORDER = 92;
        int f = GetSystemMetrics(SM_CXSIZEFRAME) + GetSystemMetrics(SM_CXPADDEDBORDER); // 同 UpdateMaximizedLayout 的內縮
        SetWindowPos(hwnd, IntPtr.Zero, r.Left - f, r.Top - f, r.Right - r.Left + 2 * f, r.Bottom - r.Top + 2 * f, flags);
    }

    /// <summary>收起狀態下浮出的標題列不能拖曳，空白處按兩下離開全螢幕。</summary>
    void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_titleHidden && e.ClickCount == 2 && e.OriginalSource == TitleBar)
        {
            ExitFullscreen();
            e.Handled = true;
        }
    }

    // 標題列浮出時定時看游標位置：游標在 RDP 元件上時 WPF 收不到滑鼠事件，只能主動查
    readonly System.Windows.Threading.DispatcherTimer _edgeTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };

    void EdgeTimer_Tick(object? sender, EventArgs e) => TitleAutoHideTick();

    /// <summary>標題列浮出後：游標移進標題列再離開就收回；點開後一直沒移進去，3 秒後收回（設定選單、分頁右鍵選單開著時不收）。</summary>
    void TitleAutoHideTick()
    {
        if (!TitleBarPopup.IsOpen) return;
        var cursor = System.Windows.Forms.Cursor.Position;
        var p = ContentHost.PointFromScreen(new Point(cursor.X, cursor.Y));
        bool over = p.X >= 0 && p.X <= ContentHost.ActualWidth && p.Y >= -2 && p.Y <= TitleBar.ActualHeight + 30;
        if (over) _titleEntered = true;
        if (SettingsButton.ContextMenu?.IsOpen == true || _tabs.Any(t => t.Header.ContextMenu?.IsOpen == true)) return;
        if (_titleEntered ? !over : DateTime.Now - _titleOpenedAt > TimeSpan.FromSeconds(3))
        {
            TitleBarPopup.IsOpen = false;
            ShowHandle(IsActive);
        }
    }

    // ── 標題列收起時的浮動小按鈕 ─────────────────────────

    Point _handlePos = new(0.5, 0); // 共用位置（0～1），預設上緣正中間；存在設定檔，沒拖過圓鈕的伺服器用這個
    Point _handleDown, _handleStartOffset, _handleDragPos;

    /// <summary>目前分頁的圓鈕位置：該伺服器拖過就用它自己的，否則用共用位置。</summary>
    Point HandlePos => _active?.View?.Profile is { HandleX: double x, HandleY: double y }
        ? new Point(Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1)) : _handlePos;
    bool _handlePressed, _handleDragging, _titleEntered;
    DateTime _titleOpenedAt;

    void ShowHandle(bool show)
    {
        if (show) PlaceHandle();
        HandlePopup.IsOpen = show;
    }

    void PlaceHandle()
    {
        var pos = HandlePos;
        HandlePopup.HorizontalOffset = pos.X * Math.Max(0, ContentHost.ActualWidth - HandleButton.Width);
        HandlePopup.VerticalOffset = pos.Y * Math.Max(0, ContentHost.ActualHeight - HandleButton.Height);
    }

    void RestoreHandlePosition(string line)
    {
        var f = line.Split(',');
        var c = System.Globalization.CultureInfo.InvariantCulture;
        if (f.Length == 2 && double.TryParse(f[0], System.Globalization.NumberStyles.Float, c, out double x) &&
            double.TryParse(f[1], System.Globalization.NumberStyles.Float, c, out double y))
            _handlePos = new Point(Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1));
    }

    /// <summary>點一下（或用鍵盤、協助工具）在圓鈕旁邊跳出功能選單。</summary>
    void HandleButton_Click(object sender, RoutedEventArgs e) => OpenHandleMenu();

    /// <summary>
    /// 圓鈕的功能選單：分頁切換、新增連線、截圖、設定、顯示標題列、中斷，最底下是最小化。
    /// 選單跟著圓鈕出現，靠近螢幕邊緣時會自動往上或往左開。
    /// </summary>
    void OpenHandleMenu()
    {
        var menu = new ContextMenu
        {
            // 14px 與 Windows 11 選單相同；系統的 12px 對中文太小，筆畫擠在一起看起來糊
            FontFamily = SystemFonts.MessageFontFamily, FontSize = 14,
            PlacementTarget = HandleButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        // Display 排版讓字對齊像素（子選單也會沿用）；主選單另外改成不透明視窗，才能用 ClearType
        TextOptions.SetTextFormattingMode(menu, TextFormattingMode.Display);
        UseOpaqueMenuWindow(menu);
        var iconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        MenuItem Item(string glyph, string header, Action? click, ItemsControl? parent = null)
        {
            var item = new MenuItem
            {
                Header = new TextBlock { Text = header, MaxWidth = 320, TextTrimming = TextTrimming.CharacterEllipsis },
                Icon = glyph.Length > 0 ? new TextBlock { Text = glyph, FontFamily = iconFont, FontSize = 14 } : null,
            };
            AutomationProperties.SetName(item, header);
            if (click != null) item.Click += (_, _) => click();
            (parent ?? menu).Items.Add(item);
            return item;
        }

        // 分頁：圖示用分頁的類型顏色；目前的分頁左邊藍色短條、淡色底、右邊打勾；有顏色標籤的名稱後面加色點
        foreach (var t in _tabs)
        {
            var tab = t;
            bool on = tab == _active;
            var title = new TextBlock { Text = tab.Title.Text, MaxWidth = 300, TextTrimming = TextTrimming.CharacterEllipsis,
                                        VerticalAlignment = VerticalAlignment.Center, FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal };
            var bar = new Border { Width = 3, Height = 16, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(0, 0, 8, 0),
                                   VerticalAlignment = VerticalAlignment.Center };
            if (on) bar.SetResourceReference(Border.BackgroundProperty, "AccentFillColorDefaultBrush");
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(bar);
            row.Children.Add(title);
            if (tab.View?.Profile.ColorBrush is { } tag)
                row.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = tag, Margin = new Thickness(8, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            var icon = new TextBlock { FontFamily = iconFont, FontSize = 14 };
            if (tab.View is { } tv)
            {
                var (glyph, brushKey) = TabKind(tv.Profile, tv is SftpView);
                icon.Text = glyph;
                icon.Foreground = (Brush)FindResource(brushKey);
            }
            else icon.Text = "\uE80F"; // 首頁
            var item = new MenuItem { Header = row, Icon = icon, InputGestureText = on ? "✓" : "" };
            if (on) item.SetResourceReference(BackgroundProperty, "SubtleFillColorSecondaryBrush");
            AutomationProperties.SetName(item, (on ? L.T("目前分頁 ") : L.T("分頁 ")) + tab.Title.Text);
            item.Click += (_, _) => SelectTab(tab);
            menu.Items.Add(item);
        }
        Item("\uE710", L.T("新增連線"), () => SelectTab(_home));
        menu.Items.Add(new Separator());

        var v = _active.View;
        // 截圖：複製、存檔收進子選單
        if (v is VncView or RdpView && v.State == SessionState.Connected)
        {
            if (v is VncView) Item("", L.T("唯讀（只看畫面，不操作）"), () => Dispatcher.BeginInvoke(() => ToggleViewOnly(v.Profile))).IsChecked = v.Profile.ViewOnly;
            if (!IsViewOnly(v.Profile)) Item("\uE765", L.T("送出 Ctrl+Alt+Del"), () => Dispatcher.BeginInvoke(() => SendCtrlAltDel())); // 選單關好、焦點回到遠端再送
            var shot = Item("\uE722", L.T("截圖"), null);
            Item("", L.T("複製到剪貼簿"), () => _ = TakeScreenshotAsync(save: false), shot);
            Item("", L.T("存成圖檔…"), () => _ = TakeScreenshotAsync(save: true), shot);
        }
        if (AiSettings.Current.Enabled && v is SshView { State: SessionState.Connected } terminal)
            Item("\uE8BD", L.T("AI 助理"), () => Dispatcher.BeginInvoke(terminal.ToggleAi));
        // 設定：照標題列設定選單的項目做成子選單，點了就交給原本的項目處理
        var settings = Item("\uE713", L.T("設定"), null);
        LanguageMenu_Opened(this, new RoutedEventArgs()); // 先更新語言的打勾
        void CopyMenu(ItemsControl from, MenuItem to)
        {
          foreach (var src in from.Items)
          {
            if (src is Separator) { to.Items.Add(new Separator()); continue; }
            if (src is not MenuItem m) continue;
            if (m.HasItems) { CopyMenu(m, Item("", m.Header?.ToString() ?? "", null, to)); continue; }
            var copy = Item("", m.Header?.ToString() ?? "", () =>
            {
                if (m.IsCheckable) m.IsChecked = !m.IsChecked; // 原本的項目點一下會自己切換，這裡代為切換
                m.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, m));
            }, to);
            copy.IsChecked = m.IsChecked;
          }
        }
        CopyMenu(SettingsButton.ContextMenu, settings);
        Item("\uE70D", L.T("顯示標題列"), OpenTitleBar);
        Item("\uE73F", L.T("離開全螢幕"), ExitFullscreen);

        // 中斷連線用紅字，跟其他項目分開，免得誤按
        if (v != null)
        {
            menu.Items.Add(new Separator());
            var stop = Item("\uE7E8", v.State switch { SessionState.Connecting => L.T("取消連線"), SessionState.Ended => L.T("關閉分頁"), _ => L.T("中斷連線") },
                            () => UserCloseTab(_active));
            stop.SetResourceReference(ForegroundProperty, "SystemFillColorCriticalBrush");
        }

        // 最小化：用一般選單項目（自訂的整排按鈕點了收不到）；等選單關好再縮小視窗
        menu.Items.Add(new Separator());
        Item("\uE921", L.T("最小化"), () => Dispatcher.BeginInvoke(() => SystemCommands.MinimizeWindow(this)));
        menu.IsOpen = true;
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>
    /// 選單預設是半透明的獨立小視窗，Windows 不讓它用 ClearType，字看起來偏糊。
    /// 開啟前先建立選單內部的 Popup 並改成不透明，再請 Windows 幫視窗畫圓角。
    /// 子選單不改：它的外框預留了陰影邊距，改成不透明會多一圈黑框。
    /// </summary>
    static void UseOpaqueMenuWindow(ContextMenu menu)
    {
        const System.Reflection.BindingFlags Flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var hookup = typeof(ContextMenu).GetMethod("HookupParentPopup", Flags);
        var field = typeof(ContextMenu).GetField("_parentPopup", Flags);
        if (hookup == null || field == null) return; // 找不到就維持原樣
        if (field.GetValue(menu) == null) hookup.Invoke(menu, null);
        if (field.GetValue(menu) is not System.Windows.Controls.Primitives.Popup popup) return;
        popup.AllowsTransparency = false;
        popup.Opened += (_, _) =>
        {
            if (popup.Child != null && PresentationSource.FromVisual(popup.Child) is HwndSource src)
            {
                int round = 2; // DWMWA_WINDOW_CORNER_PREFERENCE（33）= DWMWCP_ROUND
                DwmSetWindowAttribute(src.Handle, 33, ref round, sizeof(int));
            }
        };
    }

    void OpenTitleBar()
    {
        ShowHandle(false);
        TitleBar.Width = ContentHost.ActualWidth;
        TitleBarPopup.HorizontalOffset = 0;
        TitleBarPopup.VerticalOffset = 0;
        TitleBarPopup.IsOpen = true;
        _titleEntered = false;
        _titleOpenedAt = DateTime.Now;
    }

    // 按住拖曳移動小按鈕；沒有移動就當成點一下
    void HandleButton_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _handleDown = Mouse.GetPosition(ContentHost);
        _handleStartOffset = new Point(HandlePopup.HorizontalOffset, HandlePopup.VerticalOffset);
        _handlePressed = true;
        _handleDragging = false;
        HandleButton.CaptureMouse();
        e.Handled = true;
    }

    void HandleButton_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_handlePressed) return;
        var d = Mouse.GetPosition(ContentHost) - _handleDown;
        if (!_handleDragging && Math.Abs(d.X) < 4 && Math.Abs(d.Y) < 4) return;
        _handleDragging = true;
        double maxX = Math.Max(0, ContentHost.ActualWidth - HandleButton.Width), maxY = Math.Max(0, ContentHost.ActualHeight - HandleButton.Height);
        double x = Math.Clamp(_handleStartOffset.X + d.X, 0, maxX), y = Math.Clamp(_handleStartOffset.Y + d.Y, 0, maxY);
        (HandlePopup.HorizontalOffset, HandlePopup.VerticalOffset) = (x, y);
        _handleDragPos = new Point(maxX > 0 ? x / maxX : 0.5, maxY > 0 ? y / maxY : 0);
    }

    void HandleButton_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_handlePressed) return;
        _handlePressed = false;
        HandleButton.ReleaseMouseCapture();
        e.Handled = true;
        if (!_handleDragging) { OpenHandleMenu(); return; }
        // 拖完存到這個分頁的伺服器，下次連同一台也在這裡
        if (_active?.View?.Profile is { } profile)
        {
            (profile.HandleX, profile.HandleY) = (Math.Round(_handleDragPos.X, 3), Math.Round(_handleDragPos.Y, 3));
            ServerStore.Save(_servers);
        }
        else _handlePos = _handleDragPos;
    }

    void FollowWindowSize_Changed(object sender, RoutedEventArgs e)
    {
        foreach (var v in Views) v.ScheduleResize();
    }

    void KnownHosts_Click(object sender, RoutedEventArgs e) =>
        new KnownHostsDialog(KnownHostsPath, _servers, _tunnels) { Owner = this }.ShowDialog();

    void About_Click(object sender, RoutedEventArgs e) => new AboutDialog { Owner = this }.ShowDialog();

    /// <summary>
    /// 第一次連線詢問是否信任憑證（或 SSH 主機金鑰）並記錄指紋；之後指紋不同就拒絕（同 SSH known_hosts）。
    /// key 是 known_hosts 裡的鍵，label 是顯示給使用者看的名稱。
    /// </summary>
    bool CheckFingerprint(string key, string fp, string? what = null, string? label = null)
    {
        what ??= L.T("伺服器憑證");
        label ??= key;
        var known = File.Exists(KnownHostsPath)
            ? File.ReadAllLines(KnownHostsPath).Select(l => l.Split(' ', 2)).FirstOrDefault(p => p.Length == 2 && p[0] == key)
            : null;

        if (known != null)
        {
            if (known[1] == fp) return true;
            // 指紋變了：重灌或換過金鑰時是正常的，讓使用者選擇改信任新的；預設「否」，避免不小心信任冒充的主機
            bool replace = Dispatcher.Invoke(() => ConfirmDialog.Ask(this, L.F($"{what}不符"),
                L.F($"{label} 的{what}指紋和上次記錄的不同，已暫停連線。可能有人冒充這台主機。"),
                L.T("信任新的指紋並連線"),
                mono: L.F($"上次記錄：{known[1]}\n這次收到：{fp}"),
                after: L.F($"只有確定對方重灌過系統或更換過{what}時，才改為信任新的指紋。不確定原因請取消。")) == MessageBoxResult.Yes);
            if (!replace) return false;
            try
            {
                File.WriteAllLines(KnownHostsPath, File.ReadAllLines(KnownHostsPath)
                    .Select(l => l.Split(' ', 2) is [var k, _] && k == key ? $"{key} {fp}" : l));
            }
            catch (IOException) { }
            return true;
        }

        bool trust = Dispatcher.Invoke(() => ConfirmDialog.Ask(this, L.F($"確認 {what}"),
            L.F($"第一次連線到 {label}，還無法確認對方的身分。\n\n{what}的 SHA-256 指紋："),
            L.T("信任並連線"), mono: fp,
            after: L.T("信任後會記住這個指紋，之後指紋不同時會警告。不確定時請取消，先向管理者核對指紋。")) == MessageBoxResult.Yes);
        if (trust)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(KnownHostsPath)!);
            File.AppendAllLines(KnownHostsPath, [$"{key} {fp}"]);
        }
        return trust;
    }

    // ── 鍵盤：本機快速鍵，其餘交給目前分頁 ─────────────

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 首頁與檔案分頁：Ctrl+Tab／Ctrl+Shift+Tab 切換分頁、Ctrl+W 關閉分頁（遠端畫面分頁的按鍵照常送到遠端）
        if ((_active == _home || _active.View is SftpView) && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (e.Key == Key.Tab)
            {
                int step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1;
                var shown = _tabs.Where(t => t.Window == null).ToList();
                SelectTab(shown[(shown.IndexOf(_active) + step + shown.Count) % shown.Count]);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.T && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                if (Reopenable().FirstOrDefault() is { Profile: not null } last) ReopenClosed(last);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.W && Keyboard.Modifiers == ModifierKeys.Control && _active != _home)
            {
                UserCloseTab(_active);
                e.Handled = true;
                return;
            }
        }
        // 首頁 Ctrl+F 跳到搜尋框（連線分頁的 Ctrl+F 照常送到遠端）
        if (_active == _home && e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
            return;
        }
        (_active.View as VncView)?.HandleKey(e, true); // RDP 元件自己接收鍵盤
    }

    void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        (_active.View as VncView)?.HandleKey(e, false);
    }
}
