using System.Windows;

namespace OmniHost;

/// <summary>背景分頁提醒：沒在看的分頁指令執行完或連線中斷時，在分頁標上鈴鐺並跳出 Windows 通知。</summary>
public partial class MainWindow
{
    TrayIcon? _notice; // 只為了跳通知而暫時出現的通知區圖示（沒開「縮到通知區」時）
    Action<string, string, Action>? _showNotice = null; // 測試用：代替真的 Windows 通知

    /// <summary>使用者正看著這個分頁：在前景的視窗裡，而且是目前的分頁。</summary>
    bool IsWatched(Tab tab) => !_locked && (tab.Window is { } win ? win.IsActive : _active == tab && IsActive);

    void Alert(Tab tab, string text)
    {
        if (!TabAlerts.IsChecked || !_tabs.Contains(tab) || IsWatched(tab)) return;
        if (tab.Window == null && _active != tab)
        {
            tab.AlertText = text;
            tab.Bell!.Visibility = Visibility.Visible;
        }
        void Open()
        {
            ShowFromTray();
            if (_tabs.Contains(tab)) SelectTab(tab);
        }
        ShowNotice(tab.Title.Text, text, Open);
    }

    /// <summary>跳出 Windows 通知；open：使用者按了通知。</summary>
    void ShowNotice(string title, string text, Action open)
    {
        if (_locked) (title, text) = ("OmniHost", L.T("有新的提醒，解鎖後再查看。")); // 不露出伺服器名稱
        if (_showNotice != null) { _showNotice(title, text, open); return; }
        var icon = _tray;
        if (icon == null)
        {
            icon = _notice ??= NewTrayIcon();
            icon.Visible = true;
        }
        icon.Notify(title, text, open);
    }

    static void ClearAlert(Tab tab)
    {
        tab.AlertText = "";
        if (tab.Bell != null) tab.Bell.Visibility = Visibility.Collapsed;
    }

    /// <summary>回到視窗後，只為通知而出現的圖示就收掉。</summary>
    void RemoveNotice()
    {
        _notice?.Dispose();
        _notice = null;
    }

    void AlertWhenCommandEnds(Tab tab, SshView ssh) => ssh.CommandFinished += time =>
        Alert(tab, L.F($"指令執行完了，花了 {ConnectionLogDialog.Duration(time.TotalSeconds)}"));

    void TabAlerts_Click(object sender, RoutedEventArgs e)
    {
        if (!TabAlerts.IsChecked) foreach (var t in _tabs) ClearAlert(t);
        SaveSettings();
    }
}
