using System.Runtime.InteropServices;
using System.Windows;

namespace OmniHost;

/// <summary>鎖定：閒置自動鎖定，用 Windows Hello 解鎖。</summary>
public partial class MainWindow
{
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
            MessageBox.Show(DialogOwner, HelloResultText(available), "Windows Hello", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SaveSettings();
    }

    // ── 啟動時用 Windows Hello 解鎖 ───────────────────────

    bool _locked;
    Guid? _pendingConnect; // 鎖定時從工作列跳躍清單要求的連線，解鎖後再連

    void Lock()
    {
        _locked = true;
        if (_trayMenu != null) _trayMenu.IsOpen = false; // 上面有伺服器名稱
        _settings?.CloseNow(); // 連同它打開的對話框；鎖定時不能從設定關掉解鎖
        LockScreen.Visibility = Visibility.Visible;
        HomePage.IsEnabled = SettingsButton.IsEnabled = TabStrip.IsEnabled = false; // 鎖定時不能操作首頁、切換分頁，也不能從設定關掉解鎖
        foreach (var t in _tabs) t.Window?.Hide(); // 獨立視窗的遠端畫面也不能露出
        CloseViewers();
    }

    /// <summary>關掉顯示檔案內容、終端機記錄和伺服器名稱的視窗，鎖定時不能露出；確認視窗當成按了取消。</summary>
    static void CloseViewers()
    {
        foreach (var d in Application.Current.Windows.OfType<Window>().Where(d => d is FileDiffDialog or FolderDiffDialog or FindFilesDialog or LogSearchDialog or ConfirmDialog).ToList()) d.Close();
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

    /// <summary>設定視窗的開關：打開或關閉都要先通過 Windows Hello 驗證，通過後立刻存檔。</summary>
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
                MessageBox.Show(DialogOwner, HelloResultText(available), "Windows Hello", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        int result = await VerifyHelloAsync(want ? L.T("開啟啟動時解鎖") : L.T("關閉啟動時解鎖"));
        if (result != WindowsHello.Verified)
        {
            if (result != WindowsHello.Canceled)
                MessageBox.Show(DialogOwner, HelloResultText(result), "Windows Hello", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        RequireHello.IsChecked = want;
        SaveSettings();
        SetSettingsStatus(want ? L.T("下次啟動時需要用 Windows Hello 解鎖") : L.T("已關閉啟動時解鎖"), DotOk);
    }

    /// <summary>跳出 Windows Hello 驗證視窗；出錯時回傳 -1。</summary>
    async Task<int> VerifyHelloAsync(string message)
    {
        try { return await WindowsHello.VerifyAsync(new System.Windows.Interop.WindowInteropHelper(DialogOwner).Handle, message); }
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
}
