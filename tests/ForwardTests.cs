using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using OmniHost;

/// <summary>SSH 的三種 Port 轉送：真的建立連線、傳一次資料（都在 127.0.0.1，對象是測試用的 SSH 伺服器）。</summary>
static class ForwardTests
{
    static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); int port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return port; }

    static IEnumerable<TextBlock> Labels(DependencyObject root, Style style) => Enumerable.Range(0, System.Windows.Media.VisualTreeHelper.GetChildrenCount(root))
        .Select(i => System.Windows.Media.VisualTreeHelper.GetChild(root, i)).SelectMany(o => o is TextBlock { IsVisible: true } t && t.Style == style ? [t] : Labels(o, style));

    /// <summary>視窗裡文字被切掉的勾選方塊。</summary>
    static List<string> Cut(DependencyObject root)
    {
        var found = new List<string>();
        void Walk(DependencyObject o, CheckBox? box)
        {
            if (o is UIElement { IsVisible: false }) return;
            box = o as CheckBox ?? box;
            if (box != null && o is TextBlock t && t.Text == box.Content as string)
            {
                bool cut = false;
                for (DependencyObject p = t; p != box; p = System.Windows.Media.VisualTreeHelper.GetParent(p)) cut |= p is FrameworkElement f && System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(f) != null;
                if (cut || System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(box) != null || t.TranslatePoint(new Point(t.ActualWidth, 0), box).X > box.ActualWidth + 0.6) found.Add(t.Text);
            }
            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(o); i++) Walk(System.Windows.Media.VisualTreeHelper.GetChild(o, i), box);
        }
        Walk(root, null);
        return found;
    }

    static async Task<TcpClient> Connect(int port) { var c = new TcpClient(); await c.ConnectAsync(IPAddress.Loopback, port); return c; }

    static async Task<string> Line(Stream s)
    {
        using var timeout = new CancellationTokenSource(5000);
        var text = new StringBuilder();
        var b = new byte[1];
        while (await s.ReadAsync(b, timeout.Token) == 1 && b[0] != '\n') text.Append((char)b[0]);
        return text.ToString();
    }

    public static async Task Run(MainWindow w)
    {
        var server = T.Servers(w).Single(s => s.Kind == ServerKind.Ssh);
        int local = FreePort(), socks = FreePort();
        // 遠端轉送的目的地：這台電腦上的服務，收到 PING 回 PONG
        var service = new TcpListener(IPAddress.Loopback, 0);
        service.Start();
        int target = ((IPEndPoint)service.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            using var c = await service.AcceptTcpClientAsync();
            if (await Line(c.GetStream()) == "PING") await c.GetStream().WriteAsync("PONG"u8.ToArray());
            await Task.Delay(3000);
        });
        var taken = new TcpListener(IPAddress.Loopback, 0); // 已經被占用的 Port
        taken.Start();
        int busy = ((IPEndPoint)taken.LocalEndpoint).Port;
        MiniSsh.RefusePort = 9001;
        server.Forwards = $"{local}:db:5432, D{socks}, R9000:localhost:{target}, R9001:localhost:{target}, {busy}:80";
        var view = await UiTests.ConnectSsh(w);
        if (view == null) return;

        T.Section("Port 轉送");
        var web = (Microsoft.Web.WebView2.Wpf.WebView2)T.Fld(view, "Web")!;
        string toast = "";
        for (int i = 0; i < 50 && toast.Length == 0; i++)
        {
            await Task.Delay(100);
            toast = System.Text.Json.JsonSerializer.Deserialize<string>(await web.CoreWebView2.ExecuteScriptAsync("document.getElementById('toast').textContent"))!;
        }
        T.Log("  提示：" + T.OneLine(toast));
        T.Eq(((List<string>)T.Fld(view, "_forwards")!).Count, 3, "可以的三組都開始了");
        T.Ok(toast.Contains($"localhost:{local} → db:5432") && toast.Contains($"localhost:{socks}") && toast.Contains($"localhost:9000 → localhost:{target}"), "提示列出開始的轉送");
        T.Has(toast, T.Tr("{0}：伺服器拒絕（Port 已被使用，或伺服器不允許遠端轉送）").Split("{0}")[1], "伺服器不允許的遠端轉送有說明");
        T.Has(toast, busy.ToString(), "被占用的本機 Port 有說明");
        T.Has((string)T.Prop(view, "Detail")!, "SOCKS", "分頁提示也列出轉送");
        T.Shot(w, "forwards");

        using (var c = await Connect(local))
        {
            T.Eq(await Line(c.GetStream()), "db:5432", "本機轉送：經由 SSH 連到 db:5432");
            await c.GetStream().WriteAsync("hi\n"u8.ToArray());
            T.Eq(await Line(c.GetStream()), "hi", "資料來回正常");
        }
        using (var c = await Connect(socks))
        {
            var s = c.GetStream();
            await s.WriteAsync(new byte[] { 5, 1, 0 });
            var reply = new byte[2];
            await s.ReadExactlyAsync(reply);
            T.Ok(reply is [5, 0], "SOCKS5 握手，不需要帳密");
            var host = "intra.example"u8.ToArray();
            await s.WriteAsync((byte[])[5, 1, 0, 3, (byte)host.Length, .. host, 0, 80]);
            reply = new byte[10];
            await s.ReadExactlyAsync(reply);
            T.Ok(reply[1] == 0, "SOCKS 代理接受連線");
            T.Eq(await Line(s), "intra.example:80", "主機名稱交給遠端去查，不在這台電腦查");
        }
        MiniSsh.OpenRemote(9000);
        T.Ok(await T.Until(() => MiniSsh.RemoteGot.Length > 0, 5) && MiniSsh.RemoteGot == "PONG", "遠端轉送：從遠端連進來，到得了這台電腦的服務，也收得到回應：" + MiniSsh.RemoteGot);
        T.Eq(MiniSsh.RemoteForwards[9000].Address, "127.0.0.1", "遠端只聽它自己的 127.0.0.1，不對外開放");
        foreach (int port in new[] { local, socks })
            T.Ok(System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(e => e.Port == port).All(e => e.Address.Equals(IPAddress.Loopback)), $"這台電腦的 Port {port} 也只聽 127.0.0.1");

        var six = new TcpListener(IPAddress.IPv6Loopback, 0);
        six.Start();
        T.Eq((string)T.Static("SshView", "LocalTarget", "localhost", ((IPEndPoint)six.LocalEndpoint).Port)!, "::1", "服務只聽 ::1 時，localhost 用 IPv6");
        T.Eq((string)T.Static("SshView", "LocalTarget", "localhost", target)!, "127.0.0.1", "其他情況用 IPv4");
        T.Eq((string)T.Static("SshView", "LocalTarget", "nas", target)!, "nas", "不是 localhost 的不動");
        six.Stop();

        T.Inv(w, "CloseTab", T.Tabs(w).First(t => ReferenceEquals(T.Fld(t, "View"), view)));
        T.Ok(await T.Until(() => !System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == local || e.Port == socks), 5), "關閉分頁後不再聽這些 Port");
        taken.Stop();
        service.Stop();

        T.Section("編輯視窗");
        var dialog = new ServerDialog(server, [], []) { Owner = w, ShowActivated = false };
        dialog.Loaded += async (_, _) =>
        {
            await Task.Delay(300);
            ((TextBox)T.Fld(dialog, "ForwardBox")!).Text = "R9000";
            T.Inv(dialog, "Save_Click", dialog, new RoutedEventArgs());
            T.Has(((TextBlock)T.Fld(dialog, "ErrorText")!).Text, "R9000:localhost:3000", "格式不對時舉例說明");
            T.Ok(((TextBox)T.Fld(dialog, "ForwardBox")!).IsVisible, "自動切到有問題的「網路」分區");
            var sections = (ListBox)T.Fld(dialog, "Sections")!;
            double height = 0;
            ((TextBlock)T.Fld(dialog, "ErrorText")!).Visibility = Visibility.Collapsed;
            for (int i = 3; i >= 0; i--)
            {
                sections.SelectedIndex = i;
                await Task.Delay(200);
                if (i == 3) height = dialog.ActualHeight;
                T.Ok(Math.Abs(dialog.ActualHeight - height) < 1, $"切換分區時視窗高度不變（{dialog.ActualHeight:0}）");
                T.Shot(dialog, "server-section-" + i);
            }
            // 介面字型較寬時，勾選方塊的文字要換行，不能切掉
            var font = dialog.FontFamily;
            dialog.FontFamily = new System.Windows.Media.FontFamily("Verdana, Microsoft JhengHei UI");
            dialog.FontSize = 16;
            foreach (int i in new[] { 0, 1 })
            {
                sections.SelectedIndex = i;
                await Task.Delay(200);
                T.Shot(dialog, "server-wide-font-" + i);
                T.Eq(string.Join("、", Cut(dialog)), "", $"字型較寬時，第 {i + 1} 區的勾選文字沒有被切掉");
                T.Eq(string.Join("、", Labels(dialog, (Style)dialog.FindResource("Label")).Where(t => System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(t) != null).Select(t => t.Text)), "", $"字型較寬時，第 {i + 1} 區左邊的標籤沒有被切掉");
            }
            dialog.FontFamily = font;
            dialog.ClearValue(Control.FontSizeProperty);
            sections.SelectedIndex = 2;
            ((TextBox)T.Fld(dialog, "ForwardBox")!).Text = "D1080, R9000:localhost:3000";
            ((ComboBox)T.Fld(dialog, "StatusBox")!).SelectedIndex = 2;
            await Task.Delay(200);
            T.Shot(dialog, "server-forwards");
            T.Inv(dialog, "Save_Click", dialog, new RoutedEventArgs());
        };
        T.Ok(dialog.ShowDialog() == true && server.Forwards == "D1080, R9000:localhost:3000", "正確的格式可以存檔");
        T.Eq(server.HostStatusBar, false, "主機狀態選「不顯示」有存起來");
        server.HostStatusBar = null;

        await Jump(w, server.Port);
        await ShellOnJump(w, server.Port);
    }

    /// <summary>經由跳板主機連線：成功的情況，以及每一段失敗時的說明。</summary>
    /// <summary>跳板主機不允許轉接，改成在上面執行 ssh：每個功能都要到目標，不能停在跳板主機。</summary>
    static async Task ShellOnJump(MainWindow w, int sshPort)
    {
        T.Section("從跳板主機執行 ssh 登入");
        var gw = new TunnelProfile { Name = "gw2", Host = "127.0.0.1", Port = sshPort, User = "j", RememberPassword = true };
        ((List<TunnelProfile>)T.Fld(w, "_tunnels")!).Add(gw);
        CredentialStore.Save(gw.Host, gw.Port, gw.User, "jump-pass");
        var manager = (TunnelManager)T.Fld(w, "_tunnelManager")!;
        var onJump = new System.Collections.Concurrent.ConcurrentQueue<string>(); // 落在跳板主機上的指令：應該永遠是空的
        MiniSsh.Exec = c => { onJump.Enqueue(c); return "JUMP"; };
        MiniSsh.Refuse = _ => (1, "open failed");
        var far = MiniSsh.Targets["10.9.8.7"] = new MiniSsh.Target { Password = "t'g t密", Exec = c => c == "empty" ? "" : c == "nope" ? null : c.StartsWith("hang") ? Hang() : "TARGET:" + c };
        static string Hang() { Thread.Sleep(4000); return "late"; }
        var p = new ServerProfile { Kind = ServerKind.Ssh, Name = "far", Host = "10.9.8.7", Port = 22, User = "u", TunnelId = gw.Id, SshOnJump = true };
        T.Servers(w).Add(p);
        async Task<SshView> Open(string shot, string pass, params int[] answers)
        {
            var before = T.Tabs(w).ToList();
            var bot = new DialogBot(w, shot, answers);
            _ = T.Inv(w, "ConnectToAsync", p, false, null, pass, 0, -1, true, null, null, 0, null);
            SshView? view = null;
            T.Ok(await T.Until(() => (view = T.Tabs(w).Except(before).Select(t => T.Fld(t, "View")).OfType<SshView>().FirstOrDefault()) is { State: not SessionState.Connecting }, 40), shot + "：有結果");
            await bot.Done(1);
            return view!;
        }
        void Close(ISessionView view) { if (T.Tabs(w).FirstOrDefault(t => ReferenceEquals(T.Fld(t, "View"), view)) is { } tab) T.Inv(w, "CloseTab", tab); }

        // 給真的 ssh 與 sh 驗證用
        File.WriteAllText(Path.Combine(T.Out, "ssh-on-jump.txt"), JumpSsh.Command(p, "exec /bin/sh", "OMNIHOST-0123"));
        File.WriteAllText(Path.Combine(T.Out, "ssh-on-jump.sh"), string.Concat(new[] { "echo \"it's\" $0; echo err >&2; exit 3", ":", "printf 'a\n\n'; cat", "echo 中文\necho 2" }.Select((c, i) => JumpCommands.Script(c, i + "-t"))));

        var known = new Dictionary<string, string>();
        var early = await MultiRun.RunAsync(p, gw, manager, known, "df -h", default);
        T.Eq(early.Problem, T.Tr("還沒信任主機金鑰，請先連線一次"), "還沒信任目標的金鑰：背景執行不會自己答應");
        T.Eq(far.Prompts, 0, "沒信任金鑰就沒有走到輸入密碼");

        lock (MiniSsh.Typed) MiniSsh.Typed.Clear();
        var view = await Open("via-ok", far.Password, T.IdYes);
        T.Eq(view.State, SessionState.Connected, "登入目標，開出終端機：" + view.EndError);
        await Task.Delay(400);
        T.Shot(w, "via-ok");
        T.Inv(view, "Send", "ls 中\r");
        T.Ok(await T.Until(() => MiniSsh.TypedText.Contains("ls 中\r"), 5), "打的字送到目標");
        T.Ok(!MiniSsh.TypedText.Contains(far.Password), "密碼沒有送進目標的終端機");
        string screen = (string)T.Inv(view, "Tail")!;
        T.Has(screen, "Target-MOTD", "看得到目標的登入訊息");
        T.Lacks(screen, "OMNIHOST-", "登入的記號不會顯示出來");
        T.Lacks(screen, "password", "詢問密碼的過程不會顯示出來");
        T.Ok(MultiRun.KnownHosts(Path.Combine(T.Data, "known_hosts.txt")).TryGetValue(p.HostKeyName, out var fp) && fp == far.Fingerprint, "記住目標的金鑰指紋");

        var remote = (RemoteCommands)T.Fld(view, "_remote")!;
        int logins = far.Logins;
        var many = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => Task.Run(() => remote.Run($"echo '{i}'\nx", 8))));
        T.Eq(string.Join("|", many.Select(m => m.Output)), string.Join("|", Enumerable.Range(0, 5).Select(i => $"TARGET:echo '{i}'\nx")), "同時要求的指令各自拿到自己的輸出");
        T.Eq(await Task.Run(() => remote.Run("empty", 8)), new RemoteCommands.Result("", "", 0), "沒有輸出的指令");
        T.Eq(await Task.Run(() => remote.Run("nope", 8)), new RemoteCommands.Result("", "not found", 127), "錯誤輸出和結束代碼分得開");
        T.Eq(far.Logins, logins + 1, "另外執行指令只多登入一次，之後重複使用");
        bool timedOut = false;
        try { await Task.Run(() => remote.Run("hang", 1)); } catch (TimeoutException) { timedOut = true; }
        T.Ok(timedOut, "指令太久：逾時");
        T.Eq((await Task.Run(() => remote.Run("after", 8))).Output, "TARGET:after", "逾時之後重新登入，不會拿到上一個指令的輸出");

        known = MultiRun.KnownHosts(Path.Combine(T.Data, "known_hosts.txt"));
        T.Eq(MultiRun.Blocked(p, known), T.Tr("沒有記住密碼"), "沒有記住密碼不能在背景執行");
        CredentialStore.Save(p.KeyHost, p.Port, p.User, far.Password);
        T.Eq(MultiRun.Blocked(p, known), "", "記住密碼後可以對多台主機執行");
        var r = await MultiRun.RunAsync(p, gw, manager, known, "df -h", default);
        T.Eq((r.Output, r.ExitCode), ("TARGET:df -h", (int?)0), "對多台主機執行：結果是目標的：" + r.Problem);
        var rows = await OverviewDialog.QueryAllAsync([p], [gw], manager, known, [], false, null, default);
        T.Eq(rows[0].Problem, T.Tr("讀不到用量，可能不是 Linux"), "主機總覽也問目標（假目標沒有用量可讀）");
        r = await MultiRun.RunAsync(p, null, manager, known, "reboot", default);
        T.Ok(r.ExitCode == null && r.Problem == T.Tr("找不到設定的跳板主機，請編輯伺服器重新選擇"), "找不到跳板主機：不執行");
        var lost = new ServerProfile { Kind = ServerKind.Ssh, Host = "127.0.0.46", Port = 1, User = "u", TunnelId = Guid.NewGuid() }; // 一般的轉接，跳板主機不在清單裡
        r = await MultiRun.RunAsync(lost, null, manager, known, "reboot", default);
        T.Eq(r.Problem, T.Tr("找不到設定的跳板主機，請編輯伺服器重新選擇"), "轉接用的跳板主機不在清單裡：說明原因，不會改成直接連線");
        using (var stop = new CancellationTokenSource(500))
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            r = await MultiRun.RunAsync(p, gw, manager, known, "hang", stop.Token);
            T.Ok(r.ExitCode == null && clock.ElapsedMilliseconds < 3500, $"按停止馬上停（{clock.ElapsedMilliseconds} ms）：{r.Problem}");
        }
        far.Fail = "ssh: connect to host 10.9.8.7 port 22: No route to host";
        r = await MultiRun.RunAsync(p, gw, manager, known, "reboot", default);
        T.Ok(r.ExitCode == null && r.Problem.Contains("No route to host"), "跳板主機連不到目標：附上 ssh 的說明，不執行：" + T.OneLine(r.Problem));
        var fails = await Open("via-unreachable", far.Password);
        T.Has(fails.EndError ?? "", "No route to host", "終端機也說明原因");
        T.Shot(w, "via-unreachable");
        Close(fails);
        far.Fail = null;
        far.Password = "changed";
        int prompts = far.Prompts;
        r = await MultiRun.RunAsync(p, gw, manager, known, "reboot", default);
        T.Ok(r is { ExitCode: null, Refused: true } && far.Prompts == prompts + 1, "密碼不對：只試一次，不重試：" + r.Problem);

        // 檔案（SFTP）不支援：直接說明，不能打開跳板主機的檔案
        T.Eq(MultiRun.Blocked(p, known, files: true), SshView.NoFiles, "上傳到多台：不能選");
        int tabs = T.Tabs(w).Count;
        await (Task)T.Inv(w, "ConnectToAsync", p, true, null, "x", 0, -1, true, null, null, 0, null)!;
        T.Eq(T.Tabs(w).Count, tabs, "不會開檔案分頁");
        T.Ok(!p.HasFiles && !p.CanSetupKey, "選單沒有檔案與免密碼登入");

        T.Eq(string.Join("|", onJump), "", "整個過程沒有任何指令在跳板主機上執行");
        T.Inv(view, "Send", "exit\r");
        T.Ok(await T.Until(() => view.State == SessionState.Ended, 10) && !view.EndedWithError, "輸入 exit：正常結束，不會自動重連");
        Close(view);

        var leases = new List<TunnelLease>();
        for (int i = 0; i < 5; i++) leases.Add(await manager.ShellAsync(gw, default));
        T.Eq(leases.Select(l => l.Ssh).Distinct().Count(), 2, "同時使用的人多時再開一條連線，不超過伺服器的工作階段上限");
        T.Eq(manager.UsersOf(gw.Id), 5, "使用人數算得對");
        foreach (var l in leases) l.Dispose();
        T.Eq(manager.UsersOf(gw.Id), 0, "都用完就關掉");

        T.Section("從跳板主機執行 ssh：設定");
        p.SshOnJump = false;
        var dialog = new ServerDialog(p, [gw], []) { Owner = w, ShowActivated = false };
        dialog.Loaded += async (_, _) =>
        {
            var (sections, box, error) = ((ListBox)T.Fld(dialog, "Sections")!, (CheckBox)T.Fld(dialog, "JumpShellBox")!, (TextBlock)T.Fld(dialog, "ErrorText")!);
            sections.SelectedIndex = 2;
            await Task.Delay(300);
            T.Ok(box.IsVisible, "選了跳板主機：看得到選項");
            box.IsChecked = true;
            ((TextBox)T.Fld(dialog, "ForwardBox")!).Text = "D1080";
            T.Inv(dialog, "Save_Click", dialog, new RoutedEventArgs());
            T.Eq(error.Text, T.Tr("從跳板主機執行 ssh 登入時不能用 Port 轉送，請清空"), "不能同時用 Port 轉送");
            ((TextBox)T.Fld(dialog, "ForwardBox")!).Text = "";
            error.Visibility = Visibility.Collapsed;
            await Task.Delay(200);
            T.Shot(dialog, "via-dialog");
            ((ComboBox)T.Fld(dialog, "TunnelBox")!).SelectedIndex = 0;
            await Task.Delay(100);
            T.Ok(!box.IsVisible, "沒有跳板主機：不顯示");
            ((ComboBox)T.Fld(dialog, "TunnelBox")!).SelectedIndex = 1;
            T.Inv(dialog, "Save_Click", dialog, new RoutedEventArgs());
        };
        T.Ok(dialog.ShowDialog() == true && p.UsesJumpShell, "存下設定");
        T.Has(System.Text.Json.JsonSerializer.Serialize(p), "\"SshOnJump\":true", "寫進設定檔");

        CredentialStore.Delete(p.KeyHost, p.Port);
        CredentialStore.Delete(gw.Host, gw.Port);
        T.Servers(w).Remove(p);
        MiniSsh.Exec = null;
        MiniSsh.Refuse = null;
        MiniSsh.Targets.Clear();
    }

    static async Task Jump(MainWindow w, int sshPort)
    {
        var tunnels = (List<TunnelProfile>)T.Fld(w, "_tunnels")!;
        var gw = new TunnelProfile { Name = "gw", Host = "127.0.0.1", Port = sshPort, User = "j", RememberPassword = true };
        tunnels.Add(gw);
        CredentialStore.Save(gw.Host, gw.Port, gw.User, "x");

        async Task<ISessionView> Open(ServerKind kind, string host, int port, string shot, Func<ISessionView, bool> done, bool trust = false)
        {
            var p = new ServerProfile { Kind = kind, Name = shot, Host = host, Port = port, User = "u", TunnelId = gw.Id };
            T.Servers(w).Add(p);
            var bot = new DialogBot(w, shot, trust ? [T.IdYes] : []); // 第一次連到目標：信任主機金鑰
            _ = T.Inv(w, "ConnectToAsync", p, false, null, "x", 0, -1, true, null, null, 0, null);
            ISessionView? view = null;
            T.Ok(await T.Until(() => (view = T.Tabs(w).Select(t => T.Fld(t, "View")).OfType<ISessionView>().FirstOrDefault(v => v.Profile == p)) != null && done(view), 40), shot + "：有結果");
            await bot.Done(1);
            T.Shot(w, shot);
            return view!;
        }
        async Task<string> Fails(ServerKind kind, string host, int port, string shot)
        {
            var view = await Open(kind, host, port, shot, v => v.State == SessionState.Ended);
            string error = (string?)T.Prop(view, "EndError") ?? "";
            T.Log("  " + T.OneLine(error));
            Close(view);
            return error;
        }
        void Close(ISessionView view) => T.Inv(w, "CloseTab", T.Tabs(w).First(t => ReferenceEquals(T.Fld(t, "View"), view)));
        string F(string key, params object[] args) => string.Format(T.Tr(key), args);

        T.Section("經由跳板主機連線");
        MiniSsh.Relay = true;
        var ok = await Open(ServerKind.Ssh, "127.0.0.1", sshPort, "jump-ok", v => v.State != SessionState.Connecting, trust: true);
        T.Eq(ok.State, SessionState.Connected, "經由跳板主機登入目標，開出終端機");
        Close(ok);
        MiniSsh.Relay = false;

        T.Section("經由跳板主機連線失敗的說明");
        MiniSsh.Refuse = _ => (1, "open failed");
        string why = await Fails(ServerKind.Ssh, "10.9.8.7", 22, "jump-prohibited");
        T.Has(why, "AllowTcpForwarding", "跳板主機不允許轉接：說明要請管理員檢查的設定");
        T.Has(why, "10.9.8.7:22", "寫出要連的目標");
        T.Has(why, "SSH-2.0-MiniTest", "寫出已經登入跳板主機");
        T.Has(why, "open failed", "附上跳板主機的原文");
        MiniSsh.Refuse = _ => (2, "Connection refused");
        T.Has(await Fails(ServerKind.Vnc, "10.9.8.7", 5900, "jump-refused"), T.Tr("目標主機拒絕連線：服務可能沒有執行，或 Port 不對。"), "目標拒絕連線");
        MiniSsh.Refuse = _ => (2, "Name or service not known");
        T.Has(await Fails(ServerKind.Ssh, "intra.example", 22, "jump-name"), T.Tr("跳板主機找不到這個主機名稱，請改填 IP 位址，或確認名稱在跳板主機上查得到。"), "跳板主機查不到名稱");
        T.Has(await Fails(ServerKind.Rdp, "intra.example", 3389, "jump-rdp"), "Name or service not known", "RDP 也有說明");
        var multi = await MultiRun.RunAsync(new ServerProfile { Kind = ServerKind.Ssh, Host = "10.9.8.7", User = "u", TunnelId = gw.Id }, gw, (TunnelManager)T.Fld(w, "_tunnelManager")!, new Dictionary<string, string>(), "uptime", default);
        T.Has(multi.Problem, "Name or service not known", "對多台主機執行也有說明");
        MiniSsh.Refuse = null;
        T.Has(await Fails(ServerKind.Vnc, "10.9.8.7", 5900, "jump-reached"), F("跳板主機「{0}」連得到 {1}，是連到目標之後才失敗：", "gw", "10.9.8.7:5900"), "連得到目標但之後失敗：分得出來");

        MiniSsh.Refuse = _ => (0, "");
        var manager = (TunnelManager)T.Fld(w, "_tunnelManager")!;
        using (var lease = await manager.ForwardAsync(gw, "10.9.8.7", 22, default))
            T.Has(await lease.ExplainAsync("x"), F("跳板主機「{0}」連不到 {1}：等了 {2} 秒沒有回應。", "gw", "10.9.8.7:22", 10), "目標沒有回應：等 10 秒後說明");
        MiniSsh.Refuse = null;

        MiniSsh.Accept = (_, _) => false;
        T.Has(await Fails(ServerKind.Ssh, "10.9.8.7", 22, "jump-login"), "password", "跳板主機登入失敗：附上伺服器的回應");
        MiniSsh.Accept = null;
        gw.Port = FreePort();
        CredentialStore.Save(gw.Host, gw.Port, gw.User, "x");
        gw.RememberPassword = true;
        T.Has(await Fails(ServerKind.Ssh, "10.9.8.7", 22, "jump-down"), F("連不到跳板主機「{0}」（{1}:{2}）：", "gw", "127.0.0.1", gw.Port), "連不到跳板主機本身：說清楚是跳板主機");
    }
}
