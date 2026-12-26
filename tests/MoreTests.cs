using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using OmniHost;

/// <summary>快速連線面板（切換分頁、重新開啟、直接連線）、匯入 OpenSSH／PuTTY、空首頁、同步輸入的對象、終端機與檔案互開。</summary>
static class MoreTests
{
    static ContextMenu? OpenMenu(DependencyObject? o)
    {
        if (o is null or ContextMenu) return o as ContextMenu;
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(o); i++)
            if (OpenMenu(System.Windows.Media.VisualTreeHelper.GetChild(o, i)) is { } menu) return menu;
        return null;
    }

    public static async Task Run(MainWindow w)
    {
        var server = T.Servers(w).Single(s => s.Kind == ServerKind.Ssh);
        var home = T.Tabs(w)[0];
        object Active() => T.Fld(w, "_active")!;
        string Show(IEnumerable<ServerProfile> list) => string.Join(" | ", list.Select(s => $"{s.KindText} {s.Name}={s.Address}{(s.SshKeyFile.Length > 0 ? " key" : "")}"));

        T.Section("直接連線（不儲存）的輸入");
        var direct = (List<ServerProfile>)T.Static("MainWindow", "DirectTargets", "pi@192.168.1.5")!;
        T.Eq(Show(direct), "SSH =pi@192.168.1.5 | RDP =pi@192.168.1.5 | VNC =pi@192.168.1.5", "帳號@主機：三種類型各一個，用各自的預設 Port");
        T.Ok(direct.All(d => d.Temporary && !d.RememberPassword), "都標成沒儲存的，也不記密碼");
        T.Eq(Show((List<ServerProfile>)T.Static("MainWindow", "DirectTargets", "admin@pc:3389")!), "RDP =admin@pc", "Port 3389 只給遠端桌面");
        T.Eq(Show((List<ServerProfile>)T.Static("MainWindow", "DirectTargets", " t@h:2222 ")!), "SSH =t@h:2222 | RDP =t@h:2222 | VNC =t@h:2222", "其他 Port：三種都列，用輸入的 Port");
        T.Ok(((List<ServerProfile>)T.Static("MainWindow", "DirectTargets", "nas.local")!).Count == 0 && ((List<ServerProfile>)T.Static("MainWindow", "DirectTargets", "a b@h")!).Count == 0 &&
             ((List<ServerProfile>)T.Static("MainWindow", "DirectTargets", "")!).Count == 0, "沒有帳號、有空白或沒輸入時不列");

        T.Section("匯入 OpenSSH 設定檔");
        string sshHome = Path.Combine(T.Out, "home");
        Directory.CreateDirectory(Path.Combine(sshHome, ".ssh"));
        File.WriteAllText(Path.Combine(sshHome, ".ssh", "id_web"), "x");
        const string config = "# 註解\nHost web\n    HostName web.example.com\n    Port 2222\n    IdentityFile ~/.ssh/id_web\nHost db cache\n    HostName=10.0.0.9\n    User admin\n    IdentityFile ~/.ssh/missing\n" +
                              "Host *.internal !bad.internal\n    User wild\nHost app.internal bad.internal\nMatch host db\n    User nope\n    Port 1\nHost \"quoted name\"\nHost web\n    Port 9\nHost *\n    User fallback\n    Port 2200\n";
        var found = (List<ServerProfile>)T.Static("SshImport", "FromOpenSsh", config, sshHome)!;
        T.Eq(Show(found), "SSH web=fallback@web.example.com:2222 key | SSH db=admin@10.0.0.9:2200 | SSH cache=admin@10.0.0.9:2200 | SSH =wild@app.internal:2200 | SSH =fallback@bad.internal:2200",
             "每個寫明名稱的 Host 一台；先出現的設定優先、萬用字元的區塊會套用、排除（!）有效、Match 區塊不算、金鑰檔不存在就不填");
        T.Eq(found[0].SshKeyFile, Path.Combine(sshHome, ".ssh", "id_web"), "金鑰檔的 ~ 展開成家目錄");
        T.Eq(((List<ServerProfile>)T.Static("SshImport", "FromOpenSsh", "Host *\n  User x\n", sshHome)!).Count, 0, "只有萬用字元的設定檔沒有東西可匯入");

        T.Section("匯入 PuTTY 的工作階段");
        ServerProfile? Putty(string name, string? protocol, string? host, int port, string? user) => (ServerProfile?)T.Static("SshImport", "FromPuttySession", name, protocol, host, port, user);
        T.Eq(Show([Putty("my box", "ssh", "pi@10.0.0.2", 22, "")!, Putty("h", "ssh", "h", 2222, "root")!]), "SSH my box=pi@10.0.0.2 | SSH =root@h:2222", "主機寫成「帳號@主機」的拆開；名稱和主機相同就不另外取名");
        T.Ok(Putty("t", "telnet", "h", 23, "u") == null && Putty("n", "ssh", "h", 22, "") == null && Putty("e", "ssh", "", 22, "u") == null, "不是 SSH、沒有帳號或沒有主機的不匯入");

        T.Section("顏色標籤不和連線狀態同色");
        var tags = ServerProfile.ColorTags.Select(c => c.Color.ToString()).ToList();
        T.Ok(!tags.Contains("#FFE24B4A") && !tags.Contains("#FF1D9E75"), "標籤的紅、綠不是「連線中斷」「已連線」的那兩個顏色");

        T.Section("空首頁的引導");
        var servers = T.Servers(w);
        var guide = (FrameworkElement)T.Fld(w, "EmptyHome")!;
        T.Eq(guide.Visibility, Visibility.Collapsed, "有伺服器時不顯示");
        var saved = servers.ToList();
        servers.Clear();
        T.Inv(w, "RefreshServers");
        await Task.Delay(300);
        T.Eq(guide.Visibility, Visibility.Visible, "一台都沒有時顯示引導");
        T.Shot(w, "empty-home");
        servers.AddRange(saved);
        T.Inv(w, "RefreshServers");
        T.Eq(guide.Visibility, Visibility.Collapsed, "加回來就收起");

        T.Section("跳板主機的說明不會超出視窗");
        var tunnels = (StackPanel)T.Fld(w, "TunnelSection")!;
        var hint = (TextBlock)tunnels.Children[1];
        var (wasVisible, wasWidth) = (tunnels.Visibility, w.Width);
        tunnels.Visibility = Visibility.Visible;
        w.Width = Math.Max(w.MinWidth, 480);
        w.UpdateLayout();
        await Task.Delay(200);
        T.Ok(hint.ActualHeight > hint.FontSize * 2.2, $"視窗窄時說明會換行（高度 {hint.ActualHeight:0}）");
        T.Shot(w, "tunnel-hint-narrow");
        (tunnels.Visibility, w.Width) = (wasVisible, wasWidth);
        w.UpdateLayout();

        T.Section("儲存並連線");
        var dialog = new ServerDialog(null, [], []) { Owner = w, ShowActivated = false };
        dialog.Loaded += (_, _) => dialog.Dispatcher.BeginInvoke(() =>
        {
            ((ComboBox)T.Fld(dialog, "KindBox")!).SelectedIndex = 2;
            ((TextBox)T.Fld(dialog, "HostBox")!).Text = "u@10.9.9.9:2022";
            T.Shot(dialog, "server-save-connect");
            dialog.SaveConnectButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        }, DispatcherPriority.ApplicationIdle);
        T.Ok(dialog.ShowDialog() == true && dialog.ConnectAfter, "按「儲存並連線」：儲存，並標記要接著連線");
        T.Eq($"{dialog.Profile.User}@{dialog.Profile.Host}:{dialog.Profile.Port}", "u@10.9.9.9:2022", "內容照常儲存");

        T.Section("磚的選單：刪除");
        var extra = new ServerProfile { Name = "要刪的", Host = "127.0.0.9", User = "u" };
        servers.Add(extra);
        var bot = new DialogBot(w, "delete-cancel", T.IdCancel);
        T.Inv(w, "ServerDelete_Click", new FrameworkElement { DataContext = extra }, new RoutedEventArgs());
        var texts = await bot.Done();
        T.Ok(texts.Count == 1 && texts[0].Contains("要刪的"), "先問，並寫出是哪一台");
        T.Ok(servers.Contains(extra), "取消：還在清單裡");
        servers.Remove(extra);

        object? view = await UiTests.ConnectSsh(w);
        if (view == null) return;
        object Tab() => T.Tabs(w).First(t => T.Fld(t, "View")?.GetType().Name == "SshView");

        T.Section("終端機與檔案互開");
        var pair = (Button)T.Fld(w, "PairButton")!;
        T.Ok(pair.IsVisible && (string)pair.ToolTip == T.Tr("開啟這台的檔案（SFTP）"), "SSH 終端機分頁的標題列有「開啟這台的檔案」");

        T.Section("同一台再開一個分頁");
        var profile = ((SshView)view).Profile;
        T.Ok(((Button)T.Fld(w, "NewTabMenuButton")!).IsVisible, "SSH 分頁的「＋」旁邊有箭頭");
        T.Ok(profile.HasTerminal, "磚的選單有「再開一個分頁」");
        int Terminals() => T.Tabs(w).Count(t => T.Fld(t, "View") is SshView { State: SessionState.Connected } v && v.Profile == profile);
        object first = Tab();
        T.Inv(w, "ServerOpenAnother_Click", new FrameworkElement { DataContext = profile }, new RoutedEventArgs());
        T.Ok(await T.Until(() => Terminals() == 2), "從磚的選單再開一個，沿用密碼，不再詢問");
        T.Shot(w, "ssh-two-tabs");
        // 按鈕本身用圖示字型，選單不能沿用，否則文字全變成方框
        foreach (string name in new[] { "NewTabMenuButton", "TabListButton" })
        {
            T.Inv(w, name + "_Click", null, null);
            await Task.Delay(300);
            var (source, menu) = PresentationSource.CurrentSources.OfType<System.Windows.Interop.HwndSource>()
                .Select(s => (s, OpenMenu(s.RootVisual))).First(x => x.Item2 != null);
            T.Eq(menu!.Items.OfType<MenuItem>().First().FontFamily.Source, SystemFonts.MessageFontFamily.Source, $"{name} 的選單用一般文字的字型");
            T.Shot(source.Handle, "menu-" + name);
            menu.IsOpen = false;
            await Task.Delay(300);
        }
        T.Inv(w, "OpenAnother", first);
        T.Ok(await T.Until(() => Terminals() == 3), "可以一直開");
        foreach (object t in T.Tabs(w).Where(t => t != first && T.Fld(t, "View") is SshView).ToList()) T.Inv(w, "CloseTab", t);
        T.Inv(w, "SelectTab", home);
        T.Ok(!((Button)T.Fld(w, "NewTabMenuButton")!).IsVisible, "在首頁沒有箭頭");
        T.Inv(w, "SelectTab", first);
        await Task.Delay(300);
        T.Inv(w, "OpenQuickConnect");
        await Task.Delay(300);
        var again = ((ListBox)T.Fld(w, "QuickList")!).Items.Cast<QuickItem>().First(i => i.Title == profile.DisplayName);
        T.Eq(again.Tag, T.Tr("再開一個分頁"), "在這台的分頁按「＋」：列出「再開一個分頁」");
        T.Shot(((System.Windows.Interop.HwndSource)PresentationSource.FromVisual((ListBox)T.Fld(w, "QuickList")!)).Handle, "quick-again");
        ((System.Windows.Controls.Primitives.Popup)T.Fld(w, "QuickPopup")!).IsOpen = false;
        again.Run();
        T.Ok(await T.Until(() => Terminals() == 2), "選了就開新分頁，不會沒反應");
        T.Inv(w, "CloseTab", T.Tabs(w).First(t => t != first && T.Fld(t, "View") is SshView));
        T.Inv(w, "SelectTab", first);
        await Task.Delay(300);

        T.Section("終端機字型");
        var web = (Microsoft.Web.WebView2.Wpf.WebView2)T.Fld(view, "Web")!;
        async Task<string> FontOf(string font)
        {
            ((SshView)view).Profile.TerminalFont = font;
            ((SshView)view).ApplyAppearance();
            await Task.Delay(300);
            return System.Text.Json.JsonSerializer.Deserialize<string>(await web.CoreWebView2.ExecuteScriptAsync("term.options.fontFamily + '|' + term.cols"))!;
        }
        string standard = await FontOf(""), courier = await FontOf("Courier New");
        T.Ok(standard.StartsWith("'Cascadia Mono', Consolas"), "預設字型：" + standard);
        T.Ok(courier.StartsWith("'Courier New', 'Cascadia Mono'"), "選了字型就排在最前面，其他當備用：" + courier);
        T.Shot(w, "terminal-courier");
        T.Ok((await FontOf("x', serif; \"\\")).StartsWith("'x, serif; ', "), "名稱裡的引號與反斜線會去掉");
        T.Eq(await FontOf(""), standard, "改回預設");

        T.Section("快速連線面板");
        var box = (TextBox)T.Fld(w, "QuickBox")!;
        var listBox = (ListBox)T.Fld(w, "QuickList")!;
        string Quick() => string.Join(" | ", listBox.Items.Cast<QuickItem>().Select(i => $"{i.Tag}:{i.Title}"));
        T.Inv(w, "SelectTab", home);
        T.Inv(w, "OpenQuickConnect");
        await Task.Delay(300);
        string quick = Quick();
        T.Log("  面板：" + quick);
        T.Ok(quick.StartsWith(T.Tr("切換到分頁") + ":" + server.DisplayName), "開著的分頁排在最前面，可以切換過去");
        T.Eq(string.Join("|", listBox.Items.Cast<QuickItem>().Where(i => i.Title == server.DisplayName).Select(i => i.Tag)),
             T.Tr("切換到分頁") + "|" + T.Tr("再開一個分頁"), "在別的分頁開著的 SSH：可以切過去，也可以再開一個");
        T.Shot(w, "quick");
        box.Text = "pi@10.9.9.9";
        await Task.Delay(200);
        T.Eq(Quick(), $"SSH:{T.Tr("直接連線到 {0}").Replace("{0}", "pi@10.9.9.9")} | RDP:{T.Tr("直接連線到 {0}").Replace("{0}", "pi@10.9.9.9")} | VNC:{T.Tr("直接連線到 {0}").Replace("{0}", "pi@10.9.9.9")}", "輸入「帳號@主機」：列出不儲存直接連線");
        box.Text = "";
        await Task.Delay(200);
        listBox.SelectedIndex = 0;
        T.Inv(w, "QuickConnectSelected");
        await Task.Delay(300);
        T.Ok(ReferenceEquals(Active(), Tab()), "選「切換到分頁」就切過去");

        T.Section("同步輸入的對象");
        _ = T.Inv(w, "ConnectToAsync", server, false, null, "x", 0, -1, true, null, null, 0); // 同一台再開一個終端機
        bool two = await T.Until(() => T.Tabs(w).Count(t => T.Fld(t, "View") is { } v && v.GetType().Name == "SshView" && T.Prop(v, "State")!.ToString() == "Connected") == 2, 30);
        T.Ok(two, "開了第二個終端機");
        if (!two) return;
        var button = (Button)T.Fld(w, "BroadcastButton")!;
        var views = T.Tabs(w).Select(t => T.Fld(t, "View")).Where(v => v?.GetType().Name == "SshView").ToList();
        // 確認視窗出現後：照 change 改勾選，再按「開始同步輸入」
        async Task<string> Turn(Action<ConfirmDialog>? change)
        {
            string text = "";
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            timer.Tick += (_, _) =>
            {
                if (Application.Current.Windows.OfType<ConfirmDialog>().FirstOrDefault() is not { IsLoaded: true } d) return;
                timer.Stop();
                change?.Invoke(d);
                text = d.FullText;
                d.Answer(MessageBoxResult.Yes);
            };
            timer.Start();
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            timer.Stop();
            await Task.Delay(300);
            return text;
        }
        string asked = await Turn(null);
        T.Ok(asked.Split('\n').Count(l => l.StartsWith("☑ ")) == 2, "打開前列出兩個分頁，預設都勾選");
        T.Eq(T.Fld(w, "_broadcast"), true, "打開了");
        T.Eq(((IEnumerable<SshView>)T.Inv(w, "BroadcastTargets", views[^1])!).Count(), 1, "全部勾選：在一個分頁打的字送到另一個");
        await Turn(null); // 關閉（不會問）
        T.Eq(T.Fld(w, "_broadcast"), false, "再按一次關閉");
        asked = await Turn(d => d.Check(0, false));
        T.Ok(asked.Contains("☐ ") && asked.Contains("☑ "), "可以取消勾選其中一個");
        T.Eq(((IEnumerable<SshView>)T.Inv(w, "BroadcastTargets", views[^1])!).Count(), 0, "取消勾選的那一台不會收到（同一台開兩個分頁時，整台都不送）");
        await Turn(null);
        T.Eq(T.Fld(w, "_broadcast"), false, "關閉");

        T.Section("重新開啟剛關掉的分頁");
        bot = new DialogBot(w, "close-yes", T.IdYes, T.IdYes);
        foreach (var t in T.Tabs(w).Where(t => T.Fld(t, "View")?.GetType().Name == "SshView").ToList()) T.Inv(w, "UserCloseTab", t);
        await bot.Done();
        T.Eq(T.Tabs(w).Count, 1, "兩個分頁都關了");
        T.Inv(w, "OpenQuickConnect");
        await Task.Delay(300);
        quick = Quick();
        T.Ok(quick.StartsWith(T.Tr("重新開啟") + ":" + server.DisplayName) && listBox.Items.Cast<QuickItem>().Count(i => i.Tag == T.Tr("重新開啟")) == 1,
             "快速連線面板最前面是「重新開啟」剛關的那一台（同一台只列一次）：" + quick);

        T.Section("連線記錄");
        var log = ConnectionLog.Load().Entries;
        T.Ok(log.Count >= 2 && log.All(e => e.Kind == "SSH" && e.Server == server.Id && e.Name == server.DisplayName && e.Seconds >= 0 && e.Error == ""), $"前面關掉的終端機都記了一筆，也有時間長度（{log.Count} 筆）");
        ConnectionLog.Clear(null);
        T.Eq(ConnectionLog.Load().Entries.Count, 0, "可以清除");

        async Task<object> Open(ServerProfile p)
        {
            _ = T.Inv(w, "ConnectToAsync", p, false, null, "x", 0, -1, true, null, null, 0);
            object tab = T.Tabs(w).Last();
            await T.Until(() => T.Prop(T.Fld(tab, "View")!, "State")!.ToString() != "Connecting", 40);
            await Task.Delay(300);
            return tab;
        }
        List<ConnectionLogDialog.Row> Rows(ServerProfile? only, string? shot = null)
        {
            var d = new ConnectionLogDialog(only) { Owner = w, ShowActivated = false };
            d.Show();
            d.UpdateLayout();
            if (shot != null) T.Shot(d, shot);
            var rows = ((ListView)T.Fld(d, "List")!).Items.Cast<ConnectionLogDialog.Row>().ToList();
            d.Close();
            return rows;
        }
        // 埠 1 沒有程式在聽，會被拒絕
        var broken = new ServerProfile { Kind = ServerKind.Ssh, Name = "log-broken", Host = "127.0.0.1", Port = 1, User = "u" };
        servers.Add(broken);
        object live = await Open(server), failed = await Open(broken);
        log = ConnectionLog.Load().Entries;
        T.Eq(log.Count, 2, "連上的與沒連上的各一筆");
        T.Ok(log[0].Seconds == null && log[0].Error == "" && ConnectionLog.IsActive(log[0]), "連線中的先記下來");
        T.Ok(log[1].Name == "log-broken" && log[1].Seconds == null && log[1].Error.Length > 0, "沒連上的記下原因：" + log[1].Error);
        T.Lacks(File.ReadAllText(Path.Combine(T.Data, "connections.json")), "\"x\"", "不會記下密碼");
        var rows = Rows(null, "connection-log");
        T.Ok(rows.Count == 2 && rows[0].Name == "log-broken" && rows[1].Result == T.Tr("連線中"), "新的在最上面；還連著的顯示連線中");
        T.Eq(Rows(broken).Count, 1, "從伺服器選單打開時只列那一台");
        T.Inv(w, "CloseTab", failed);
        T.Inv(w, "CloseTab", live);
        await Task.Delay(300);
        log = ConnectionLog.Load().Entries;
        T.Ok(log.Count == 2 && log[0].Seconds >= 0 && log[0].Error == "" && log[1].Seconds == null, "關閉分頁後補上時間長度，不會重複記");
        ConnectionLog.Clear(broken.Id);
        T.Ok(ConnectionLog.Load().Entries is [var kept] && kept.Server == server.Id, "只清除一台的記錄");

        var direct2 = new ServerProfile { Kind = ServerKind.Ssh, Host = "127.0.0.1", Port = 1, User = "u", Temporary = true };
        T.Inv(w, "CloseTab", await Open(direct2));
        T.Eq(ConnectionLog.Load().Entries.Count, 1, "沒有儲存的直接連線不記錄");
        ConnectionLog.SetEnabled(false);
        T.Inv(w, "CloseTab", await Open(broken));
        T.Eq(ConnectionLog.Load().Entries.Count, 1, "關閉記錄後不再增加，原有的保留");
        ConnectionLog.SetEnabled(true);
        servers.Remove(broken);

        string logFile = Path.Combine(T.Data, "connections.json");
        File.WriteAllText(logFile, System.Text.Json.JsonSerializer.Serialize(new ConnectionLog.Data
        {
            Entries = [.. Enumerable.Range(0, ConnectionLog.Max).Select(i => new ConnectionEntry { Name = "old" + i, Time = DateTime.Now.AddDays(-2) })],
        }));
        new ConnectionLog.Session(server, true).Ended("測試");
        log = ConnectionLog.Load().Entries;
        T.Ok(log.Count == ConnectionLog.Max && log[0].Name == "old1" && log[^1] is { Kind: "SFTP", Error: "測試" }, "只留最近 1,000 筆");
        T.Eq(Rows(null)[^1].Result, T.Tr("沒有記錄到結束時間"), "程式沒有正常結束的不會當成連線中");
        File.WriteAllText(logFile, "{壞掉");
        T.Ok(ConnectionLog.Load() is { Enabled: true, Entries.Count: 0 }, "檔案壞掉時當成沒有記錄");
        T.Eq(string.Join("|", new[] { 5.0, 65, 3725 }.Select(ConnectionLogDialog.Duration)),
             string.Join("|", T.Tr("{0} 秒").Replace("{0}", "5"), T.Tr("{0} 分 {1} 秒").Replace("{0}", "1").Replace("{1}", "5"), T.Tr("{0} 小時 {1} 分").Replace("{0}", "1").Replace("{1}", "2")), "時間長度的寫法");
    }
}
