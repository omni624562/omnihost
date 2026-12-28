using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using OmniHost;

/// <summary>終端機分頁的窗格與視窗：右鍵選單、分割窗格、全螢幕，以及設定免密碼登入。</summary>
static class PaneTests
{
    public static async Task Run(MainWindow w)
    {
        var server = T.Servers(w).Single(s => s.Kind == ServerKind.Ssh);
        var trust = new DialogBot(w, "trust", T.IdYes);
        var ssh = await ToolTests.Open(w, server);
        await trust.Done(1);
        await Split(w, server, ssh);
        await SideBySide(w, server, ssh);
        await Fullscreen(w, ssh);
        await SetupKey(w, server);
        await ToolTests.RightClickMenu(w, server);
    }

    static async Task<string> Js(SshView view, string code) =>
        System.Text.Json.JsonSerializer.Deserialize<string>(await ((Microsoft.Web.WebView2.Wpf.WebView2)T.Fld(view, "Web")!).CoreWebView2.ExecuteScriptAsync($"String({code})"))!;

    static async Task Split(MainWindow w, ServerProfile server, SshView left)
    {
        T.Section("分割窗格");
        var tab = T.Tabs(w).Single(t => T.Fld(t, "View") == left);
        SshView? Right() => (SshView?)T.Fld(tab, "Split");
        async Task<SshView> OpenRight()
        {
            T.PickSplit(w, tab);
            await T.Until(() => Right() is { State: SessionState.Connected }, 20);
            await Task.Delay(500);
            return Right()!;
        }
        double full = left.ActualWidth;
        int columns = int.Parse(await Js(left, "term.cols"));
        var right = await OpenRight();
        T.Eq(right.State, SessionState.Connected, "右邊連上同一台，不用再輸入密碼");
        T.Ok(right.SessionName != left.SessionName, $"兩邊用不同的 tmux 工作（{left.SessionName}、{right.SessionName}）");
        T.Ok(Math.Abs(left.ActualWidth - right.ActualWidth) < 2 && left.ActualWidth < full / 2, "左右一樣寬");
        T.Ok(int.Parse(await Js(left, "term.cols")) < columns, "左邊的欄數跟著變少");
        T.Shot(w, "split");

        right.SendInput("only-right\r");
        await Task.Delay(500);
        T.Ok((await Js(right, "allText()")).Contains("reply:only-right") && !(await Js(left, "allText()")).Contains("only-right"), "在右邊輸入，只有右邊收到");

        var host = (Grid)T.Fld(tab, "Content")!;
        host.ColumnDefinitions[0].Width = new GridLength(3, GridUnitType.Star); // 拖曳分隔線改的就是這兩欄
        await Task.Delay(300);
        T.Ok(left.ActualWidth > right.ActualWidth * 2.5 && int.Parse(await Js(left, "term.cols")) > int.Parse(await Js(right, "term.cols")), "調整寬度後，兩邊的欄數跟著變");

        T.PickTab(w, tab, "關閉右邊窗格");
        await T.Until(() => Right() == null, 5);
        await Task.Delay(300);
        T.Ok(host.Children.Count == 1 && Math.Abs(left.ActualWidth - full) < 1 && int.Parse(await Js(left, "term.cols")) == columns, "關閉右邊後，左邊恢復原本的寬度");
        T.Ok(left.State == SessionState.Connected && (bool)T.Fld(right, "_closing")!, "左邊還連著，右邊已經中斷");

        right = await OpenRight();
        right.SendInput("exit\r");
        T.Ok(await T.Until(() => right.State == SessionState.Ended, 10) && left.State == SessionState.Connected, "右邊登出，左邊不受影響");
        T.Inv(right, "Reconnect_Click", null, null);
        T.Ok(await T.Until(() => Right() is { State: SessionState.Connected } again && again != right, 20), "右邊可以重新連線");

        var other = await ToolTests.Open(w, server);
        var second = T.Tabs(w).Single(t => T.Fld(t, "View") == other);
        T.PickSplit(w, second);
        await T.Until(() => T.Fld(second, "Split") is SshView { State: SessionState.Connected }, 20);
        var secondRight = (SshView)T.Fld(second, "Split")!;
        T.Inv(w, "CloseTab", second);
        T.Ok((bool)T.Fld(other, "_closing")! && (bool)T.Fld(secondRight, "_closing")!, "關閉分頁時，兩邊都中斷");
        T.Inv(w, "SelectTab", tab);
        T.Inv(w, "CloseSplit", tab);
    }

    /// <summary>右邊開另一台。</summary>
    static async Task SideBySide(MainWindow w, ServerProfile server, SshView left)
    {
        T.Section("兩台主機並排");
        var servers = T.Servers(w);
        ServerProfile test = new() { Kind = ServerKind.Ssh, Name = "test_1", Group = "測試", Host = "localhost", Port = server.Port, User = "t" }, lost = new() { Kind = ServerKind.Ssh, Name = "lost", Host = "127.0.0.9", User = "t", TunnelId = Guid.NewGuid() };
        servers.Add(test);
        servers.Add(lost);
        var tab = T.Tabs(w).Single(t => T.Fld(t, "View") == left);
        var title = (TextBlock)T.Fld(tab, "Title")!;
        string plain = title.Text;
        SshView? Right() => (SshView?)T.Fld(tab, "Split");
        try
        {
            var menu = T.TabMenu(w, tab).Single(m => (string)m.Header == T.Tr("分割窗格")).Items.OfType<MenuItem>().Select(m => (string)m.Header + (m.IsEnabled ? "" : "*")).ToList();
            T.Eq(string.Join("|", menu), string.Join("|", T.Tr("這一台（{0}）").Replace("{0}", server.DisplayName.Replace("_", "__")), "lost", "測試*", "test__1"), "選單列出這一台和其他 SSH 伺服器");
            T.PickSplit(w, tab, "lost");
            await Task.Delay(300);
            T.Ok(Right() == null, "跳板主機不在清單裡：不會改成直接連線");

            CredentialStore.Save(test.KeyHost, test.Port, test.User, "x");
            test.RememberPassword = true;
            var trust = new DialogBot(w, "side-trust", T.IdYes);
            T.PickSplit(w, tab, "test__1");
            T.Ok(await T.Until(() => Right() is { State: SessionState.Connected }, 20), "右邊連上另一台");
            await trust.Done(1);
            await Task.Delay(500);
            var right = Right()!;
            T.Ok(right.Profile == test && left.Profile == server && right.SessionName == "omnihost-side", "左右是不同台，tmux 工作的名稱也不同");
            T.Eq(title.Text, plain + " ｜ test_1", "分頁名稱寫出兩台");
            var host = (Grid)T.Fld(tab, "Content")!;
            var names = host.Children.OfType<Border>().Select(b => ((DockPanel)b.Child).Children.OfType<TextBlock>().Single().Text);
            T.Eq(string.Join("|", names), server.DisplayName + "|test_1", "兩邊上面各自寫是哪一台");
            right.SendInput("only-test\r");
            await Task.Delay(500);
            T.Ok((await Js(right, "allText()")).Contains("reply:only-test") && !(await Js(left, "allText()")).Contains("only-test"), "在右邊輸入，只有右邊收到");
            T.Shot(w, "side-by-side");
            var log = ConnectionLog.Load().Entries.Where(e => e.Server == test.Id).ToList();
            T.Ok(log.Count == 1 && ConnectionLog.IsActive(log[0]), "右邊那一台也有連線記錄");

            // 從右邊打開檔案：是右邊那一台
            int before = T.Tabs(w).Count();
            T.Inv(w, "OpenCounterpart", tab, "/etc", right);
            await T.Until(() => T.Tabs(w).Count() > before, 10);
            var files = T.Tabs(w).Select(t => T.Fld(t, "View")).OfType<SftpView>().Single();
            T.Ok(files.Profile == test, "從右邊打開檔案，是右邊那一台的");
            T.Inv(w, "CloseTab", T.Tabs(w).Single(t => T.Fld(t, "View") == files));
            T.Inv(w, "SelectTab", tab);

            right.SendInput("exit\r");
            await T.Until(() => right.State == SessionState.Ended, 10);
            T.Inv(right, "Reconnect_Click", null, null);
            T.Ok(await T.Until(() => Right() is { State: SessionState.Connected } again && again != right && again.Profile == test, 20), "右邊重新連線，還是同一台");
            host.Children.OfType<Border>().SelectMany(b => ((DockPanel)b.Child).Children.OfType<Button>()).Single().RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            T.Ok(Right() == null && host.Children.Count == 1 && host.RowDefinitions.Count == 0 && title.Text == plain && left.State == SessionState.Connected, "關閉右邊：恢復原本的樣子，左邊還連著");
            T.Ok(ConnectionLog.Load().Entries.Where(e => e.Server == test.Id).All(e => !ConnectionLog.IsActive(e)), "連線記錄也結束了");
            await Reopen(w, server, test);
        }
        finally
        {
            CredentialStore.Delete(test.KeyHost, test.Port);
            servers.Remove(test);
            servers.Remove(lost);
        }
    }

    /// <summary>重開分頁與連線組合：右邊的窗格一起回來。</summary>
    static async Task Reopen(MainWindow w, ServerProfile server, ServerProfile test)
    {
        bool remember = server.RememberPassword;
        server.RememberPassword = true;
        CredentialStore.Save(server.KeyHost, server.Port, server.User, "x");
        string plain = server.Id.ToString("N"), pair = $"{plain}:s{test.Id:N}", self = $"{plain}:s{plain}";
        var before = T.Tabs(w).ToList();
        var active = T.Fld(w, "_active");
        List<object> New() => [.. T.Tabs(w).Except(before)];
        SshView? Side(object t) => (SshView?)T.Fld(t, "Split");
        string Key(object t) => (string)T.Inv(w, "TabKey", t)!;
        var saved = typeof(MainWindow).GetField("_savedTabs", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        object? old = saved.GetValue(w);
        try
        {
            saved.SetValue(w, string.Join("\t", pair, self, $"{plain}:s{Guid.NewGuid():N}"));
            T.Inv(w, "ReopenTabsOnce");
            T.Inv(w, "RestoreLastTabs");
            var tabs = New();
            T.Eq(string.Join("|", tabs.Select(Key)), $"{pair}|{self}|{plain}", "還沒連上就關閉，也記得右邊是哪一台；右邊已刪除的只開左邊");
            foreach (var t in tabs.Take(2))
            {
                T.Inv(w, "SelectTab", t);
                T.Ok(await T.Until(() => Side(t) is { State: SessionState.Connected }, 30), "重開分頁：右邊也連上了 " + Side(t)?.Profile.DisplayName);
            }
            T.Ok(Side(tabs[0])!.Profile == test && Side(tabs[1])!.Profile == server, "右邊是原本那一台");
            T.Eq(Key(tabs[0]) + "|" + Key(tabs[1]), $"{pair}|{self}", "連上後記的內容不變");
            foreach (var t in New()) T.Inv(w, "CloseTab", t);

            // 組合：原本開著的左邊補開右邊；都開著時不重複開
            var set = new ConnectionSet { Name = "並排", Tabs = [pair] };
            ((List<ConnectionSet>)T.Fld(w, "_sets")!).Add(set);
            T.Inv(w, "RefreshSets", false);
            T.Eq(((SetCard)((System.Collections.IList)T.Fld(w, "_setCards")!)[^1]!).Detail, $"{server.DisplayName} ｜ {test.DisplayName}", "組合的說明寫出兩台");
            int count = T.Tabs(w).Count;
            await (Task)T.Inv(w, "OpenSetAsync", set)!;
            T.Ok(await T.Until(() => T.Tabs(w).Any(t => Side(t) is { State: SessionState.Connected } s && s.Profile == test), 20) && T.Tabs(w).Count == count, "左邊已經開著：補開右邊，不多開分頁");
            await (Task)T.Inv(w, "OpenSetAsync", set)!;
            T.Eq(T.Tabs(w).Count, count, "兩邊都開著：不重複開");
            T.Inv(w, "CloseSplit", T.Tabs(w).Single(t => Side(t)?.Profile == test));
            set.Tabs = [pair, plain];
            await (Task)T.Inv(w, "OpenSetAsync", set)!;
            T.Ok(await T.Until(() => T.Tabs(w).Any(t => Side(t) is { State: SessionState.Connected } s && s.Profile == test), 30) && T.Tabs(w).Count == count + 1, "同一台一個有並排、一個沒有：開著的算沒有並排的那個，另外開一個並排的");
        }
        finally
        {
            ((List<ConnectionSet>)T.Fld(w, "_sets")!).RemoveAll(s => s.Name == "並排");
            T.Inv(w, "RefreshSets", false);
            foreach (var t in New()) T.Inv(w, "CloseTab", t);
            foreach (var t in T.Tabs(w).Where(t => Side(t) != null)) T.Inv(w, "CloseSplit", t);
            T.Inv(w, "SelectTab", active);
            saved.SetValue(w, old);
            CredentialStore.Delete(server.KeyHost, server.Port);
            server.RememberPassword = remember;
        }
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out Rect r);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    struct Rect { public int L, T, R, B; }

    static async Task Fullscreen(MainWindow w, SshView ssh)
    {
        T.Section("全螢幕");
        var hwnd = new WindowInteropHelper(w).Handle;
        int cloak = 1;
        if (DwmSetWindowAttribute(hwnd, 13 /* DWMWA_CLOAK */, ref cloak, sizeof(int)) != 0) { T.Ok(false, "視窗藏不起來，不測全螢幕（會蓋住使用者的螢幕）"); return; }
        // 放大與還原時 Windows 會把視窗變成前景，使用者正在打的字會跑過來：每次移動都改成不啟用
        var source = HwndSource.FromHwnd(hwnd)!;
        IntPtr NoActivate(IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled)
        {
            const int flags = 32; // WINDOWPOS.flags 的位置（64 位元）
            if (msg == 0x0046 /* WM_WINDOWPOSCHANGING */) Marshal.WriteInt32(lp, flags, Marshal.ReadInt32(lp, flags) | 0x10 /* SWP_NOACTIVATE */);
            return IntPtr.Zero;
        }
        source.AddHook(NoActivate);
        var tab = T.Tabs(w).Single(t => T.Fld(t, "View") == ssh);
        var titleBar = (FrameworkElement)T.Fld(w, "TitleBar")!;
        var root = (Panel)T.Fld(w, "Root")!;
        bool Hidden() => !root.Children.Contains(titleBar);
        bool stolen = false, already = GetForegroundWindow() == hwnd;
        async Task Settle(Func<bool> done) { await T.Until(done, 5); await Task.Delay(300); stolen |= GetForegroundWindow() == hwnd; }
        bool Covers()
        {
            GetWindowRect(hwnd, out var r);
            var screen = System.Windows.Forms.Screen.FromHandle(hwnd).Bounds;
            return r.L <= screen.Left && r.T <= screen.Top && r.R >= screen.Right && r.B >= screen.Bottom;
        }
        T.Inv(w, "SelectTab", tab);
        GetWindowRect(hwnd, out var normal);
        bool SameSize() { GetWindowRect(hwnd, out var now); return now.Equals(normal); }

        T.PickTab(w, tab, "全螢幕");
        await Settle(Hidden);
        T.Ok(w.WindowState == WindowState.Maximized && Hidden() && Covers(), "進入全螢幕：標題列收起來，蓋住整個螢幕");
        T.Ok(T.TabMenu(w, tab).Any(m => (string)m.Header == T.Tr("離開全螢幕")), "選單變成「離開全螢幕」");
        T.Inv(w, "SelectTab", T.Tabs(w)[0]);
        await Settle(() => !Hidden());
        T.Ok(!Hidden(), "切到首頁時標題列回來");
        T.Inv(w, "SelectTab", tab);
        await Settle(Hidden);
        T.Ok(Hidden(), "切回終端機又收起來");
        T.PickTab(w, tab, "離開全螢幕");
        await Settle(() => w.WindowState == WindowState.Normal);
        T.Ok(w.WindowState == WindowState.Normal && !Hidden() && SameSize(), "離開全螢幕：回到原本的大小");

        SystemCommands.MaximizeWindow(w);
        await Settle(() => w.WindowState == WindowState.Maximized);
        T.Ok(w.WindowState == WindowState.Maximized && !Hidden(), "只是最大化：標題列還在");
        T.PickTab(w, tab, "全螢幕");
        await Settle(Hidden);
        T.PickTab(w, tab, "離開全螢幕");
        await Settle(() => !Hidden());
        T.Ok(w.WindowState == WindowState.Maximized && !Hidden(), "原本是最大化：離開後還是最大化");

        SystemCommands.RestoreWindow(w);
        await Settle(() => w.WindowState == WindowState.Normal);
        T.Eq(w.WindowState, WindowState.Normal, "還原視窗");
        T.PickTab(w, tab, "全螢幕");
        await Settle(Hidden);
        T.Ok(Hidden() && !(bool)T.Fld(w, "_maximizedBeforeFullscreen")!, "從一般大小再進入全螢幕");
        using var browser = (System.Diagnostics.Process)T.Inv(ssh, "Browser")!;
        bool? gone = null;
        void Changed(object? s, EventArgs e) => gone ??= browser.HasExited;
        w.StateChanged += Changed;
        T.Inv(w, "CloseTab", tab);
        await Settle(() => w.WindowState == WindowState.Normal);
        w.StateChanged -= Changed;
        T.Eq(gone, true, "等終端機的瀏覽器程式結束後才還原視窗，不然 Windows 只會做一半");
        T.Ok(w.WindowState == WindowState.Normal && !Hidden() && SameSize(), $"關掉最後一個遠端畫面，自動離開全螢幕，回到原本的大小（{w.WindowState}）");
        T.Log($"  前景視窗：測試前 {already}，測試中 {stolen}");
        source.RemoveHook(NoActivate);
        cloak = 0;
        DwmSetWindowAttribute(hwnd, 13, ref cloak, sizeof(int));
    }

    static async Task SetupKey(MainWindow w, ServerProfile server)
    {
        T.Section("設定免密碼登入");
        string real = SshKeySetup.KeyPath, key = Path.Combine(T.Out, "ssh", "id_ed25519");
        SshKeySetup.KeyPath = key; // 絕對不能用到使用者自己的金鑰
        var commands = new List<string>();
        bool installs = true;
        var (exec, accept) = (MiniSsh.Exec, MiniSsh.Accept);
        MiniSsh.Exec = c => { if (!c.Contains("authorized_keys")) return null; lock (commands) commands.Add(c); return installs ? "" : null; };
        async Task<List<string>> Setup()
        {
            lock (commands) commands.Clear();
            var bot = new DialogBot(w, "key", T.IdOk, T.IdOk); // 開始前的說明、最後的結果
            T.Inv(w, "ServerSetupKey_Click", new Button { DataContext = server }, null);
            return await bot.Done(20);
        }
        bool Unchanged() => server is { SshKeyFile: "", RememberPassword: true } && CredentialStore.Load(server.KeyHost, server.Port) == "test-key-pass";
        try
        {
            server.RememberPassword = true;
            CredentialStore.Save(server.KeyHost, server.Port, server.User, "test-key-pass");

            MiniSsh.Accept = (_, p) => p == "test-key-pass"; // 只接受密碼，不接受金鑰
            var texts = await Setup();
            T.Ok(texts.Count == 2 && texts[0].Contains(key), "開始前寫出會用哪個金鑰");
            string pub = File.Exists(key + ".pub") ? File.ReadAllText(key + ".pub").Trim() : "";
            T.Ok(File.Exists(key) && SshKeySetup.IsSafePublicKey(pub), "沒有金鑰就自動產生");
            T.Ok(commands.Count == 1 && commands[0].Contains(pub) && commands[0].Contains("grep -qxF"), "把公鑰加進伺服器，已經加過就不重複加");
            T.Ok(texts[^1].Contains(T.Tr("沒有變更任何設定。\n\n{0}").Split('\n')[0]) && Unchanged(), "金鑰登入失敗：設定和已存的密碼都不變");

            MiniSsh.Accept = null;
            installs = false;
            texts = await Setup();
            T.Ok(texts[^1].Contains(T.Tr("伺服器上加入公鑰失敗：")) && Unchanged(), "公鑰加不進去：寫出原因，設定和密碼都不變");

            installs = true;
            MiniSsh.LastMethod = "";
            texts = await Setup();
            T.Eq(MiniSsh.LastMethod, "publickey", "改設定前，先用金鑰登入一次確認");
            T.Ok(server.SshKeyFile == key && !server.RememberPassword && CredentialStore.Load(server.KeyHost, server.Port) == null, "成功後改用金鑰，刪掉已存的密碼");
            T.Has(File.ReadAllText(Path.Combine(T.Data, "servers.json")), "id_ed25519", "設定有存檔");
            T.Eq(File.ReadAllText(key + ".pub").Trim(), pub, "再做一次用同一把金鑰，不重新產生");
            var view = await ToolTests.Open(w, server);
            T.Ok(view.State == SessionState.Connected && MiniSsh.LastMethod == "publickey", "之後用金鑰連線");
            T.Inv(w, "CloseTab", T.Tabs(w).Single(t => T.Fld(t, "View") == view));

            async Task<bool> Refused(string content)
            {
                File.WriteAllText(key + ".pub", content);
                try { await SshKeySetup.EnsureKeyAsync(key); return false; }
                catch (IOException) { return true; }
            }
            T.Ok(await Refused("ssh-ed25519 AAAA x'; rm -rf ~ #") && await Refused(pub + "\nssh-ed25519 AAAA") && !await Refused(pub), "公鑰檔裡夾帶其他內容就不用");
            File.Delete(key + ".pub");
            bool missing = false;
            try { await SshKeySetup.EnsureKeyAsync(key); } catch (IOException) { missing = true; }
            T.Ok(missing && File.Exists(key), "只有私鑰、沒有公鑰檔：說明原因，不蓋掉私鑰");
        }
        finally
        {
            CredentialStore.Delete(server.KeyHost, server.Port);
            (server.SshKeyFile, server.RememberPassword) = ("", false);
            (MiniSsh.Exec, MiniSsh.Accept, SshKeySetup.KeyPath) = (exec, accept, real);
        }
    }
}
