using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OmniHost;

/// <summary>
/// 一個 VNC 連線分頁：負責連線（必要時經由 SSH tunnel）、顯示畫面、轉送滑鼠鍵盤、解析度跟隨。
/// 密碼詢問、憑證確認、存檔等由主視窗透過參數與事件處理。
/// </summary>
public partial class VncView : UserControl, ISessionView
{
    public ServerProfile Profile { get; }
    public TunnelProfile? Tunnel { get; }
    public SessionState State { get; private set; } = SessionState.Connecting;
    /// <summary>完整的連線細節（位址、桌面名稱、解析度、編碼），顯示在分頁提示。</summary>
    public string Detail { get; private set; } = "";
    /// <summary>標題列右側的精簡細節（解析度、編碼、經由）。</summary>
    public string ShortDetail { get; private set; } = "";

    /// <summary>狀態或細節改變（主視窗據此更新分頁標籤與工具列）。</summary>
    public event Action? Changed;
    /// <summary>登入成功（主視窗據此儲存密碼、記錄連線時間）。</summary>
    public event Action? LoggedIn;
    public event Action? CloseRequested;
    public event Action? ReconnectRequested;
    /// <summary>收到 Pi 的剪貼簿文字。</summary>
    public event Action<string>? RemoteClipboard;

    /// <summary>目前是否要讓 Pi 解析度跟隨分頁大小（由主視窗的設定提供）。</summary>
    public Func<bool> FollowWindowSize { get; init; } = () => true;

    RfbClient? _client;
    CancellationTokenSource? _cts;
    TunnelLease? _lease;
    bool _closing;
    readonly Dictionary<Key, uint> _pressed = [];

    // 視窗拖曳縮放時會連續觸發，停下 0.5 秒後才要求 Pi 改解析度
    readonly System.Windows.Threading.DispatcherTimer _resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    public VncView(ServerProfile profile, TunnelProfile? tunnel)
    {
        InitializeComponent();
        Profile = profile;
        Tunnel = tunnel;
        _resizeTimer.Tick += (_, _) => { _resizeTimer.Stop(); ApplySizeToPi(); };
        ShowOverlay(tunnel == null ? L.T("連線中…") : L.F($"經由 {tunnel.DisplayName} 連線中…"), profile.Address, buttons: false);
    }

    /// <summary>連線並持續接收畫面，直到斷線或關閉；錯誤會顯示在分頁裡。</summary>
    public async Task RunAsync(string password, TunnelManager tunnels, Func<string, bool> verifyCertificate)
    {
        var client = new RfbClient { VerifyCertificate = verifyCertificate, PreferTight = Profile.PreferTight };
        var cts = new CancellationTokenSource();
        _client = client;
        _cts = cts;
        string? error = null;
        try
        {
            // 經由 tunnel：先連上跳板，VNC 改連本機轉送 Port
            string host = Profile.Host;
            int port = Profile.Port;
            if (Tunnel != null)
            {
                _lease = await tunnels.ForwardAsync(Tunnel, host, port, cts.Token);
                (host, port) = ("127.0.0.1", _lease.LocalPort);
            }
            await Task.Run(() => client.ConnectAsync(host, port, Profile.User, password, cts.Token));
            if (_closing) return;

            LoggedIn?.Invoke();
            StartDisplay(client);
            State = SessionState.Connected;
            Overlay.Visibility = Visibility.Collapsed;
            Changed?.Invoke();
            Screen.Focus();

            await Task.Run(() => client.RunAsync(cts.Token));
        }
        catch (Exception ex)
        {
            error = ex is OperationCanceledException ? null : OverlayLook.Friendly(ex);
            LogonFailed = ex is LoginFailedException;
            if (error != null && State == SessionState.Connecting && ex is not (LoginFailedException or HostKeyRejectedException) && _lease is { } lease) error = await lease.ExplainAsync(error);
        }
        finally
        {
            Cleanup();
            if (!_closing)
            {
                State = SessionState.Ended;
                EndedWithError = error != null;
                EndError = error;
                _endText = error ?? Profile.Address;
                ShowOverlay(error == null ? L.T("連線已結束") : L.T("連線中斷"), _endText, buttons: true);
                Changed?.Invoke();
            }
        }
    }

    /// <summary>使用者關閉分頁：中斷連線，不再顯示結束畫面。</summary>
    public void Close()
    {
        _closing = true;
        Cleanup();
    }

    void Cleanup()
    {
        _resizeTimer.Stop();
        _cts?.Cancel();
        _client?.Dispose();
        _client = null;
        _cts = null;
        _lease?.Dispose(); // 歸還 tunnel；沒有其他使用者時會斷開 SSH
        _lease = null;
        _pressed.Clear();
    }

    void ShowOverlay(string title, string text, bool buttons)
    {
        OverlayLook.Apply(OverlayIcon, title);
        OverlayTitle.Text = title;
        OverlayText.Text = text;
        OverlayButtons.Visibility = buttons ? Visibility.Visible : Visibility.Collapsed;
        Overlay.Visibility = Visibility.Visible;
    }

    public bool EndedWithError { get; private set; }
    public string? EndError { get; private set; }
    /// <summary>帳號或密碼不對而登入失敗。</summary>
    public bool LogonFailed { get; private set; }
    string _endText = "";
    public void ShowRetry(string text) => OverlayText.Text = _endText + "\n" + text;

    /// <summary>截圖：直接用收到的畫面資料，跟遠端像素一樣。</summary>
    public BitmapSource? CaptureScreen()
    {
        if (State != SessionState.Connected || Screen.Source is not BitmapSource b) return null;
        var copy = b.Clone();
        copy.Freeze();
        return copy;
    }

    /// <summary>正在顯示的畫面（分頁縮圖用），畫面更新時會跟著變。</summary>
    public ImageSource? LiveImage => Screen.Source;

    void Reconnect_Click(object sender, RoutedEventArgs e) => ReconnectRequested?.Invoke();
    void CloseTab_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    /// <summary>連上後接上畫面更新、解析度變更等事件。</summary>
    void StartDisplay(RfbClient client)
    {
        WriteableBitmap NewBitmap(int w, int h)
        {
            var b = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
            Screen.Source = b;
            return b;
        }

        string encoding = "";
        void UpdateDetail()
        {
            if (_client != client) return;
            Detail = Profile.Address + (Tunnel != null ? L.F($"（經由 {Tunnel.DisplayName}）") : "") +
                     $" · {client.DesktopName} · {client.Width}×{client.Height}" + (encoding == "" ? "" : $" · {encoding}");
            ShortDetail = $"{client.Width}×{client.Height}" + (encoding == "" ? "" : $" · {encoding}") +
                          (Tunnel != null ? L.F($" · 經由 {Tunnel.DisplayName}") : "");
            Changed?.Invoke();
        }

        var bmp = NewBitmap(client.Width, client.Height);
        UpdateDetail();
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
        client.DesktopResized += (w, h) => Dispatcher.Invoke(() => { bmp = NewBitmap(w, h); UpdateDetail(); });
        client.EncodingChanged += enc => Dispatcher.Invoke(() => { encoding = enc; UpdateDetail(); });
        client.ClipboardReceived += text => Dispatcher.Invoke(() => RemoteClipboard?.Invoke(text));
        client.ResizeSupported += () => Dispatcher.Invoke(ScheduleResize);
        client.ResizeRejected += code => Dispatcher.Invoke(() =>
        {
            if (_client != client) return;
            Detail = ShortDetail = L.F($"Pi 拒絕調整解析度（代碼 {code}），可在設定關掉「解析度跟隨視窗」");
            Changed?.Invoke();
        });
    }

    /// <summary>會影響遠端的動作（滑鼠、鍵盤、剪貼簿、改解析度）都經過這裡；唯讀時是 null，什麼都不送。</summary>
    RfbClient? Control => Profile.ViewOnly ? null : _client;

    /// <summary>唯讀設定改變後：開啟時放開遠端還按著的鍵；關閉時解析度重新跟隨視窗。</summary>
    public void ApplyViewOnly()
    {
        ReleaseKeys();
        if (!Profile.ViewOnly) ScheduleResize();
    }

    public void SendClipboard(string text) => Control?.SendClipboard(text);

    public void FocusScreen() => Screen.Focus();

    // ── 解析度跟隨 ───────────────────────────────────────

    void ScreenHost_SizeChanged(object sender, SizeChangedEventArgs e) => ScheduleResize();

    public void ScheduleResize()
    {
        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    /// <summary>以畫面區域的實際像素大小要求 Pi 改解析度，讓畫面 1:1 不縮放。</summary>
    void ApplySizeToPi()
    {
        if (Control is not { } client || !FollowWindowSize() || !IsVisible) return;
        if (Window.GetWindow(this)?.WindowState == WindowState.Minimized) return;
        if (PresentationSource.FromVisual(this)?.CompositionTarget is not { } target) return;
        var m = target.TransformToDevice;
        int w = (int)Math.Round(ScreenHost.ActualWidth * m.M11);
        int h = (int)Math.Round(ScreenHost.ActualHeight * m.M22);
        if (w < 320 || h < 240) return;
        client.RequestDesktopSize(w, h);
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
        if (Control is not { } client || Screen.ActualWidth == 0 || client.Width == 0) return;
        var p = e.GetPosition(Screen);
        int x = Math.Clamp((int)(p.X * client.Width / Screen.ActualWidth), 0, client.Width - 1);
        int y = Math.Clamp((int)(p.Y * client.Height / Screen.ActualHeight), 0, client.Height - 1);
        byte mask = (byte)((e.LeftButton == MouseButtonState.Pressed ? 1 : 0) |
                           (e.MiddleButton == MouseButtonState.Pressed ? 2 : 0) |
                           (e.RightButton == MouseButtonState.Pressed ? 4 : 0) | extra);
        client.SendPointer(x, y, mask);
    }

    // ── 鍵盤（只在畫面取得焦點時轉送）─────────────────────

    /// <summary>畫面失去焦點（含切換分頁）時，把還按著的鍵全部放開，避免 Pi 端卡鍵。</summary>
    void Screen_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => ReleaseKeys();

    void ReleaseKeys()
    {
        if (_client != null)
            foreach (uint sym in _pressed.Values) _client.SendKey(sym, false);
        _pressed.Clear();
    }

    /// <summary>送出 Ctrl+Alt+Del（本機按這組鍵會被 Windows 攔下來）：依序按下 Control、Alt、Delete 再放開。</summary>
    public void SendCtrlAltDel()
    {
        if (Control is not { } client) return;
        uint[] keys = [0xFFE3, 0xFFE9, 0xFFFF]; // Control_L、Alt_L、Delete
        foreach (var k in keys) client.SendKey(k, true);
        foreach (var k in keys.Reverse()) client.SendKey(k, false);
        FocusScreen();
    }

    /// <summary>主視窗把按鍵交給目前分頁；只有畫面有焦點時才轉送，轉送後標記為已處理。</summary>
    public void HandleKey(KeyEventArgs e, bool down)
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
            e.Handled = true; // 唯讀時也攔下來，按 Tab、方向鍵焦點才不會跑到視窗的按鈕上
            if (Control == null) return;
            if (down) _pressed[key] = sym;
            _client.SendKey(sym, down);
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
