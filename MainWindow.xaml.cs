using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VncPiViewer;

public partial class MainWindow : Window
{
    static readonly string KnownHostsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VncPiViewer", "known_hosts.txt");

    RfbClient? _client;
    CancellationTokenSource? _cts;
    readonly Dictionary<Key, uint> _pressed = [];

    string? _lastRemoteClipboard; // 最近一次從 Pi 收到的剪貼簿，用來避免回送造成迴圈

    static readonly string SettingsPath = Path.Combine(Path.GetDirectoryName(KnownHostsPath)!, "settings.txt");

    // 視窗拖曳縮放時會連續觸發，停下 0.5 秒後才要求 Pi 改解析度
    readonly System.Windows.Threading.DispatcherTimer _resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    bool _fullScreen;
    WindowState _stateBeforeFullScreen;

    readonly List<ServerProfile> _servers;
    readonly List<TunnelProfile> _tunnels;
    readonly TunnelManager _tunnelManager;
    TunnelLease? _lease; // 目前 VNC 連線借用的 tunnel 轉送

    public MainWindow()
    {
        InitializeComponent();

        // 設定檔（v2）：第 1 行 "v2"、同步剪貼簿、解析度跟隨視窗。伺服器清單另存 servers.json
        // 舊格式（主機、Port、帳號、同步剪貼簿、編碼、記住密碼、解析度跟隨）會轉成第一台伺服器
        _servers = ServerStore.Load();
        _tunnels = TunnelStore.Load();
        _tunnelManager = new TunnelManager
        {
            AskSecret = AskTunnelSecret,
            VerifyHostKey = (t, key, fp) => CheckFingerprint(key, fp, "SSH 主機金鑰",
                label: $"SSH tunnel「{t.DisplayName}」（{t.Host}:{t.Port}）"),
        };
        try
        {
            var s = File.Exists(SettingsPath) ? File.ReadAllLines(SettingsPath) : [];
            if (s.Length >= 3 && s[0] == "v2")
            {
                ClipboardSync.IsChecked = s[1] == "1";
                FollowWindowSize.IsChecked = s[2] == "1";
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
        RefreshServers();
        SetView(ViewState.Idle);

        _resizeTimer.Tick += (_, _) => { _resizeTimer.Stop(); ApplyWindowSizeToPi(); };
    }

    void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllLines(SettingsPath,
                ["v2", ClipboardSync.IsChecked == true ? "1" : "0", FollowWindowSize.IsChecked == true ? "1" : "0"]);
        }
        catch (IOException) { }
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
            return IntPtr.Zero;
        });
    }

    void SendLocalClipboard()
    {
        if (_client == null || ClipboardSync.IsChecked != true) return;
        string? text = null;
        try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); }
        catch (ExternalException) { } // 剪貼簿被其他程式鎖住時略過
        if (text != null && text != _lastRemoteClipboard) _client.SendClipboard(text);
    }

    void SetLocalClipboard(string text)
    {
        _lastRemoteClipboard = text;
        try { Clipboard.SetText(text); }
        catch (ExternalException) { }
    }

    // ── 連線 ─────────────────────────────────────────────

    void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null) return;
        Disconnect();
        SetStatus("已中斷連線", DotIdle);
    }

    /// <summary>連線到一台已儲存的伺服器；沒有記住密碼時先詢問。</summary>
    async Task ConnectToAsync(ServerProfile profile)
    {
        if (_client != null) return;
        string host = profile.Host, user = profile.User;
        int port = profile.Port;

        TunnelProfile? tunnel = null;
        if (profile.TunnelId is { } tid && (tunnel = _tunnels.FirstOrDefault(t => t.Id == tid)) == null)
        {
            SetStatus($"找不到「{profile.DisplayName}」設定的 SSH tunnel，請編輯伺服器重新選擇", DotError);
            return;
        }

        string keyHost = profile.KeyHost;
        string? pass = profile.RememberPassword ? CredentialStore.Load(keyHost, port) : null;
        if (pass == null)
        {
            var dlg = new PasswordDialog($"連線到「{profile.DisplayName}」（{profile.Address}）", profile.RememberPassword) { Owner = this };
            if (dlg.ShowDialog() != true) return;
            pass = dlg.Password;
            if (profile.RememberPassword != dlg.Remember)
            {
                profile.RememberPassword = dlg.Remember;
                ServerStore.Save(_servers);
            }
        }

        var client = new RfbClient
        {
            VerifyCertificate = fp => CheckFingerprint($"{keyHost}:{port}", fp,
                label: tunnel == null ? $"{host}:{port}" : $"{profile.DisplayName}（{host}:{port}，經由 {tunnel.DisplayName}）"),
            PreferTight = profile.PreferTight,
        };
        var cts = new CancellationTokenSource();
        _client = client;
        _cts = cts;
        SetView(ViewState.Connecting);
        SetStatus(tunnel == null ? $"連線到 {profile.DisplayName}…" : $"經由 {tunnel.DisplayName} 連線到 {profile.DisplayName}…", DotBusy);

        try
        {
            // 經由 tunnel：先連上跳板，VNC 改連本機轉送 Port
            string connectHost = host;
            int connectPort = port;
            if (tunnel != null)
            {
                var lease = await _tunnelManager.ForwardAsync(tunnel, host, port, cts.Token);
                if (_client != client) { lease.Dispose(); return; } // 等待期間已取消
                _lease = lease;
                TunnelStore.Save(_tunnels); // 可能更新了「記住密碼」
                (connectHost, connectPort) = ("127.0.0.1", lease.LocalPort);
            }

            await Task.Run(() => client.ConnectAsync(connectHost, connectPort, user, pass, cts.Token));

            // 登入成功才儲存密碼，避免存到打錯的密碼
            if (profile.RememberPassword) CredentialStore.Save(keyHost, port, user, pass);
            profile.LastConnected = DateTime.Now;
            ServerStore.Save(_servers);
            RefreshServers();

            ConnTitle.Text = profile.DisplayName;
            SetView(ViewState.Connected);

            WriteableBitmap NewBitmap(int w, int h)
            {
                var b = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
                Screen.Source = b;
                return b;
            }

            string encoding = "";
            void UpdateStatus()
            {
                if (_client == client)
                    ConnDetail.Text = $"{profile.Address}" + (tunnel != null ? $"（經由 {tunnel.DisplayName}）" : "") +
                                      $" · {client.DesktopName} · {client.Width}×{client.Height}" +
                                      (encoding == "" ? "" : $" · {encoding}");
            }

            var bmp = NewBitmap(client.Width, client.Height);
            UpdateStatus();
            // 整批區塊一次寫入：鎖一次畫布、逐塊複製、最後一起通知重繪
            client.UpdateReceived += rects => Dispatcher.Invoke(() =>
            {
                bmp.Lock();
                try
                {
                    foreach (var r in rects)
                    {
                        if (r.X + r.W > bmp.PixelWidth || r.Y + r.H > bmp.PixelHeight) continue; // 尺寸剛變更時的舊區塊
                        for (int row = 0; row < r.H; row++)
                            Marshal.Copy(r.Pixels, row * r.W * 4,
                                bmp.BackBuffer + (r.Y + row) * bmp.BackBufferStride + r.X * 4, r.W * 4);
                        bmp.AddDirtyRect(new Int32Rect(r.X, r.Y, r.W, r.H));
                    }
                }
                finally { bmp.Unlock(); }
            });
            client.DesktopResized += (w, h) =>
                Dispatcher.Invoke(() => { bmp = NewBitmap(w, h); UpdateStatus(); });
            client.EncodingChanged += enc =>
                Dispatcher.Invoke(() => { encoding = enc; UpdateStatus(); });
            client.ClipboardReceived += text => Dispatcher.Invoke(() =>
            {
                if (ClipboardSync.IsChecked == true) SetLocalClipboard(text);
            });
            client.ResizeSupported += () => Dispatcher.Invoke(ScheduleResize);
            client.ResizeRejected += code => Dispatcher.Invoke(() =>
            {
                if (_client == client) ConnDetail.Text = $"Pi 拒絕調整解析度（代碼 {code}），可在 ⚙ 取消「解析度跟隨視窗」";
            });
            Screen.Focus();

            await Task.Run(() => client.RunAsync(cts.Token));
        }
        catch (Exception ex)
        {
            if (_client == client) SetStatus("錯誤：" + ex.Message, DotError);
        }
        finally
        {
            if (_client == client) Disconnect();
        }
    }

    void Disconnect()
    {
        _cts?.Cancel();
        _client?.Dispose();
        _client = null;
        _cts = null;
        _pressed.Clear();
        _lease?.Dispose(); // 歸還 tunnel；沒有其他使用者時會斷開 SSH
        _lease = null;
        SetView(ViewState.Idle);
        RefreshServers(); // 更新 tunnel 使用狀態
    }

    enum ViewState { Idle, Connecting, Connected }

    /// <summary>
    /// 未連線：伺服器卡片＋標題列；連線中：卡片仍在，右上角可取消；
    /// 已連線：收成一行精簡資訊，讓出空間給遠端畫面。
    /// </summary>
    void SetView(ViewState state)
    {
        bool connected = state == ViewState.Connected;
        var notConnected = connected ? Visibility.Collapsed : Visibility.Visible;
        var onlyConnected = connected ? Visibility.Visible : Visibility.Collapsed;
        ConnectForm.Visibility = notConnected;
        IdleStatus.Visibility = notConnected;
        HomePage.Visibility = notConnected;
        // 未連線時藏起黑色畫面區（用 Hidden 保留大小，連線後調整解析度要用）
        ScreenHost.Visibility = connected ? Visibility.Visible : Visibility.Hidden;
        ConnectedInfo.Visibility = onlyConnected;
        FullScreenButton.Visibility = onlyConnected;
        DisconnectButton.Visibility = state == ViewState.Idle ? Visibility.Collapsed : Visibility.Visible;
        DisconnectButton.Content = state == ViewState.Connecting ? "取消" : "中斷";
        Toolbar.Margin = connected ? new Thickness(10, 4, 10, 4) : new Thickness(10, 8, 10, 8);
    }

    // ── 伺服器清單 ───────────────────────────────────────

    void RefreshServers()
    {
        foreach (var s in _servers)
            s.ViaText = s.TunnelId is { } id
                ? "經由：" + (_tunnels.FirstOrDefault(t => t.Id == id)?.DisplayName ?? "（已刪除的 tunnel）")
                : "直接連線";
        foreach (var t in _tunnels)
        {
            int users = _tunnelManager.UsersOf(t.Id);
            t.StatusText = (t.UseKeyFile ? "金鑰檔" : "密碼") + (users > 0 ? $"　● 使用中（{users}）" : "");
        }
        ServerList.ItemsSource = _servers.Cast<object>().Append(AddServerItem.Instance).ToList();
        TunnelList.ItemsSource = _tunnels.Cast<object>().Append(AddTunnelItem.Instance).ToList();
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
            ? $"SSH tunnel「{t.DisplayName}」的金鑰檔需要密語"
            : $"SSH tunnel「{t.DisplayName}」（{t.Address}）的密碼";
        var dlg = new PasswordDialog(prompt, t.RememberPassword, showRemember: !passphrase) { Owner = this, Title = "SSH tunnel" };
        return dlg.ShowDialog() == true ? (dlg.Password, dlg.Remember) : ((string, bool)?)null;
    });

    void AddServer_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ServerDialog(null, _tunnels) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        _servers.Add(dlg.Profile);
        ServerStore.Save(_servers);
        RefreshServers();
    }

    void ServerEdit_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ServerProfile p) return;
        var dlg = new ServerDialog(p, _tunnels) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (dlg.Deleted) _servers.Remove(p);
        ServerStore.Save(_servers);
        RefreshServers();
    }

    void ServerConnect_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ServerProfile p) _ = ConnectToAsync(p);
    }

    void ServerCard_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && ((FrameworkElement)sender).DataContext is ServerProfile p) _ = ConnectToAsync(p);
    }

    // 未連線時的狀態點：灰 = 未連線、琥珀 = 連線中、紅 = 錯誤（已連線的綠點在精簡列裡）
    static readonly Brush DotIdle = Brushes.Gray;
    static readonly Brush DotBusy = new SolidColorBrush(Color.FromRgb(0xEF, 0x9F, 0x27));
    static readonly Brush DotError = new SolidColorBrush(Color.FromRgb(0xE2, 0x4B, 0x4A));

    void SetStatus(string text, Brush dot)
    {
        StatusText.Text = text;
        StatusDot.Fill = dot;
    }

    void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = SettingsButton.ContextMenu;
        menu.PlacementTarget = SettingsButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    // ── 全螢幕與解析度 ───────────────────────────────────

    void ToggleFullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();

    void FullScreenDisconnect_Click(object sender, RoutedEventArgs e)
    {
        if (_client != null)
        {
            Disconnect();
            SetStatus("已中斷連線", DotIdle);
        }
        if (_fullScreen) ToggleFullScreen();
    }

    void ToggleFullScreen()
    {
        _fullScreen = !_fullScreen;
        if (_fullScreen)
        {
            _stateBeforeFullScreen = WindowState;
            Toolbar.Visibility = Visibility.Collapsed;
            WindowState = WindowState.Normal; // 先還原再最大化，無邊框視窗才會蓋住工作列
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
        }
        else
        {
            FullScreenBar.Visibility = Visibility.Collapsed;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            WindowState = _stateBeforeFullScreen;
            Toolbar.Visibility = Visibility.Visible;
        }
        Screen.Focus();
    }

    /// <summary>全螢幕時，滑鼠碰到最上緣浮出工具列，往下移開就收起。</summary>
    void ScreenHost_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_fullScreen) return;
        double y = e.GetPosition(ScreenHost).Y;
        if (y < 2) FullScreenBar.Visibility = Visibility.Visible;
        else if (y > FullScreenBar.ActualHeight + 20) FullScreenBar.Visibility = Visibility.Collapsed;
    }

    void FullScreenBar_MouseLeave(object sender, MouseEventArgs e)
    {
        if (e.GetPosition(ScreenHost).Y > 2) FullScreenBar.Visibility = Visibility.Collapsed;
    }

    void ScreenHost_SizeChanged(object sender, SizeChangedEventArgs e) => ScheduleResize();
    void FollowWindowSize_Changed(object sender, RoutedEventArgs e) => ScheduleResize();

    void ScheduleResize()
    {
        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    /// <summary>以畫面區域的實際像素大小要求 Pi 改解析度，讓畫面 1:1 不縮放。</summary>
    void ApplyWindowSizeToPi()
    {
        if (_client == null || FollowWindowSize.IsChecked != true || WindowState == WindowState.Minimized) return;
        if (PresentationSource.FromVisual(this)?.CompositionTarget is not { } target) return;
        var m = target.TransformToDevice;
        int w = (int)Math.Round(ScreenHost.ActualWidth * m.M11);
        int h = (int)Math.Round(ScreenHost.ActualHeight * m.M22);
        if (w < 320 || h < 240) return;
        _client.RequestDesktopSize(w, h);
    }

    /// <summary>
    /// 第一次連線詢問是否信任憑證（或 SSH 主機金鑰）並記錄指紋；之後指紋不同就拒絕（同 SSH known_hosts）。
    /// key 是 known_hosts 裡的鍵，label 是顯示給使用者看的名稱。
    /// </summary>
    bool CheckFingerprint(string key, string fp, string what = "伺服器憑證", string? label = null)
    {
        label ??= key;
        var known = File.Exists(KnownHostsPath)
            ? File.ReadAllLines(KnownHostsPath).Select(l => l.Split(' ', 2)).FirstOrDefault(p => p.Length == 2 && p[0] == key)
            : null;

        if (known != null)
        {
            if (known[1] == fp) return true;
            Dispatcher.Invoke(() => MessageBox.Show(this,
                $"{label} 的{what}指紋和上次記錄的不同，已拒絕連線。\n\n記錄：{known[1]}\n目前：{fp}\n\n" +
                $"如果確定對方換過{what}，請刪除 {KnownHostsPath} 裡「{key}」那一行。",
                $"{what}不符", MessageBoxButton.OK, MessageBoxImage.Warning));
            return false;
        }

        bool trust = Dispatcher.Invoke(() => MessageBox.Show(this,
            $"第一次連線到 {label}。\n\n{what} SHA-256 指紋：\n{fp}\n\n要信任嗎？",
            $"確認{what}", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes);
        if (trust)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(KnownHostsPath)!);
            File.AppendAllLines(KnownHostsPath, [$"{key} {fp}"]);
        }
        return trust;
    }

    // ── 滑鼠 ─────────────────────────────────────────────

    void Screen_MouseMove(object sender, MouseEventArgs e) => SendPointer(e, 0);

    void Screen_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Screen.Focus();
        Screen.CaptureMouse();
        SendPointer(e, 0);
    }

    void Screen_MouseUp(object sender, MouseButtonEventArgs e)
    {
        SendPointer(e, 0);
        if (e.LeftButton == MouseButtonState.Released && e.RightButton == MouseButtonState.Released &&
            e.MiddleButton == MouseButtonState.Released)
            Screen.ReleaseMouseCapture();
    }

    void Screen_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        byte wheel = (byte)(e.Delta > 0 ? 8 : 16); // 按鈕 4 = 上捲、按鈕 5 = 下捲
        SendPointer(e, wheel);
        SendPointer(e, 0);
    }

    void SendPointer(MouseEventArgs e, byte extra)
    {
        if (_client == null || Screen.ActualWidth == 0 || _client.Width == 0) return;
        var p = e.GetPosition(Screen);
        int x = Math.Clamp((int)(p.X * _client.Width / Screen.ActualWidth), 0, _client.Width - 1);
        int y = Math.Clamp((int)(p.Y * _client.Height / Screen.ActualHeight), 0, _client.Height - 1);
        byte mask = (byte)((e.LeftButton == MouseButtonState.Pressed ? 1 : 0) |
                           (e.MiddleButton == MouseButtonState.Pressed ? 2 : 0) |
                           (e.RightButton == MouseButtonState.Pressed ? 4 : 0) | extra);
        _client.SendPointer(x, y, mask);
    }

    // ── 鍵盤（只在畫面取得焦點時轉送）─────────────────────

    /// <summary>視窗或畫面失去焦點時，把還按著的鍵全部放開，避免 Pi 端卡鍵。</summary>
    void Screen_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_client != null)
            foreach (uint sym in _pressed.Values) _client.SendKey(sym, false);
        _pressed.Clear();
    }

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11) // F11 保留給本機切換全螢幕，不送到 Pi
        {
            ToggleFullScreen();
            e.Handled = true;
            return;
        }
        ForwardKey(e, true);
    }

    void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            e.Handled = true;
            return;
        }
        ForwardKey(e, false);
    }

    void ForwardKey(KeyEventArgs e, bool down)
    {
        if (_client == null || !Screen.IsKeyboardFocused) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        // 放開時送出按下時的同一個 keysym，避免中途放開 Shift 造成 Pi 端按鍵卡住
        if (!down && _pressed.Remove(key, out uint pressedSym))
        {
            _client.SendKey(pressedSym, false);
            e.Handled = true;
            return;
        }

        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        bool caps = Keyboard.IsKeyToggled(Key.CapsLock);
        if (ToKeysym(key, shift, caps) is uint sym)
        {
            if (down) _pressed[key] = sym;
            _client.SendKey(sym, down);
            e.Handled = true;
        }
    }

    /// <summary>
    /// WPF Key 轉 X11 keysym（以美式鍵盤配置為準）。
    /// RFB 要求送出實際產生的字元，所以 Shift／CapsLock 會改變字母與符號的 keysym。
    /// </summary>
    static uint? ToKeysym(Key k, bool shift, bool caps)
    {
        if (k >= Key.A && k <= Key.Z) return (shift ^ caps ? 'A' : 'a') + (uint)(k - Key.A);
        if (k >= Key.D0 && k <= Key.D9) return shift ? ")!@#$%^&*("[k - Key.D0] : '0' + (uint)(k - Key.D0);
        if (k >= Key.NumPad0 && k <= Key.NumPad9) return 0xFFB0 + (uint)(k - Key.NumPad0);
        if (k >= Key.F1 && k <= Key.F12) return 0xFFBE + (uint)(k - Key.F1);
        return k switch
        {
            Key.Space => 0x20,
            Key.Enter => 0xFF0D,
            Key.Back => 0xFF08,
            Key.Tab => 0xFF09,
            Key.Escape => 0xFF1B,
            Key.Delete => 0xFFFF,
            Key.Insert => 0xFF63,
            Key.Home => 0xFF50,
            Key.End => 0xFF57,
            Key.PageUp => 0xFF55,
            Key.PageDown => 0xFF56,
            Key.Left => 0xFF51,
            Key.Up => 0xFF52,
            Key.Right => 0xFF53,
            Key.Down => 0xFF54,
            Key.LeftShift => 0xFFE1,
            Key.RightShift => 0xFFE2,
            Key.LeftCtrl => 0xFFE3,
            Key.RightCtrl => 0xFFE4,
            Key.LeftAlt => 0xFFE9,
            Key.RightAlt => 0xFFEA,
            Key.LWin => 0xFFEB,
            Key.RWin => 0xFFEC,
            Key.CapsLock => 0xFFE5,
            Key.OemMinus => shift ? '_' : '-',
            Key.OemPlus => shift ? '+' : '=',
            Key.OemComma => shift ? '<' : ',',
            Key.OemPeriod => shift ? '>' : '.',
            Key.OemQuestion => shift ? '?' : '/',
            Key.OemSemicolon => shift ? ':' : ';',
            Key.OemQuotes => shift ? '"' : '\'',
            Key.OemOpenBrackets => shift ? '{' : '[',
            Key.OemCloseBrackets => shift ? '}' : ']',
            Key.OemPipe => shift ? '|' : '\\',
            Key.OemTilde => shift ? '~' : '`',
            Key.Multiply => 0xFFAA,
            Key.Add => 0xFFAB,
            Key.Subtract => 0xFFAD,
            Key.Decimal => 0xFFAE,
            Key.Divide => 0xFFAF,
            _ => null,
        };
    }
}
