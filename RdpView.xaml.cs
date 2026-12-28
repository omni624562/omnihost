using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace OmniHost;

/// <summary>
/// 一個 RDP 連線分頁：內嵌 Windows 內建的遠端桌面元件（mstscax.dll，MsRdpClient9NotSafeForScripting），
/// 必要時經由 SSH tunnel。元件以 IDispatch 晚期繫結操作，不需另外產生 interop 組件。
/// </summary>
public partial class RdpView : UserControl, ISessionView
{
    /// <summary>承載 RDP ActiveX 的 WinForms AxHost（CLSID 為 version 10 元件）。</summary>
    sealed class RdpAxHost() : System.Windows.Forms.AxHost("8b918b82-7985-4c24-89df-c33ad2bbfbcd")
    {
        public object? Ocx => GetOcx();
    }

    /// <summary>設定明文密碼的介面（只用到第一個方法 put_ClearTextPassword）。</summary>
    [ComImport, Guid("C1E6743A-41C1-4A74-832A-0DD06C1C7A0E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMsTscNonScriptable
    {
        void PutClearTextPassword([MarshalAs(UnmanagedType.BStr)] string password);
    }

    /// <summary>
    /// 關掉元件自己的「認證無效」Windows 視窗：IMsRdpClientNonScriptable5.put_AllowPromptingForCredentials
    /// （vtable 第 63 格，取自 mstscax.dll 型別庫）。在那個視窗打的密碼 OmniHost 讀不到也記不住，
    /// 所以改成直接中斷，由 OmniHost 自己重問。
    /// </summary>
    static void DisallowCredentialPrompt(object ocx)
    {
        IntPtr unk = Marshal.GetIUnknownForObject(ocx);
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unk, in NonScriptable5Iid, out IntPtr p));
            try
            {
                var put = Marshal.GetDelegateForFunctionPointer<PutBool>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(p), 63 * IntPtr.Size));
                Marshal.ThrowExceptionForHR(put(p, 0)); // VARIANT_FALSE
            }
            finally { Marshal.Release(p); }
        }
        finally { Marshal.Release(unk); }
    }
    static readonly Guid NonScriptable5Iid = new("4F6996D5-D7B1-412C-B0FF-063718566907");
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int PutBool(IntPtr self, short value);
    /// <summary>
    /// 送出 Ctrl+Alt+Del 到遠端。本機按 Ctrl+Alt+Del 會被 Windows 攔下來，遠端桌面元件的做法是
    /// 把 Ctrl+Alt+End 轉成 Ctrl+Alt+Del 送給遠端；這裡就把鍵盤焦點交給元件裡接收鍵盤的視窗
    /// （IHWindowClass），再模擬按下 Ctrl+Alt+End，跟使用者自己按的效果一樣。
    /// 主視窗不在最前面、或焦點沒交過去時就不送，免得按鍵跑到別的程式。
    /// </summary>
    public async void SendCtrlAltDel()
    {
        if (State != SessionState.Connected || _ax == null) return;
        await Task.Delay(100); // 等選單關好、WPF 把焦點還回主視窗後再接手
        if (State != SessionState.Connected || _ax == null) return;
        IntPtr ih = FindChildWindow(_ax.Handle, "IHWindowClass");
        if (ih == IntPtr.Zero) return;
        SetFocus(ih);
        if (GetFocus() != ih || GetAncestor(ih, 2 /* GA_ROOT */) != GetForegroundWindow()) return;
        Input[] keys =
        [
            Key(0x11, 0x1D, false, false), Key(0x12, 0x38, false, false), Key(0x23, 0x4F, true, false), // 按下 Ctrl、Alt、End
            Key(0x23, 0x4F, true, true), Key(0x12, 0x38, false, true), Key(0x11, 0x1D, false, true),    // 放開 End、Alt、Ctrl
        ];
        SendInput(keys.Length, keys, Marshal.SizeOf<Input>());
    }

    static Input Key(ushort vk, ushort scan, bool extended, bool up) => new()
    {
        Type = 1, // INPUT_KEYBOARD
        U = new InputUnion { Ki = new KeybdInput { Vk = vk, Scan = scan, Flags = (extended ? 1u : 0) | (up ? 2u : 0) } }, // EXTENDEDKEY、KEYUP
    };

    static IntPtr FindChildWindow(IntPtr parent, string className)
    {
        IntPtr found = IntPtr.Zero;
        var name = new System.Text.StringBuilder(64);
        EnumChildWindows(parent, (h, _) =>
        {
            name.Clear();
            GetClassName(h, name, name.Capacity);
            if (name.ToString() != className) return true;
            found = h;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    [StructLayout(LayoutKind.Sequential)] struct Input { public uint Type; public InputUnion U; }
    [StructLayout(LayoutKind.Explicit)] struct InputUnion { [FieldOffset(0)] public MouseInput Mi; [FieldOffset(0)] public KeybdInput Ki; }
    [StructLayout(LayoutKind.Sequential)] struct MouseInput { public int Dx, Dy; public uint Data, Flags, Time; public IntPtr Extra; } // 只為了讓結構大小正確
    [StructLayout(LayoutKind.Sequential)] struct KeybdInput { public ushort Vk, Scan; public uint Flags, Time; public IntPtr Extra; }
    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] static extern uint SendInput(int count, Input[] inputs, int size);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int max);
    [DllImport("user32.dll")] static extern IntPtr SetFocus(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetFocus();
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, int flags);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

    // 中斷原因：0x807 = 登入失敗（帳號或密碼錯誤）、0xA07 = 帳號不存在
    const int ReasonLogonFailed = 0x807, ReasonNoSuchUser = 0xA07;
    bool _loggedIn;
    /// <summary>登入前因帳號或密碼錯誤而中斷；主視窗會刪掉存著的密碼並重問。</summary>
    public bool LogonFailed { get; private set; }

    // IMsTscAxEvents（來源介面）與用到的事件 DispId，取自 mstscax.dll 型別庫
    static readonly Guid EventsIid = new("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");
    const int DispLoginComplete = 3, DispDisconnected = 4, DispFatalError = 10, DispRemoteDesktopSizeChange = 12;

    public ServerProfile Profile { get; }
    public TunnelProfile? Tunnel { get; }
    public SessionState State { get; private set; } = SessionState.Connecting;
    public string Detail { get; private set; } = "";
    public string ShortDetail { get; private set; } = "";

    public event Action? Changed;
    public event Action? LoggedIn;
    public event Action? CloseRequested;
    public event Action? ReconnectRequested;

    public Func<bool> FollowWindowSize { get; init; } = () => true;

    RdpAxHost? _ax;
    TunnelLease? _lease;
    bool _closing;
    TaskCompletionSource<string?>? _ended; // 結果：null = 正常結束，否則為錯誤說明
    int _remoteW, _remoteH, _requestedW, _requestedH;
    readonly System.Windows.Threading.DispatcherTimer _resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    public RdpView(ServerProfile profile, TunnelProfile? tunnel)
    {
        InitializeComponent();
        Profile = profile;
        Tunnel = tunnel;
        _ax = new RdpAxHost();
        Host.Child = _ax;
        _resizeTimer.Tick += (_, _) => { _resizeTimer.Stop(); ApplySizeToRemote(); };
    }

    public async Task RunAsync(string password, TunnelManager tunnels)
    {
        string? error = null;
        _ended = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            string host = Profile.Host;
            int port = Profile.Port;
            if (Tunnel != null)
            {
                _lease = await tunnels.ForwardAsync(Tunnel, host, port, CancellationToken.None);
                (host, port) = ("127.0.0.1", _lease.LocalPort);
            }
            if (_closing) return;

            await WaitForControlAsync(); // ActiveX 要等視窗建立後才能設定
            if (_closing || _ax?.Ocx is not { } ocx) return;
            dynamic rdp = ocx;
            HookEvents(ocx);

            rdp.Server = host;
            rdp.AdvancedSettings9.RDPPort = port;
            // 網域帳號可填「網域\帳號」
            string user = Profile.User;
            int slash = user.IndexOf('\\');
            if (slash > 0) { rdp.Domain = user[..slash]; user = user[(slash + 1)..]; }
            rdp.UserName = user;
            ((IMsTscNonScriptable)ocx).PutClearTextPassword(password);
            DisallowCredentialPrompt(ocx);

            var (w, h) = TargetSize();
            rdp.DesktopWidth = w;
            rdp.DesktopHeight = h;
            rdp.ColorDepth = 32;
            _requestedW = w; _requestedH = h;

            dynamic adv = rdp.AdvancedSettings9;
            adv.EnableCredSspSupport = true;         // 網路層級驗證（NLA）
            adv.AuthenticationLevel = 2;             // 伺服器驗證失敗時由元件詢問
            adv.RedirectClipboard = Profile.RdpClipboard;
            adv.RedirectDrives = Profile.RdpDrives;
            adv.EnableAutoReconnect = true;
            adv.SmartSizing = !FollowsSize;
            adv.ContainerHandledFullScreen = 1;      // 全螢幕由容器處理，本程式不處理 → 快速鍵按了也不會進入全螢幕
            rdp.SecuredSettings3.AudioRedirectionMode = Profile.RdpAudio ? 0 : 2; // 0 = 本機播放，2 = 不播放

            ShortDetail = Tunnel == null ? L.T("連線中…") : L.F($"經由 {Tunnel.DisplayName} 連線中…");
            Changed?.Invoke();
            rdp.Connect();
            error = await _ended.Task;
            if (error != null && !_loggedIn && !LogonFailed && _lease is { } lease) error = await lease.ExplainAsync(error);
        }
        catch (Exception ex)
        {
            error = ex is OperationCanceledException ? null : ex.Message;
        }
        finally
        {
            Cleanup();
            if (!_closing)
            {
                State = SessionState.Ended;
                EndedWithError = error != null;
                EndError = error;
                ShowOverlay(error == null ? L.T("連線已結束") : L.T("連線中斷"), error ?? Profile.Address);
                Changed?.Invoke();
            }
        }
    }

    Task WaitForControlAsync()
    {
        if (_ax is { Created: true }) return Task.CompletedTask;
        var tcs = new TaskCompletionSource();
        void Done()
        {
            try { _ax?.CreateControl(); } catch (Exception e) { tcs.TrySetException(e); return; }
            tcs.TrySetResult();
        }
        if (Host.IsLoaded) Done();
        else Host.Loaded += (_, _) => Done();
        return tcs.Task;
    }

    void HookEvents(object ocx)
    {
        ComEventsHelper.Combine(ocx, EventsIid, DispLoginComplete, new Action(OnLoginComplete));
        ComEventsHelper.Combine(ocx, EventsIid, DispDisconnected, new Action<int>(OnDisconnected));
        ComEventsHelper.Combine(ocx, EventsIid, DispFatalError, new Action<int>(code => _ended?.TrySetResult(L.F($"遠端桌面元件發生錯誤（代碼 {code}）"))));
        ComEventsHelper.Combine(ocx, EventsIid, DispRemoteDesktopSizeChange, new Action<int, int>((w, h) => { _remoteW = w; _remoteH = h; UpdateDetail(); ScheduleResize(); }));
    }

    void OnLoginComplete()
    {
        State = SessionState.Connected;
        _loggedIn = true;
        LoggedIn?.Invoke();
        if (_remoteW == 0) (_remoteW, _remoteH) = (_requestedW, _requestedH);
        UpdateDetail();
        ScheduleResize();
    }

    void OnDisconnected(int reason)
    {
        // 1 = 本機中斷、2 = 遠端使用者登出或中斷、3 = 伺服器中斷：視為正常結束
        string? error = null;
        if (!_loggedIn && reason is ReasonLogonFailed or ReasonNoSuchUser)
        {
            LogonFailed = true;
            error = L.T("帳號或密碼錯誤");
        }
        else if (reason is not (1 or 2 or 3) && _ax?.Ocx is { } ocx)
        {
            // 元件給的說明是英文長文，收在「詳細資訊」裡；常見的原因改用簡短中文說明
            string? raw = null;
            try
            {
                dynamic rdp = ocx;
                raw = (string)rdp.GetErrorDescription((uint)reason, (uint)rdp.ExtendedDisconnectReason);
            }
            catch (Exception) { }
            _errorDetail = string.IsNullOrWhiteSpace(raw) ? null : raw.Trim() + L.F($"\n（代碼 {reason}）");
            error = reason switch
            {
                260 or 520 => L.T("找不到遠端電腦，請確認主機名稱是否正確。"),
                264 or 516 => L.T("連不上遠端電腦。它可能還沒開機、正在開機，或沒有開啟遠端桌面。"),
                2308 => L.T("與遠端電腦的連線中斷了（網路斷線，或遠端電腦關機、重新開機）。"),
                _ => _errorDetail == null ? L.F($"連線中斷（代碼 {reason}）") : L.T("遠端桌面連線中斷。"),
            };
        }
        _ended?.TrySetResult(error);
    }

    string? _errorDetail;
    string _endText = "";

    public bool EndedWithError { get; private set; }
    public string? EndError { get; private set; }
    /// <summary>這次連線曾經登入成功過。</summary>
    public bool EverLoggedIn => _loggedIn;
    public void ShowRetry(string text) => OverlayText.Text = _endText + "\n" + text;

    void DetailToggle_Click(object sender, RoutedEventArgs e)
    {
        bool show = OverlayDetail.Visibility != Visibility.Visible;
        OverlayDetail.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        DetailToggle.Content = show ? L.T("隱藏詳細資訊") : L.T("顯示詳細資訊");
    }

    void UpdateDetail()
    {
        Detail = Profile.Address + (Tunnel != null ? L.F($"（經由 {Tunnel.DisplayName}）") : "") +
                 $" · RDP · {_remoteW}×{_remoteH}";
        ShortDetail = $"RDP · {_remoteW}×{_remoteH}" + (Tunnel != null ? L.F($" · 經由 {Tunnel.DisplayName}") : "");
        Changed?.Invoke();
    }

    public void Close()
    {
        _closing = true;
        _ended?.TrySetResult(null);
        Cleanup();
    }

    void Cleanup()
    {
        _resizeTimer.Stop();
        if (_ax != null)
        {
            try
            {
                if (_ax.Ocx is { } ocx && State == SessionState.Connected) ((dynamic)ocx).Disconnect();
            }
            catch (Exception) { }
            Host.Child = null;
            _ax.Dispose();
            _ax = null;
        }
        _lease?.Dispose();
        _lease = null;
    }

    void ShowOverlay(string title, string text)
    {
        Host.Visibility = Visibility.Collapsed; // Win32 視窗會蓋住 WPF，先藏起來
        OverlayLook.Apply(OverlayIcon, title);
        OverlayTitle.Text = title;
        OverlayText.Text = _endText = text;
        OverlayDetail.Text = _errorDetail ?? "";
        OverlayDetail.Visibility = Visibility.Collapsed;
        DetailToggle.Content = L.T("顯示詳細資訊");
        DetailToggle.Visibility = _errorDetail != null ? Visibility.Visible : Visibility.Collapsed;
        Overlay.Visibility = Visibility.Visible;
    }

    void Reconnect_Click(object sender, RoutedEventArgs e) => ReconnectRequested?.Invoke();
    void CloseTab_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    public void FocusScreen() => _ax?.Focus();

    /// <summary>
    /// 截圖：從螢幕擷取 RDP 元件所在的範圍（元件是 Win32 子視窗，WPF 無法直接繪製它）。
    /// 呼叫前主視窗要先收起蓋在上面的浮出標題列等。
    /// </summary>
    public System.Windows.Media.Imaging.BitmapSource? CaptureScreen()
    {
        if (State != SessionState.Connected || !ScreenHost.IsVisible) return null;
        var m = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice;
        var origin = ScreenHost.PointToScreen(new Point(0, 0));
        int w = (int)Math.Round(ScreenHost.ActualWidth * (m?.M11 ?? 1)), h = (int)Math.Round(ScreenHost.ActualHeight * (m?.M22 ?? 1));
        if (w <= 0 || h <= 0) return null;
        using var bmp = new System.Drawing.Bitmap(w, h);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
            g.CopyFromScreen((int)origin.X, (int)origin.Y, 0, 0, bmp.Size);
        IntPtr hbm = bmp.GetHbitmap();
        try
        {
            var src = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, Int32Rect.Empty,
                System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        finally { DeleteObject(hbm); }
    }
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);

    // ── 解析度跟隨 ───────────────────────────────────────

    void ScreenHost_SizeChanged(object sender, SizeChangedEventArgs e) => ScheduleResize();

    public void ScheduleResize()
    {
        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    /// <summary>分頁的實際像素大小（寬度取偶數，限制在 RDP 允許範圍內）。</summary>
    (int w, int h) TargetSize()
    {
        var m = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice;
        double sx = m?.M11 ?? 1, sy = m?.M22 ?? 1;
        int w = (int)Math.Round(ScreenHost.ActualWidth * sx) & ~1;
        int h = (int)Math.Round(ScreenHost.ActualHeight * sy);
        return (Math.Clamp(w, 640, 8192), Math.Clamp(h, 480, 8192));
    }

    /// <summary>改遠端的解析度來配合視窗：這台的設定和設定視窗的都要開。不跟隨時改為縮放顯示。</summary>
    bool FollowsSize => Profile.RdpFollowSize && FollowWindowSize();

    void ApplySizeToRemote()
    {
        if (State != SessionState.Connected || !IsVisible) return;
        if (Window.GetWindow(this)?.WindowState == WindowState.Minimized || _ax?.Ocx is not { } ocx) return;
        ((dynamic)ocx).AdvancedSettings9.SmartSizing = !FollowsSize; // 連線中也可能改設定
        Host.Width = Host.Height = double.NaN;
        if (!FollowsSize)
        {
            // 照遠端畫面的比例置中，周圍是黑底（元件自己留的邊是白色）
            double scale = Math.Min(ScreenHost.ActualWidth / _remoteW, ScreenHost.ActualHeight / _remoteH);
            (Host.Width, Host.Height) = (_remoteW * scale, _remoteH * scale);
            return;
        }
        var (w, h) = TargetSize();
        if (w == _requestedW && h == _requestedH) return;
        try
        {
            ((dynamic)ocx).UpdateSessionDisplaySettings((uint)w, (uint)h, (uint)w, (uint)h, 0u, 100u, 100u);
            (_requestedW, _requestedH) = (w, h);
        }
        catch (COMException) { /* 遠端不支援動態調整（舊版 Windows），維持原解析度 */ }
    }
}
