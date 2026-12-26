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

/// <summary>自訂標題列、最大化與全螢幕、標題列收起時的圓鈕。</summary>
public partial class MainWindow
{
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
}
