using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace OmniHost;

/// <summary>快速連線面板（Ctrl+Shift+K）與剛關掉的分頁。</summary>
public partial class MainWindow
{
    // ── 快速連線（Ctrl+Shift+K） ─────────────────────────
    // 遠端畫面分頁的鍵盤由 RDP、終端機元件直接接收，視窗收不到按鍵，所以用系統快速鍵

    const int WM_HOTKEY = 0x0312, QuickHotkeyId = 0x5148, PrevTabHotkeyId = 0x5149, NextTabHotkeyId = 0x514A, FullscreenHotkeyId = 0x514B, TabHotkeyId = 0x5150; // 第 1～9 個分頁是 TabHotkeyId + 1～9
    const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_NOREPEAT = 0x4000;
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    // 一定要指定 Unicode：預設的 Ansi 在英文版 Windows 只準備一半的空間，函式會寫超出去，程式就當掉
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ToUnicodeEx(uint vk, uint scan, byte[] state, [Out] char[] text, int size, uint flags, IntPtr layout);
    [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint thread);

    /// <summary>Ctrl+Alt+數字在這個鍵盤配置會打出字（例如德文鍵盤的 { [ ] }）：不能拿來當快速鍵。</summary>
    internal static bool Types(uint vk, IntPtr layout)
    {
        var state = new byte[256];
        state[0x11] = state[0xA2] = state[0x12] = state[0xA5] = 0x80; // Ctrl、左 Ctrl、Alt、右 Alt
        return ToUnicodeEx(vk, 0, state, new char[8], 8, 4 /* 不影響鍵盤狀態 */, layout) != 0;
    }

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
        foreach (var t in tabs.Where(t => t.View is not (null or SshView { TailPath: not null })))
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
        Func<FrameworkElement> Icon(ServerProfile p, bool files = false) => () =>
        {
            var (glyph, brushKey) = TabKind(p, files);
            return MenuIcon.Of(glyph, 18, (Brush)FindResource(brushKey));
        };
        var switchable = _tabs.Where(t => t != _home && t != _active && t.View != null && Match(t.Title.Text, t.View.Profile.Address, t.View.Profile.Group)).ToList();
        foreach (var t in switchable)
            list.Add(new QuickItem(t.Title.Text, t.View!.Profile.Address, L.T("切換到分頁"), t.View.Profile.ColorBrush, Icon(t.View.Profile, t.View is SftpView), () => SelectTab(t)));
        foreach (var c in Reopenable().Where(c => Match(c.Profile.DisplayName, c.Profile.Address)).Take(3))
            list.Add(new QuickItem(TabTitle(c.Profile, c.Files), c.Profile.Address, L.T("重新開啟"), c.Profile.ColorBrush, Icon(c.Profile, c.Files), () => ReopenClosed(c)));
        // 開著的 SSH 選了就再開一個分頁；VNC、RDP 一台只開一個，已經列在「切換到分頁」的不再列一次
        foreach (var s in _servers.Where(s => Match(s.DisplayName, s.Address, s.Group) && (s.IsSsh || !switchable.Any(t => t.View!.Profile == s)))
                                  .OrderByDescending(s => s.LastConnected ?? DateTime.MinValue))
        {
            var open = s.IsSsh ? OpenTerminal(s) : null;
            bool current = !s.IsSsh && _active.View is { State: not SessionState.Ended } v && v.Profile == s;
            list.Add(new QuickItem(s.DisplayName, s.Address, open != null ? L.T("再開一個分頁") : current ? L.T("目前的分頁") : s.KindText, s.ColorBrush, Icon(s),
                                   () => { if (open != null && _tabs.Contains(open)) OpenAnother(open); else ConnectServer(s); }));
        }
        foreach (var d in DirectTargets(q))
            list.Add(new QuickItem(L.F($"直接連線到 {d.Address}"), L.T("不儲存到伺服器清單"), d.KindText, null, Icon(d), () => _ = ConnectToAsync(d)));
        QuickHint.Visibility = QuickBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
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
}
