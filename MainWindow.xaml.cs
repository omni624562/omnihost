using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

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
        /// <summary>沒在看的時候有事發生（指令執行完、連線中斷）：頁籤上的鈴鐺與說明。</summary>
        public TextBlock? Bell;
        public string AlertText = "";
        public required FrameworkElement Content;
        public ISessionView? View;
        /// <summary>這次連線的記錄（直接連線沒有）。</summary>
        public ConnectionLog.Session? Log;
        public required Button Select;
        /// <summary>滑鼠移到分頁上時的圓角底色。</summary>
        public required Border Hover;
        /// <summary>頁籤上緣的顏色標籤色條（只有連線分頁有）。</summary>
        public Border? ColorStrip;
        /// <summary>SSH 終端機分頁的右側分割窗格（null = 沒分割）。</summary>
        public SshView? Split;
        /// <summary>右側窗格用的密碼（只放在記憶體），以及右側是別台時的連線記錄。</summary>
        public string? SplitPass;
        /// <summary>重開的分頁：登入後右邊要開哪一台（開了就清掉）。</summary>
        public Guid? Right;
        public ConnectionLog.Session? SplitLog;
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
        UseOpaqueMenuWindow(SettingsButton.ContextMenu);
        TabStrip.OverflowChanged += () => TabListButton.Visibility = TabStrip.Overflow ? Visibility.Visible : Visibility.Collapsed;

        // 設定檔（v2）：第 1 行 "v2"、同步剪貼簿、解析度跟隨視窗、視窗位置大小、磚的排序（後兩項可省略）。伺服器清單另存 servers.json
        // 舊格式（主機、Port、帳號、同步剪貼簿、編碼、記住密碼、解析度跟隨）會轉成第一台伺服器
        _servers = ServerStore.Load();
        AccountStore.Servers = () => _servers;
        AccountStore.Changed += RefreshServers;
        Appearance.Changed += OnAppearanceChanged;
        _tunnels = TunnelStore.Load();
        _tunnelManager = new TunnelManager
        {
            AskSecret = AskTunnelSecret,
            VerifyHostKey = (t, key, fp) => CheckFingerprint(key, fp, L.T("SSH 主機金鑰"),
                label: L.F($"跳板主機「{t.DisplayName}」（{t.Host}:{t.Port}）")),
        };
        string savedSort = "custom";
        bool savedList = false, watchNotify = true;
        int watchMinutes = 0;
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
                if (s.Length >= 16) savedList = s[15] == "1";
                if (s.Length >= 17) ShowRecent.IsChecked = s[16] == "1"; // 預設開啟
                if (s.Length >= 18) SshView.RightClickMenu = TerminalMenuOn.IsChecked = s[17] == "1"; // 預設開啟
                if (s.Length >= 19) _ = int.TryParse(s[18], out watchMinutes); // 主機總覽自動更新，預設關閉
                if (s.Length >= 20) watchNotify = s[19] == "1";
                if (s.Length >= 15) TabAlerts.IsChecked = s[14] == "1"; // 預設開啟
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

        StartWatch(watchMinutes, watchNotify);
        EndReason.Watch();
        _edgeTimer.Tick += EdgeTimer_Tick;
        // 標題列收起時的小按鈕是獨立的 Popup 視窗，切到其他程式時要藏起來，才不會浮在別的程式上面
        Activated += (_, _) => { if (_titleHidden && !TitleBarPopup.IsOpen) ShowHandle(true); };
        Deactivated += (_, _) => ShowHandle(false);
        Activated += (_, _) => RemoveNotice();
        TitleBar.SizeChanged += (_, _) => StatusText.MaxWidth = Math.Clamp(TitleBar.ActualWidth - 500, 60, 420); // 視窗窄時縮短狀態文字
        ContentHost.SizeChanged += (_, _) => { if (HandlePopup.IsOpen) PlaceHandle(); };
        SetListView(savedList);
        RecentList.ItemsSource = _recentCards;
        TunnelList.ItemsSource = _tunnelCards;
        SetList.ItemsSource = _setCards;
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
        ContentRendered += (_, _) => { CrashLog.Report(this); ReportListProblem(); };
        // 重開上次的分頁：視窗顯示後再連（鎖定中就等解鎖後）
        ContentRendered += (_, _) => { if (!_locked) RestoreLastTabs(); };

        _idleTimer.Tick += (_, _) => CheckIdle();
        _idleTimer.Start();

        _onlineTimer.Tick += (_, _) => { if (TilesShown) _ = CheckOnlineAsync(); };
        StateChanged += (_, _) => CheckOnlineOnReturn();
        IsVisibleChanged += (_, _) => CheckOnlineOnReturn();
        _onlineTimer.Start();
        _ = CheckOnlineAsync();

        // 自動更新：清掉上次更新留下的舊檔；到了該檢查的時間就在背景查一次
        Updater.CleanUp();
        if (!AppPaths.IsOverridden) _ = Task.Run(() => RemoteEdits.CleanLeftovers()); // 測試不動使用者的暫存檔
        ContentRendered += (_, _) => { if (!AppPaths.IsOverridden) ShowUpdatedNotes(); _ = AutoUpdateCheckAsync(); };
    }

    /// <summary>啟動時伺服器清單壞掉：說明用了哪一份備份。</summary>
    void ReportListProblem()
    {
        if (ServerStore.Problem is not { } problem) return;
        ServerStore.Problem = null;
        MessageBox.Show(this, problem, L.T("伺服器清單"), MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    bool _closing; // 正在關閉，可能在等使用者回答；這時 WPF 不允許再打開或關閉主視窗

    void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _closing = true;
        try { CloseOrHide(e); }
        finally { _closing = false; }
    }

    void CloseOrHide(System.ComponentModel.CancelEventArgs e)
    {
        // 縮到通知區：只藏起視窗，連線在背景繼續
        if (CloseToTray.IsChecked && !_exiting && _tray != null)
        {
            e.Cancel = true;
            _settings?.Close();
            if (_settings != null) return; // 還有設定沒儲存，使用者選擇回去編輯
            Hide();
            if (!_trayHintShown) { _trayHintShown = true; _tray.ShowHint(); }
            SaveSettings();
            return;
        }
        // 直接編輯的遠端檔案還有修改沒存回：先問（Windows 登出時不問，暫存檔一樣會留著）
        if (!_loggingOff && RemoteEdits.Remaining() is { Count: > 0 } unsent &&
            !RemoteEdits.Ask(_locked ? L.F($"有 {unsent.Count} 個檔案還沒存回伺服器。\n\n仍要關閉 OmniHost 嗎？檔案會留在這台電腦上，但不會自動存回。")
                : L.F($"這些檔案還沒存回伺服器：\n\n{string.Join("\n", unsent)}\n\n仍要關閉 OmniHost 嗎？上面的檔案會留在這台電腦上，但不會自動存回。"),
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
        if (_loggingOff) _settings?.CloseNow(); else _settings?.Close();
        if (_settings != null)
        {
            e.Cancel = true;
            _exiting = false;
            return;
        }
        _tray?.Dispose();
        _tray = null;
        // 記下開著的連線分頁（依分頁順序；格式見 TabKey），下次啟動可重開
        _openTabsAtClose = string.Join("\t", _tabs.Where(t => t.View is { State: not SessionState.Ended } and not SshView { TailPath: not null })
                                                  .Select(TabKey));
        foreach (var t in _tabs) { t.View?.Close(); (t.Content as MultiRunView)?.Stop(); (t.Content as OverviewView)?.Stop(); t.Log?.Ended(null); EndSplit(t); TakeWindow(t)?.Dismiss(); }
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
            _tray ??= NewTrayIcon();
            _tray.Visible = true;
            RemoveNotice(); // 不要同時有兩個圖示
        }
        else
        {
            _tray?.Dispose();
            _tray = null;
        }
    }

    TrayIcon NewTrayIcon() => new(ShowFromTray, OpenTrayMenu);

    void CloseToTray_Click(object sender, RoutedEventArgs e)
    {
        UpdateTray();
        SaveSettings();
    }

    /// <summary>設定的「AI 助理」按儲存；存好後直接打開目前 SSH 分頁的 AI 面板，不在 SSH 分頁時說明在哪裡使用。</summary>
    void SaveAi_Click(object sender, RoutedEventArgs e)
    {
        if (!_settings!.AiForm.Save()) return;
        AiSettings.NotifyChanged();
        SetSettingsStatus(L.T("AI 助理的設定已儲存。"), DotOk);
        if (!AiSettings.Current.Enabled) return;
        if (_active.View is SshView { State: SessionState.Connected } ssh) ssh.OpenAi();
        else SetSettingsStatus(L.T("AI 助理已開啟：連上 SSH 後，在分頁按右鍵選「AI 助理」"), Brushes.LimeGreen);
    }

    void ShowHostStatus_Click(object sender, RoutedEventArgs e)
    {
        SshView.HostStatusEnabled = ShowHostStatus.IsChecked; // 開著的 SSH 分頁會跟著顯示或收起
        SaveSettings();
    }

    void TerminalMenuOn_Click(object sender, RoutedEventArgs e)
    {
        SshView.RightClickMenu = TerminalMenuOn.IsChecked;
        SaveSettings();
    }

    void ShowFromTray()
    {
        if (_closing) { OwnedWindows.OfType<Window>().LastOrDefault(d => d.IsVisible)?.Activate(); return; } // 先回答「要關閉嗎」
        Show();
        if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
        Activate();
    }

    // ── 啟動時重開上次的分頁 ─────────────────────────────

    string _savedTabs = "";   // 設定檔裡上次關閉時的分頁
    string? _tabsToRestore;   // 啟動時要重開的分頁（有開「啟動時重開上次的分頁」，或剛更新完才有）
    string? _openTabsAtClose; // 這次關閉時開著的分頁（還沒關閉時沿用上次存的，避免中途存檔把清單清掉）

    /// <summary>因為更新而重新啟動：沒有開「啟動時重開上次的分頁」，這一次也重開。</summary>
    internal void ReopenTabsOnce() => _tabsToRestore = _savedTabs;

    void RestoreLastTabs()
    {
        if (_tabsToRestore is not { Length: > 0 } list) return;
        _tabsToRestore = null;
        foreach (var entry in list.Split('\t', StringSplitOptions.RemoveEmptyEntries))
        {
            if (FindTab(entry) is not { } t) continue; // 已刪除的伺服器略過
            _nextRight = t.Right?.Id;
            _ = ConnectToAsync(t.Server, t.Files, select: false);
        }
    }

    void SaveSettings()
    {
        try
        {
            AppPaths.WriteLines(SettingsPath,
                ["v2", ClipboardSync.IsChecked == true ? "1" : "0", FollowWindowSize.IsChecked == true ? "1" : "0", SavePlacement(), _sort,
                 string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:0.###},{1:0.###}", _handlePos.X, _handlePos.Y),
                 string.Join("\t", _collapsedGroups), RequireHello.IsChecked ? "1" : "0",
                 RestoreTabs.IsChecked ? "1" : "0", _openTabsAtClose ?? _savedTabs, IdleLock.IsChecked ? "1" : "0",
                 CloseToTray.IsChecked ? "1" : "0", _language, ShowHostStatus.IsChecked ? "1" : "0",
                 TabAlerts.IsChecked ? "1" : "0", _listView ? "1" : "0", ShowRecent.IsChecked ? "1" : "0",
                 TerminalMenuOn.IsChecked ? "1" : "0", _watch.Minutes.ToString(System.Globalization.CultureInfo.InvariantCulture), _watch.Notify ? "1" : "0"]);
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
            else if (msg == WM_HOTKEY && w > TabHotkeyId && w <= TabHotkeyId + 9) { GoToTab((int)w - TabHotkeyId); handled = true; }
            else if (msg == WM_HOTKEY && w == FullscreenHotkeyId)
            {
                if (_fullscreen) ExitFullscreen();
                else if (IsScreen(_active.View)) EnterFullscreen();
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
            for (uint n = 1; n <= 9; n++)
                if (!Types(0x30 + n, GetKeyboardLayout(0))) RegisterHotKey(source.Handle, TabHotkeyId + (int)n, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x30 + n);
        };
        Deactivated += (_, _) =>
        {
            foreach (int id in new[] { QuickHotkeyId, PrevTabHotkeyId, NextTabHotkeyId, FullscreenHotkeyId }.Concat(Enumerable.Range(TabHotkeyId + 1, 9))) UnregisterHotKey(source.Handle, id);
        };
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

    void FollowWindowSize_Click(object sender, RoutedEventArgs e)
    {
        SaveSettings();
        foreach (var v in Views) v.ScheduleResize();
    }

    void KnownHosts_Click(object sender, RoutedEventArgs e) =>
        new KnownHostsDialog(KnownHostsPath, _servers, _tunnels) { Owner = DialogOwner }.ShowDialog();

    void Accounts_Click(object sender, RoutedEventArgs e) => new AccountsDialog { Owner = DialogOwner }.ShowDialog();

    void ConnectionLog_Click(object sender, RoutedEventArgs e) => new ConnectionLogDialog(null) { Owner = this }.ShowDialog();

    void SearchLogs_Click(object sender, RoutedEventArgs e) => new LogSearchDialog(SshView.LogFolder) { Owner = this }.ShowDialog();

    void ServerLog_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ServerProfile p) new ConnectionLogDialog(p) { Owner = this }.ShowDialog();
    }

    void About_Click(object sender, RoutedEventArgs e) => new AboutDialog { Owner = this }.ShowDialog();

    // ── 鍵盤：本機快速鍵，其餘交給目前分頁 ─────────────

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 首頁、多台執行與檔案分頁：Ctrl+Tab／Ctrl+Shift+Tab 切換分頁、Ctrl+W 關閉分頁（遠端畫面分頁的按鍵照常送到遠端）
        if ((_active.View is null or SftpView) && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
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
