using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace OmniHost;

/// <summary>首頁的伺服器與 tunnel 清單：線上狀態、排序、群組、搜尋、拖放、新增與編輯。</summary>
public partial class MainWindow
{
    // ── 磚上的線上狀態 ─────────────────────────────

    readonly System.Windows.Threading.DispatcherTimer _onlineTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    bool _checkingOnline;
    DateTime _checkedOnline;

    /// <summary>看得到首頁的磚才檢查；看不到時不必一直 ping，也不必啟動 PowerShell 查虛擬機。</summary>
    bool TilesShown => _active == _home && IsVisible && WindowState != WindowState.Minimized;

    /// <summary>回到首頁：太久沒檢查就馬上查一次，不等下一輪。</summary>
    void CheckOnlineOnReturn()
    {
        if (TilesShown && DateTime.UtcNow - _checkedOnline >= _onlineTimer.Interval) _ = CheckOnlineAsync();
    }

    /// <summary>
    /// 檢查直接連線的伺服器是否在線上：先 ping，沒回應（例如 Windows 預設擋 ping）再試連接埠。
    /// 能 ping 就不碰連接埠，避免在 SSH 伺服器的登入紀錄留下大量連線（也避免被 fail2ban 誤判）。
    /// 經由 tunnel 的伺服器不檢查。
    /// </summary>
    async Task CheckOnlineAsync()
    {
        if (_checkingOnline) return;
        _checkingOnline = true;
        _checkedOnline = DateTime.UtcNow;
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
        bool empty = _servers.Count == 0 && q.Length == 0; // 只顯示引導：裡面已經有「新增伺服器」，也沒有東西可以排序或搜尋
        var shown = empty ? [] : q.Length == 0 ? GroupedCards(sorted)
            : sorted.Where(s => s.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
                               || s.Address.Contains(q, StringComparison.OrdinalIgnoreCase)
                               || s.KindText.Contains(q, StringComparison.OrdinalIgnoreCase)
                               || s.Group.Contains(q, StringComparison.OrdinalIgnoreCase)
                               || s.Note.Contains(q, StringComparison.OrdinalIgnoreCase)).Cast<object>().ToList();
        Sync(_serverCards, shown);
        // 已經依最近連線排序時，最上面本來就是最近的，不重複列
        var recent = !ShowRecent.IsChecked || q.Length > 0 || _sort == "recent" ? []
            : _servers.Where(s => s.LastConnected != null).OrderByDescending(s => s.LastConnected).Take(5).Cast<object>().ToList();
        Sync(_recentCards, recent);
        RecentSection.Visibility = recent.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshSets(q.Length > 0);
        Sync(_tunnelCards, _tunnels.Cast<object>().Append(AddTunnelItem.Instance).ToList());
        NoMatch.Visibility = q.Length > 0 && shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyHome.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        SortButton.Visibility = ViewButton.Visibility = SearchArea.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        int online = _servers.Count(s => s.Online == true);
        // 搜尋中：寫出按 Enter 會連到哪一台（第一台符合的），免得連錯
        OverviewButton.Visibility = _servers.Any(s => s.Kind == ServerKind.Ssh) ? Visibility.Visible : Visibility.Collapsed;
        ServerSummary.Text = _servers.Count == 0 ? ""
            : q.Length > 0 ? (shown.FirstOrDefault() is ServerProfile first ? L.F($"符合 {shown.Count} 台 · 按 Enter 連線「{first.DisplayName}」") : "")
            : L.F($"{_servers.Count} 台") + (_servers.Any(s => s.Online != null) ? L.F($" · {online} 台線上") : "");
        // 沒有跳板主機時整區縮成一行「新增跳板主機」；搜尋中不顯示（不然看起來像搜尋結果）
        TunnelSection.Visibility = _tunnels.Count > 0 && q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        TunnelAddLink.Visibility = _tunnels.Count > 0 || q.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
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

    void ShowRecent_Click(object sender, RoutedEventArgs e) => RefreshServers();

    // ── 磚／清單 ─────────────────────────────────────────

    bool _listView;

    void ViewButton_Click(object sender, RoutedEventArgs e) => SetListView(!_listView);

    void SetListView(bool list)
    {
        _listView = list;
        foreach (var (type, row) in new[] { (typeof(ServerProfile), "ServerRow"), (typeof(AddServerItem), "AddServerRow") })
            if (list) ServerList.Resources[new DataTemplateKey(type)] = FindResource(row);
            else ServerList.Resources.Remove(new DataTemplateKey(type));
        ServerList.ItemsSource = null; // 換範本要重建項目
        ServerList.ItemsSource = _serverCards;
        // 按鈕顯示按了會變成哪一種
        string tip = list ? L.T("改用磚顯示") : L.T("改用清單顯示");
        ViewButton.Content = list ? "\uECA5" : "\uE8FD";
        ViewButton.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(ViewButton, tip);
    }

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
    /// 放在別的磚上：放到那塊磚的前面（放在右半邊就放到後面；清單是下半邊），並移進那塊磚的群組；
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
                at = order.IndexOf(t) + ((_listView ? e.GetPosition(target).Y > target.ActualHeight / 2 : e.GetPosition(target).X > target.ActualWidth / 2) ? 1 : 0);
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
            // SSH 可開多個分頁，多於一個時寫出數量；點磚會切到開著的終端機（要再開一個用磚或分頁的選單）
            static string Part(string name, int n) => n == 0 ? "" : n == 1 ? name : $"{name} ×{n}";
            var parts = new[] { Part(s.KindText, live.Count(v => v is not SftpView)), Part("SFTP", live.Count(v => v is SftpView)) }.Where(x => x.Length > 0);
            s.TileText = L.T("已連線 · ") + string.Join(" + ", parts);
        }
        else if (views.Any(v => v.State == SessionState.Connecting)) (s.TileStatus, s.TileText) = ("Connecting", L.T("連線中…"));
        // 出錯中斷才用紅色；自己登出、正常結束的不算錯誤
        else if (views.Any(v => v.EndedWithError)) (s.TileStatus, s.TileText) = ("Ended", L.T("連線中斷 · 按一下重新連線"));
        else if (views.Count > 0) (s.TileStatus, s.TileText) = ("", L.T("已結束 · 按一下重新連線"));
        else if (s.Booting) (s.TileStatus, s.TileText) = ("Connecting", L.T("開機中，完成後自動連線"));
        else (s.TileStatus, s.TileText) = ("", "");
    }

    readonly System.Collections.ObjectModel.ObservableCollection<object> _serverCards = [];
    readonly System.Collections.ObjectModel.ObservableCollection<object> _recentCards = [];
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
            ShowTabName(t);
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
            ShowTabName(t); // 開著的分頁跟著改名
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

    void ServerFiles_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ServerProfile p) _ = ConnectToAsync(p, files: true);
    }

    void ServerConnect_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ServerProfile p) ConnectServer(p);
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
}
