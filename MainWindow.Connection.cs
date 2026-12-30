using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace OmniHost;

/// <summary>連線：建立、自動重連、主機指紋、SSH 金鑰設定，以及喚醒電腦、啟動虛擬機。</summary>
public partial class MainWindow
{
    // ── 連線 ─────────────────────────────────────────────

    /// <summary>
    /// 在新分頁連線到一台伺服器。沒有記住密碼時先詢問。
    /// VNC、RDP 一台只開一個分頁，已開著就切過去；SSH 終端機與檔案分頁可以開多個（有中斷的分頁先重用）。
    /// files = true 時開 SFTP 檔案分頁（SSH 伺服器）。retry：重問密碼時顯示在密碼視窗最上面的說明。
    /// knownPass、attempt：自動重連用（沿用上次的密碼、第幾次重試）。
    /// </summary>
    /// <param name="at">新分頁放在第幾個位置（-1 = 最後）；select = false 時不切換過去。自動重連用。</param>
    /// <param name="window">重新連線時沿用的獨立視窗；沒有開成新分頁就關掉它。</param>
    /// <param name="number">重新連線的是同一台的第幾個分頁（0 = 不是重新連線）：沿用編號，也不去動同一台其他中斷的分頁。</param>
    /// <param name="openPath">檔案分頁：連上後打開的路徑。終端機：連上後即時查看的檔案。</param>
    async Task ConnectToAsync(ServerProfile profile, bool files = false, string? retry = null,
                              string? knownPass = null, int attempt = 0, int at = -1, bool select = true,
                              System.Runtime.CompilerServices.StrongBox<string?>? usedPass = null, DetachedWindow? window = null, int number = 0, string? openPath = null)
    {
        var right = _nextRight;
        _nextRight = null;
        profile.Booting = false; // 自己按了連線，就不用等開機後自動連線
        // 即時查看檔案的分頁另外算：不佔用終端機的編號，也不會被當成這台的終端機
        bool tail = !files && openPath != null;
        var same = _tabs.Where(t => t.View?.Profile == profile && (t.View is SftpView) == files && t.View is SshView { TailPath: not null } == tail).ToList();
        var ended = number > 0 || tail ? null : same.FirstOrDefault(t => t.View!.State == SessionState.Ended);
        if (!profile.IsSsh && same.FirstOrDefault(t => t.View!.State != SessionState.Ended) is { } open) { window?.Dismiss(); SelectTab(open); return; }
        if (ended != null) // 已結束的舊分頁換成新的，放在原本的位置
        {
            if (at < 0) at = _tabs.IndexOf(ended);
            window ??= TakeWindow(ended);
            CloseTab(ended);
        }

        TunnelProfile? tunnel = null;
        if (profile.TunnelId is { } tid && (tunnel = _tunnels.FirstOrDefault(t => t.Id == tid)) == null)
        {
            SetStatus(L.F($"找不到「{profile.DisplayName}」設定的跳板主機，請編輯伺服器重新選擇"), DotError);
            window?.Dismiss();
            return;
        }

        if (files && profile.UsesJumpShell)
        {
            SetStatus(L.F($"「{profile.DisplayName}」：") + SshView.NoFiles, DotError);
            window?.Dismiss();
            return;
        }

        string keyHost = profile.KeyHost;
        int port = profile.Port;
        var account = AccountStore.Find(profile.AccountId);
        bool updateAccount = false;
        // 共用帳號剛登入失敗時（retry）密碼還留著，不能再拿來用，要重新問
        string? pass = knownPass ?? (profile.RememberPassword || account != null && retry == null ? profile.LoadPassword() : null);
        if (pass == null && !profile.UsesKeyFile) // SSH 用金鑰檔登入時不需要密碼
        {
            var dlg = new PasswordDialog((retry != null ? retry + "\n" : "") + L.F($"連線到「{profile.DisplayName}」（{profile.Address}）"),
                                         account != null ? retry == null : profile.RememberPassword, showRemember: !profile.Temporary) { Owner = this };
            if (account != null) dlg.RememberBox.Content = L.F($"把這個密碼存到共用帳號「{account.DisplayName}」（{AccountStore.UsedBy(account).Count} 台使用）");
            if (dlg.ShowDialog() != true) { window?.Dismiss(); return; }
            pass = dlg.Password;
            if (account != null) updateAccount = dlg.Remember;
            else if (!profile.Temporary && profile.RememberPassword != dlg.Remember)
            {
                profile.RememberPassword = dlg.Remember;
                ServerStore.Save(_servers);
            }
        }

        if (usedPass != null) usedPass.Value = pass;

        // 同一台開多個分頁時編號：SSH 77、SSH 77 (2)…
        var used = same.Where(_tabs.Contains).Select(t => t.Number).ToHashSet();
        if (number == 0 || used.Contains(number)) number = Enumerable.Range(1, used.Count + 1).First(i => !used.Contains(i));

        // 依伺服器類型開出 VNC、RDP 或 SSH 分頁
        ISessionView view;
        Func<Task> run;
        if (profile.Kind == ServerKind.Rdp)
        {
            var rdp = new RdpView(profile, tunnel) { FollowWindowSize = () => FollowWindowSize.IsChecked == true };
            view = rdp;
            run = () => rdp.RunAsync(pass!, _tunnelManager);
        }
        else if (files)
        {
            SftpView sftp = null!;
            sftp = new SftpView(profile, tunnel)
            {
                OtherHosts = () => [.. _servers.Where(s => s.HasFiles && s != profile)],
                SideLogin = (p, ask) => SideLogin(p, ask, sftp),
                SidePassphrase = AskKeyPassphrase,
                VerifyHostKey = (key, label, fp) => CheckFingerprint(key, fp, L.T("SSH 主機金鑰"), label),
                AskPassphrase = () => AskKeyPassphrase(profile),
            };
            sftp.ProfileChanged += () => ServerStore.Save(_servers); // 改了常用路徑
            if (openPath != null) _ = sftp.OpenPathAsync(openPath);
            sftp.UploadManyRequested += (paths, folder) => new MultiRunDialog(_servers, _tunnels, _tunnelManager, KnownHostsPath, paths, folder) { Owner = this }.ShowDialog();
            sftp.TailRequested += path => _ = ConnectToAsync(profile, knownPass: pass, at: _tabs.FindIndex(t => t.View == sftp) + 1, openPath: path);
            view = sftp;
            run = () => sftp.RunAsync(pass, _tunnelManager);
        }
        else if (profile.Kind == ServerKind.Ssh)
        {
            var ssh = new SshView(profile, tunnel)
            {
                VerifyHostKey = (key, label, fp) => CheckFingerprint(key, fp, L.T("SSH 主機金鑰"), label),
                AskPassphrase = () => AskKeyPassphrase(profile),
                SessionName = SessionName(number),
                TailPath = openPath,
            };
            view = ssh;
            run = () => ssh.RunAsync(pass, _tunnelManager);
        }
        else
        {
            var vnc = new VncView(profile, tunnel) { FollowWindowSize = () => FollowWindowSize.IsChecked == true };
            vnc.RemoteClipboard += SetLocalClipboard;
            view = vnc;
            run = () => vnc.RunAsync(pass!, _tunnelManager, fp => CheckFingerprint($"{keyHost}:{port}", fp,
                label: tunnel == null ? (profile.Name.Length > 0 ? L.F($"「{profile.Name}」（{profile.Host}:{port}）") : $"{profile.Host}:{port}") : L.F($"{profile.DisplayName}（{profile.Host}:{port}，經由 {tunnel.DisplayName}）")));
        }
        // SSH 終端機外面包一層 Grid，之後可以在右邊加分割窗格（不必搬動終端機本身）
        FrameworkElement content = view is SshView ? new Grid { Children = { (UIElement)view } } : (FrameworkElement)view;
        var tab = AddTab(TabTitle(view, number), content, closable: true, kind: TabKind(profile, files));
        tab.View = view;
        UpdateTabColor(tab);
        tab.Pass = pass;
        if (!profile.Temporary) tab.Log = new(profile, files);
        tab.Number = number;
        tab.Right = right;
        view.Changed += () =>
        {
            tab.Dot!.Fill = StateBrush(view);
            tab.Window?.Refresh(tab.Title.Text, StateBrush(view));
            if (_active == tab) UpdateToolbar();
            if (view.State != SessionState.Connecting) { RefreshServers(); UpdateHomeStatus(); }
        };
        bool loggedIn = false;
        view.LoggedIn += () =>
        {
            loggedIn = true;
            tab.Log?.Connected();
            // 登入成功才儲存密碼，避免存到打錯的密碼
            if (profile.RememberPassword && pass != null) CredentialStore.Save(keyHost, port, profile.User, pass);
            if (updateAccount && AccountStore.All.Contains(account!)) AccountStore.SavePassword(account!, pass!);
            profile.LastConnected = DateTime.Now;
            ServerStore.Save(_servers);
            if (tunnel != null) TunnelStore.Save(_tunnels); // 可能更新了 tunnel 的「記住密碼」
            if (profile.MacAddress.Length == 0 && profile.TunnelId == null && !profile.CanStartVm) _ = LearnMacAsync(profile);
        };
        view.CloseRequested += () => CloseTab(tab);
        if (view is SshView sshView)
        {
            sshView.ProfileChanged += () => ServerStore.Save(_servers); // 終端機裡調整了字型大小
            sshView.Typed += data => { foreach (var other in BroadcastTargets(sshView)) other.SendInput(data); };
            sshView.LoggedIn += () => { if (_broadcast) ShowBroadcastState(); };
            sshView.LoggedIn += () => Dispatcher.BeginInvoke(() => OpenRight(tab));
            sshView.BuildMenu = selected => TerminalMenu(tab, sshView, selected);
            AlertWhenCommandEnds(tab, sshView);
            sshView.OtherTargets = () => BroadcastTargets(sshView).Count();
        }
        view.ReconnectRequested += () =>
        {
            int index = _tabs.IndexOf(tab);
            var win = TakeWindow(tab);
            CloseTab(tab);
            _ = ConnectToAsync(profile, files, at: index, window: win, number: tab.Number, openPath: (view as SshView)?.TailPath); // 新分頁放回原位
        };
        tab.Dot!.Fill = StateBrush(view);
        if (at >= 0 && at < _tabs.Count - 1) // 放回原本的位置
        {
            _tabs.Remove(tab);
            _tabs.Insert(at, tab);
            TabStrip.Children.Remove(tab.Header);
            TabStrip.Children.Insert(at, tab.Header);
        }
        if (window != null)
        {
            PutInWindow(tab, window);
            if (attempt == 0 && !_locked) window.BringUp(); // 自動重連時不搶走前景
        }
        else if (select) SelectTab(tab);
        else tab.Content.Visibility = Visibility.Collapsed; // 在背景連線，不搶走目前的分頁
        RefreshServers(); // 磚顯示「連線中」

        await run();
        tab.Log?.Ended(view.EndError?.Split('\n')[0]); // 跳板主機的說明有好幾行，記錄只留結論
        if (loggedIn && view.State == SessionState.Ended) Alert(tab, view.EndError is { Length: > 0 } why ? L.F($"連線中斷：{why}") : L.T("連線已結束"));

        // 帳號或密碼錯誤：刪掉存著的（錯誤）密碼，用 OmniHost 的視窗重問；登入成功才會再記住。
        // 不這樣做的話，記住的密碼失效後每次重新連線都拿同一組舊密碼去試，永遠不會再問。（金鑰檔登入沒有密碼可問）
        bool logonFailed = view is RdpView { LogonFailed: true } ||
                           (!profile.UsesKeyFile && view is SshView { LogonFailed: true } or SftpView { LogonFailed: true } or VncView { LogonFailed: true });
        if (logonFailed && _tabs.Contains(tab))
        {
            // 共用帳號的密碼不刪：可能只有這一台不同，刪掉會影響其他台
            if (!profile.Temporary && account == null) CredentialStore.Delete(keyHost, port);
            _nextRight = tab.Right;
            await ConnectToAsync(profile, files, account != null ? L.F($"共用帳號「{account.DisplayName}」登入這一台失敗，請輸入這次要用的密碼。原本存的密碼沒有刪除。")
                                                                 : L.T("帳號或密碼錯誤，請重新輸入密碼（帳號不對請按取消，再編輯伺服器）。"));
        }
        // VNC、RDP、SSH 終端機登入過後意外中斷（或自動重連中又失敗）：自動重新連線
        // （RDP 元件自己會先試著重連短暫的斷線，放棄後才會走到這裡）
        else if (view is VncView or RdpView or SshView && view.EndedWithError && (loggedIn || attempt > 0) && _tabs.Contains(tab))
            _ = AutoReconnectAsync(tab, view, profile, files, pass, loggedIn ? 1 : attempt + 1);
    }

    /// <summary>第幾個分頁用哪個 tmux 工作；分割窗格另外一個。</summary>
    static string SessionName(int number, bool split = false) => "omnihost" + (number > 1 ? $"-{number}" : "") + (split ? "-split" : "");

    static readonly int[] RetryDelays = [3, 5, 10, 20, 30]; // 秒；最多重試 5 次

    /// <summary>在結束畫面倒數後重新連線；使用者關掉分頁或自己按了「重新連線」就停止。</summary>
    async Task AutoReconnectAsync(Tab tab, ISessionView view, ServerProfile profile, bool files, string? pass, int attempt)
    {
        if (attempt > RetryDelays.Length)
        {
            view.ShowRetry(L.T("自動重新連線失敗，請按「重新連線」再試"));
            return;
        }
        for (int s = RetryDelays[attempt - 1]; s > 0; s--)
        {
            if (!_tabs.Contains(tab)) return;
            view.ShowRetry(L.F($"{s} 秒後自動重新連線（第 {attempt} 次，共 {RetryDelays.Length} 次）"));
            await Task.Delay(1000);
        }
        if (!_tabs.Contains(tab)) return;
        // SSH 終端機要看得到才建得起來（WebView2 隱藏時量不出終端機大小），但也不能為了重連把使用者從別的分頁拉過來
        // （打到一半的字會送錯台）：在背景時先等著，切到這個分頁才重新連線
        if (view is SshView && _active != tab && tab.Window == null)
        {
            view.ShowRetry(L.T("切到這個分頁時會自動重新連線"));
            while (_tabs.Contains(tab) && _active != tab && tab.Window == null) await Task.Delay(300);
            if (!_tabs.Contains(tab)) return;
        }
        // 新分頁放回原位；原本不在這個分頁就不切換過去
        int index = _tabs.IndexOf(tab);
        bool select = _active == tab || view is SshView;
        var win = TakeWindow(tab);
        CloseTab(tab);
        await ConnectToAsync(profile, files, knownPass: pass, attempt: attempt, at: index, select: select, window: win, number: tab.Number, openPath: (view as SshView)?.TailPath);
    }

    /// <summary>SSH 金鑰檔需要密語時詢問（可能從背景執行緒呼叫）。</summary>
    string? AskKeyPassphrase(ServerProfile profile) => Dispatcher.Invoke(() =>
    {
        var dlg = new PasswordDialog(L.F($"金鑰檔「{System.IO.Path.GetFileName(profile.SshKeyFile)}」需要密碼（passphrase）"),
                                     false, showRemember: false) { Owner = this, Title = L.T("SSH 金鑰") };
        return dlg.ShowDialog() == true ? dlg.Password : null;
    });

    /// <summary>
    /// 設定免密碼登入：用密碼登入一次，把這台電腦的公鑰加進伺服器；
    /// 再用金鑰重新登入確認成功，才改為金鑰登入並刪除已存的密碼。
    /// </summary>
    async void ServerSetupKey_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ServerProfile p || !p.CanSetupKey) return;
        string keyPath = SshKeySetup.KeyPath;
        if (MessageBox.Show(this,
                L.F($"把這台電腦的 SSH 金鑰裝到「{p.DisplayName}」（{p.Address}），之後連線不必再輸入密碼。\n\n") +
                L.F($"金鑰：{keyPath}") + (File.Exists(keyPath) ? L.T("（使用現有的）") : L.T("（還沒有，會自動產生）")) + "\n" +
                (p.AccountId != null ? L.T("這台之後就不再使用共用帳號；共用帳號的密碼不會刪除。") : L.T("需要輸入一次這台伺服器的密碼；設定成功後會刪除已儲存的密碼。")),
                L.T("設定免密碼登入"), MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;

        TunnelProfile? tunnel = null;
        if (p.TunnelId is { } tid && (tunnel = _tunnels.FirstOrDefault(t => t.Id == tid)) == null)
        {
            SetStatus(L.F($"找不到「{p.DisplayName}」設定的跳板主機，請編輯伺服器重新選擇"), DotError);
            return;
        }
        string? pass = p.RememberPassword || p.AccountId != null ? p.LoadPassword() : null;
        if (pass == null)
        {
            var dlg = new PasswordDialog(L.F($"「{p.DisplayName}」（{p.Address}）的密碼（只用這一次）"), false, showRemember: false) { Owner = this };
            if (dlg.ShowDialog() != true) return;
            pass = dlg.Password;
        }

        SetStatus(L.F($"正在設定「{p.DisplayName}」的免密碼登入…"), DotBusy);
        Func<string, string, string, bool> verify = (key, label, fp) => Dispatcher.Invoke(() => CheckFingerprint(key, fp, L.T("SSH 主機金鑰"), label));
        TunnelLease? lease = null;
        try
        {
            string pub = await SshKeySetup.EnsureKeyAsync(keyPath);
            string host = p.Host;
            int port = p.Port;
            if (tunnel != null)
            {
                lease = await _tunnelManager.ForwardAsync(tunnel, host, port, CancellationToken.None);
                (host, port) = ("127.0.0.1", lease.LocalPort);
            }
            // 1. 用密碼登入，把公鑰加進 authorized_keys
            using (var ssh = new Renci.SshNet.SshClient(SshLogin.Info(p, host, port, pass, null)))
            {
                await SshLogin.ConnectAsync(ssh, p, tunnel, verify);
                var cmd = await Task.Run(() => ssh.RunCommand(SshKeySetup.InstallScript(pub)));
                if (cmd.ExitStatus != 0) throw new IOException(L.T("伺服器上加入公鑰失敗：") + cmd.Error.Trim());
            }
            // 2. 改用金鑰重新登入，確認真的可以免密碼
            var keyed = new ServerProfile
            {
                Kind = ServerKind.Ssh, Name = p.Name, Host = p.Host, Port = p.Port, User = p.User, TunnelId = p.TunnelId, SshKeyFile = keyPath,
            };
            using (var ssh = new Renci.SshNet.SshClient(SshLogin.Info(keyed, host, port, null, () => AskKeyPassphrase(p))))
                await SshLogin.ConnectAsync(ssh, keyed, tunnel, verify);
            // 3. 確認成功才改設定：改用金鑰、刪除已存的密碼
            p.SshKeyFile = keyPath;
            p.RememberPassword = false;
            bool shared = p.AccountId != null;
            p.AccountId = null; // 共用帳號的密碼留著給其他台用
            CredentialStore.Delete(p.KeyHost, p.Port);
            ServerStore.Save(_servers);
            RefreshServers();
            SetStatus(L.F($"「{p.DisplayName}」已設定免密碼登入"), DotOk);
            MessageBox.Show(this, L.F($"「{p.DisplayName}」已改用金鑰登入，之後連線不必再輸入密碼。") + "\n" + (shared ? L.T("共用帳號的密碼沒有變更。") : L.T("已儲存的密碼已刪除。")),
                            L.T("設定免密碼登入"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            string msg = ex is OperationCanceledException ? L.T("已取消") : ex.Message;
            SetStatus(L.F($"「{p.DisplayName}」免密碼登入設定失敗：{msg}"), DotError);
            MessageBox.Show(this, L.F($"沒有變更任何設定。\n\n{msg}"), L.T("設定免密碼登入失敗"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { lease?.Dispose(); }
    }

    /// <summary>工作列跳躍清單點選的伺服器（找不到就不做事，例如已刪除）。</summary>
    public void ConnectById(Guid id)
    {
        if (_locked) { _pendingConnect = id; return; } // 解鎖後再連
        if (_servers.FirstOrDefault(s => s.Id == id) is { } p) ConnectServer(p);
    }

    /// <summary>點磚連線。</summary>
    void ConnectServer(ServerProfile p)
    {
        // 虛擬機關機中：問要不要開機，好了自動連線
        if (p.VmCanBoot && !p.Booting && !_tabs.Any(t => t.View?.Profile == p))
        {
            if (ConfirmDialog.Ask(this, L.T("啟動虛擬機"), L.F($"虛擬機「{p.VmTarget}」目前{(p.VmState == "Saved" ? L.T("已儲存（休眠）") : L.T("已關機"))}。\n\n要開機，並在開機完成後自動連線嗎？"),
                                  L.T("開機並連線"), defaultYes: true) == MessageBoxResult.Yes)
                _ = StartVmAndConnectAsync(p);
            return;
        }
        // 能喚醒的電腦離線中：問要不要喚醒，好了自動連線
        if (p.WakeCanBoot && !p.Booting && !_tabs.Any(t => t.View?.Profile == p))
        {
            var wake = ConfirmDialog.Ask(this, L.T("喚醒電腦"),
                L.F($"「{p.DisplayName}」沒有回應，可能關機了，或不在同一個網路上。\n\n要送出喚醒訊號（Wake-on-LAN），等它開機完成後自動連線嗎？對方要先開啟 Wake-on-LAN 才有作用。"),
                L.T("喚醒並等待"), L.T("直接連線"), defaultYes: true);
            if (wake == MessageBoxResult.Yes) _ = WakeAndConnectAsync(p);
            if (wake != MessageBoxResult.No) return;
        }
        // SSH 已經有開著的終端機：切過去，不再多開一個（要再開一個用分頁右鍵的「再開一個分頁」）
        if (p.IsSsh && _tabs.FirstOrDefault(t => t.View is SshView { State: not SessionState.Ended, TailPath: null } v && v.Profile == p) is { } open)
        {
            SelectTab(open);
            return;
        }
        _ = ConnectToAsync(p);
    }

    void ServerWake_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ServerProfile p && p.CanWake) _ = WakeAndConnectAsync(p);
    }

    /// <summary>送出喚醒封包，磚顯示「開機中」，等連接埠開了自動連線。</summary>
    async Task WakeAndConnectAsync(ServerProfile p)
    {
        if (p.Booting || WakeOnLan.ParseMac(p.MacAddress) is not { } mac) return;
        try { await WakeOnLan.SendAsync(mac); }
        catch (System.Net.Sockets.SocketException ex)
        {
            MessageBox.Show(this, L.T("無法送出喚醒封包：") + ex.Message, L.T("喚醒電腦"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SetStatus(L.F($"已送出喚醒封包給「{p.DisplayName}」"), DotOk);
        _ = ConnectWhenBootedAsync(p);
    }

    /// <summary>連上同一個區域網路的電腦後，從 ARP 表記下它的網路卡位址，之後就能喚醒。</summary>
    async Task LearnMacAsync(ServerProfile p)
    {
        if (await WakeOnLan.LearnMacAsync(p.Host) is not { } mac || p.MacAddress.Length > 0 || !_servers.Contains(p)) return;
        p.MacAddress = mac;
        ServerStore.Save(_servers);
    }

    void ServerStartVm_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ServerProfile p && p.CanStartVm) _ = StartVmAndConnectAsync(p);
    }

    async Task StartVmAndConnectAsync(ServerProfile p)
    {
        string name = p.VmTarget;
        if (p.Booting) return;
        p.VmState = null;
        int code = await StartVmAsync(name);
        if (code == 0) { _ = ConnectWhenBootedAsync(p); return; } // 磚顯示「開機中」，好了自動連線
        if (code == 4) { _ = ConnectToAsync(p); return; }         // 原本就在執行：直接連線
        string? text = code switch
        {
            2 => L.F($"找不到名為「{name}」的 Hyper-V 虛擬機。\n\n請按磚的「編輯」，在「虛擬機」欄填入 Hyper-V 管理員裡顯示的名稱。"),
            -1 => null, // 使用者在 UAC 按了取消
            _ => L.F($"無法啟動虛擬機「{name}」。請確認 Hyper-V 已啟用，或在 Hyper-V 管理員裡手動啟動。"),
        };
        if (text != null)
            MessageBox.Show(this, text, L.T("啟動虛擬機"), MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>
    /// 虛擬機啟動後每 3 秒看一次連線的 Port 有沒有開（Ping 通時遠端桌面服務常還沒好），
    /// 開了再等幾秒讓服務就緒，然後自動連線；3 分鐘都沒開就放棄。
    /// </summary>
    async Task ConnectWhenBootedAsync(ServerProfile p)
    {
        p.Booting = true;
        RefreshServers();
        var deadline = DateTime.Now.AddMinutes(3);
        bool up = false;
        while (DateTime.Now < deadline && p.Booting && _servers.Contains(p))
        {
            try
            {
                using var cts = new CancellationTokenSource(2000);
                using var tcp = new System.Net.Sockets.TcpClient();
                await tcp.ConnectAsync(p.Host, p.Port, cts.Token);
                up = true;
                break;
            }
            catch (Exception e) when (e is System.Net.Sockets.SocketException or OperationCanceledException) { }
            await Task.Delay(3000);
        }
        if (up) await Task.Delay(5000);
        bool wasBooting = p.Booting;
        p.Booting = false;
        if (up) p.Online = true;
        RefreshServers();
        if (!_servers.Contains(p) || !wasBooting) return;
        if (!up) { SetStatus(L.F($"「{p.DisplayName}」開機 3 分鐘仍無法連線，請稍後再試"), DotError); return; }

        // 剛開機的 Windows 網路還在辨識、遠端桌面服務還沒就緒，頭一兩次常連不上：
        // 沒登入過就失敗（帳密錯誤除外）時，每 10 秒重試，最多 6 次；使用者關掉分頁或自己連線就停止
        var pass = new System.Runtime.CompilerServices.StrongBox<string?>();
        for (int i = 1; ; i++)
        {
            await ConnectToAsync(p, knownPass: pass.Value, usedPass: pass); // 重試沿用剛才輸入的密碼
            var tab = _tabs.FirstOrDefault(t => t.View is RdpView v && v.Profile == p);
            if (tab?.View is not RdpView rdp || rdp.State != SessionState.Ended || !rdp.EndedWithError ||
                rdp.EverLoggedIn || rdp.LogonFailed || i > 6) return;
            for (int s = 10; s > 0; s--)
            {
                if (!_tabs.Contains(tab) || tab.View != rdp) return;
                rdp.ShowRetry(L.F($"剛開機，{s} 秒後再試（第 {i} 次，共 6 次）"));
                await Task.Delay(1000);
            }
            if (!_tabs.Contains(tab)) return;
        }
    }

    /// <summary>寫完整路徑：只寫檔名時，Windows 會先執行 OmniHost.exe 旁邊的同名檔案。</summary>
    internal static readonly string PowerShellPath = System.IO.Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary>
    /// 把文字安全地放進 PowerShell 指令：編成 Base64，執行時再解開，內容不會被當成指令。
    /// 只把單引號變兩個不夠，PowerShell 也把彎引號（‘ ’ ‚ ‛）當成單引號；名稱可能來自匯入的檔案。
    /// </summary>
    static string PsString(string s) =>
        $"([Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('{Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(s))}')))";

    /// <summary>
    /// 查詢 Hyper-V 虛擬機的狀態（一般權限；帳號不在 Hyper-V Administrators 群組時查不到，回傳空的）。
    /// names 是空的就列出全部。回傳：虛擬機名稱 → 狀態（Off、Running、Saved、Paused…）。
    /// </summary>
    internal static async Task<Dictionary<string, string>> GetVmStatesAsync(IEnumerable<string> names)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string list = string.Join(",", names.Select(PsString));
        string script = "[Console]::OutputEncoding = [Text.Encoding]::UTF8; " +
                        $"Get-VM {(list.Length > 0 ? "-Name " + list : "")} -ErrorAction SilentlyContinue | ForEach-Object {{ $_.Name + \"`t\" + $_.State }}";
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(PowerShellPath,
                "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            string output = await proc.StandardOutput.ReadToEndAsync();
            await proc.WaitForExitAsync();
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (line.Split('\t') is [var n, var st]) result[n] = st;
        }
        catch (System.ComponentModel.Win32Exception) { }
        return result;
    }

    /// <summary>
    /// 用 PowerShell 的 Start-VM 啟動這台電腦上的 Hyper-V 虛擬機。先用一般權限試（帳號在 Hyper-V Administrators
    /// 群組時就夠），沒權限再以系統管理員身分執行（會跳 UAC）。
    /// 回傳：0 已啟動、4 原本就在執行、2 找不到、1 其他失敗、-1 UAC 取消。
    /// </summary>
    static async Task<int> StartVmAsync(string name)
    {
        string script =
            $"try {{ $vm = Get-VM -Name {PsString(name)} -ErrorAction Stop }} " +
            // 名稱不存在時 Get-VM 回報 InvalidParameter（不是 ObjectNotFound）
            "catch { if ($_.FullyQualifiedErrorId -like 'InvalidParameter*' -or $_.CategoryInfo.Category -eq 'ObjectNotFound') { exit 2 } exit 3 } " +
            "if (-not $vm) { exit 2 } " +
            "if ($vm.State -eq 'Running') { exit 4 } " +
            "try { Start-VM -VM $vm -ErrorAction Stop; exit 0 } catch { exit 1 }";
        string args = "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));

        static async Task<int> Run(string args, bool elevated)
        {
            var psi = new System.Diagnostics.ProcessStartInfo(PowerShellPath, args)
            {
                UseShellExecute = elevated, CreateNoWindow = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            };
            if (elevated) psi.Verb = "runas";
            using var proc = System.Diagnostics.Process.Start(psi)!;
            await proc.WaitForExitAsync();
            return proc.ExitCode;
        }

        try
        {
            int code = await Run(args, elevated: false);
            if (code != 3) return code;
            code = await Run(args, elevated: true); // 3 = 沒權限（或 Hyper-V 無法存取），改用系統管理員再試
            return code == 3 ? 1 : code;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { return -1; } // UAC 取消
        catch (System.ComponentModel.Win32Exception) { return 1; }
    }

    /// <summary>
    /// 第一次連線詢問是否信任憑證（或 SSH 主機金鑰）並記錄指紋；之後指紋不同就拒絕（同 SSH known_hosts）。
    /// key 是 known_hosts 裡的鍵，label 是顯示給使用者看的名稱。
    /// </summary>
    bool CheckFingerprint(string key, string fp, string? what = null, string? label = null)
    {
        if (key.Any(char.IsControl)) return false; // 主機名稱夾帶換行會多寫一筆信任的主機
        what ??= L.T("伺服器憑證");
        label ??= key;
        var known = File.Exists(KnownHostsPath)
            ? File.ReadAllLines(KnownHostsPath).Select(l => l.Split(' ', 2)).FirstOrDefault(p => p.Length == 2 && p[0] == key)
            : null;

        if (known != null)
        {
            if (known[1] == fp) return true;
            // 指紋變了：重灌或換過金鑰時是正常的，讓使用者選擇改信任新的；預設「否」，避免不小心信任冒充的主機
            bool replace = Dispatcher.Invoke(() => ConfirmDialog.Ask(this, L.F($"{what}不符"),
                L.F($"{label} 的{what}指紋和上次記錄的不同，已暫停連線。可能有人冒充這台主機。"),
                L.T("信任新的指紋並連線"),
                mono: L.F($"上次記錄：{known[1]}\n這次收到：{fp}"),
                after: L.F($"只有確定對方重灌過系統或更換過{what}時，才改為信任新的指紋。不確定原因請取消。")) == MessageBoxResult.Yes);
            if (!replace) return false;
            try
            {
                AppPaths.WriteLines(KnownHostsPath, File.ReadAllLines(KnownHostsPath)
                    .Select(l => l.Split(' ', 2) is [var k, _] && k == key ? $"{key} {fp}" : l));
            }
            catch (IOException) { }
            return true;
        }

        bool trust = Dispatcher.Invoke(() => ConfirmDialog.Ask(this, L.F($"確認 {what}"),
            L.F($"第一次連線到 {label}，還無法確認對方的身分。\n\n{what}的 SHA-256 指紋："),
            L.T("信任並連線"), mono: fp,
            after: L.T("信任後會記住這個指紋，之後指紋不同時會警告。不確定時請取消，先向管理者核對指紋。")) == MessageBoxResult.Yes);
        if (trust)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(KnownHostsPath)!);
            File.AppendAllLines(KnownHostsPath, [$"{key} {fp}"]);
        }
        return trust;
    }
}
