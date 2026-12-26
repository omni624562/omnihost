using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace OmniHost;

/// <summary>
/// 從主視窗拖出來的分頁：一個視窗放一個連線。分頁本身仍由主視窗管理（重新連線、鎖定、關閉），
/// 這裡只負責顯示畫面與標題列，按鈕交給主視窗處理。
/// </summary>
public partial class DetachedWindow : Window
{
    ISessionView? _view;
    bool _dismissed;

    /// <summary>標題列按鈕的動作，由主視窗在放入分頁時設定。</summary>
    public Action PutBack = () => { }, CloseTab = () => { }, SendCtrlAltDel = () => { };
    public Action<bool> Screenshot = _ => { };

    public DetachedWindow(ResourceDictionary mainWindowStyles)
    {
        Resources.MergedDictionaries.Add(mainWindowStyles);
        InitializeComponent();
    }

    public void SetContent(FrameworkElement content, ISessionView view, string glyph, Brush glyphBrush)
    {
        _view = view;
        KindIcon.Text = glyph;
        KindIcon.Foreground = glyphBrush;
        // 遠端畫面用深色標題列，檔案跟著系統主題（與主視窗相同）
        TitleBar.Resources.MergedDictionaries.Clear();
        if (view is SftpView) TitleBar.SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseAltBrush");
        else
        {
            TitleBar.Background = MainWindow.DarkTitleBack;
            TitleBar.Resources.MergedDictionaries.Add(MainWindow.DarkTitleBrushes);
        }
        Host.Children.Add(content);
        UpdateEdge();
    }

    /// <summary>取出內容（放回分頁，或重新連線時換成新的），視窗先留著。</summary>
    public void ReleaseContent()
    {
        foreach (FrameworkElement c in Host.Children) c.Margin = new Thickness(0);
        Host.Children.Clear();
        _view = null;
    }

    /// <summary>名稱、顏色標籤、連線狀態改變時更新標題列。</summary>
    public void Refresh(string title, Brush state)
    {
        TitleText.Text = title;
        Title = title + " - OmniHost";
        Dot.Fill = state;
        ColorTag.Background = _view?.Profile.ColorBrush;
        ColorTag.Visibility = ColorTag.Background != null ? Visibility.Visible : Visibility.Collapsed;
        ScreenshotButton.Visibility = _view is VncView or RdpView && _view.State == SessionState.Connected ? Visibility.Visible : Visibility.Collapsed;
        CadButton.Visibility = _view != null && MainWindow.IsViewOnly(_view.Profile) ? Visibility.Collapsed : ScreenshotButton.Visibility;
        UpdateEdge();
    }

    public void BringUp()
    {
        if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
        Activate();
        _view?.FocusScreen();
    }

    /// <summary>主視窗已經處理好分頁，直接關掉視窗。</summary>
    public void Dismiss()
    {
        _dismissed = true;
        Close();
    }

    void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_dismissed) return;
        e.Cancel = true; // 由主視窗中斷連線，再回頭關這個視窗；關閉過程中不能再關一次，所以排到後面
        Dispatcher.BeginInvoke(CloseTab);
    }

    void PutBack_Click(object sender, RoutedEventArgs e) => PutBack();
    void Cad_Click(object sender, RoutedEventArgs e) => SendCtrlAltDel();
    void Close_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);
    void Minimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    void Maximize_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    void Screenshot_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            FontFamily = SystemFonts.MessageFontFamily, FontSize = SystemFonts.MessageFontSize,
            PlacementTarget = ScreenshotButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        var copy = new MenuItem { Header = L.T("複製到剪貼簿") };
        copy.Click += (_, _) => Screenshot(false);
        var save = new MenuItem { Header = L.T("存成圖檔…") };
        save.Click += (_, _) => Screenshot(true);
        menu.Items.Add(copy);
        menu.Items.Add(save);
        menu.IsOpen = true;
    }

    void Window_StateChanged(object? sender, EventArgs e)
    {
        bool max = WindowState == WindowState.Maximized;
        MaximizeButton.Content = max ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = max ? L.T("還原") : L.T("最大化");
        AutomationProperties.SetName(MaximizeButton, max ? L.T("還原") : L.T("最大化"));
        Root.Margin = new Thickness(max ? MainWindow.MaximizedInset(this) : 0);
        UpdateEdge();
    }

    /// <summary>RDP、SSH 的畫面是 Win32 子視窗，會擋住調整大小的邊框，一般大小時左、右、下留出邊框寬度（與主視窗相同）。</summary>
    void UpdateEdge()
    {
        bool edge = WindowState != WindowState.Maximized && _view is RdpView or SshView;
        foreach (FrameworkElement c in Host.Children) c.Margin = edge ? new Thickness(6, 0, 6, 6) : new Thickness(0);
        Host.Background = _view is SshView ssh ? new SolidColorBrush(ssh.TerminalColor) : _view is SftpView ? null : Brushes.Black;
    }

    // VNC 的按鍵由視窗轉交；RDP、終端機自己接收
    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_view is SftpView && e.Key == Key.W && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; Close(); return; }
        (_view as VncView)?.HandleKey(e, true);
    }
    void Window_PreviewKeyUp(object sender, KeyEventArgs e) => (_view as VncView)?.HandleKey(e, false);
}
