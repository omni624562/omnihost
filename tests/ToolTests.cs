using System.IO;
using System.Windows;
using System.Windows.Controls;
using OmniHost;

/// <summary>SSH 終端機的工具：斷線後接回工作（tmux）、指令片段的變數、斷線原因、背景分頁提醒、對多台主機執行指令。</summary>
static class ToolTests
{
    static SshView[] Terminals(MainWindow w) => T.Tabs(w).Select(t => T.Fld(t, "View")).OfType<SshView>().ToArray();

    public static async Task Run(MainWindow w)
    {
        var server = T.Servers(w).Single(s => s.Kind == ServerKind.Ssh);
        await KeepSession(w, server);
        await Variables(w);
        await Snippets(w, server);
        await Ending(w, server);
        await SaveText(w, server);
        await Highlight(w, server);
    }

    /// <summary>同時用到好幾台主機的功能；和上面分開跑，一組才不會太久。</summary>
    /// <summary>先連一次，主機金鑰才會記下來。</summary>
    static async Task<ServerProfile> Trusted(MainWindow w)
    {
        var server = T.Servers(w).Single(s => s.Kind == ServerKind.Ssh);
        var trust = new DialogBot(w, "trust", T.IdYes);
        await Open(w, server);
        await trust.Done(1);
        T.Inv(w, "CloseTab", T.Tabs(w)[^1]);
        return server;
    }

    public static async Task RunMany(MainWindow w)
    {
        var server = await Trusted(w);
        await AfterUpdate(w, server);
        await Alerts(w, server);
        await Multi(w, server);
        await UploadMany(w, server);
    }

    public static async Task RunOverview(MainWindow w)
    {
        var server = await Trusted(w);
        await Overview(w, server);
        await Watch(w, server);
    }

    static async Task AfterUpdate(MainWindow w, ServerProfile server)
    {
        T.Section("更新後重開分頁");
        var saved = typeof(MainWindow).GetField("_savedTabs", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        object? before = saved.GetValue(w);
        int tabs = T.Tabs(w).Count();
        bool remember = server.RememberPassword;
        server.RememberPassword = true;
        CredentialStore.Save(server.KeyHost, server.Port, server.User, "x");
        saved.SetValue(w, server.Id.ToString("N") + "\t" + Guid.NewGuid().ToString("N"));
        T.Inv(w, "RestoreLastTabs");
        T.Eq(T.Tabs(w).Count(), tabs, "一般啟動、沒開「啟動時重開上次的分頁」：不重開");
        T.Inv(w, "ReopenTabsOnce");
        T.Inv(w, "RestoreLastTabs");
        T.Eq(T.Tabs(w).Count(), tabs + 1, "更新後的那一次：重開分頁，已刪除的伺服器略過");
        T.Inv(w, "SelectTab", T.Tabs(w)[^1]); // 終端機第一次顯示時才連線
        T.Ok(await T.Until(() => T.Fld(T.Tabs(w)[^1], "View") is ISessionView { State: SessionState.Connected }, 30), "切過去就連線");
        T.Inv(w, "RestoreLastTabs");
        T.Eq(T.Tabs(w).Count(), tabs + 1, "只重開一次");
        T.Inv(w, "CloseTab", T.Tabs(w)[^1]);
        CredentialStore.Delete(server.KeyHost, server.Port);
        server.RememberPassword = remember;
        saved.SetValue(w, before);
    }

    static async Task SaveText(MainWindow w, ServerProfile server)
    {
        T.Section("終端機內容存成 Markdown");
        var ssh = await Open(w, server);
        var web = (Microsoft.Web.WebView2.Wpf.WebView2)T.Fld(ssh, "Web")!;
        await web.CoreWebView2.ExecuteScriptAsync("window.done = 0; term.write('\\x1bc\\x1b[31m第一行\\x1b[0m\\r\\n' + 'x'.repeat(term.cols + 20) + '\\r\\nDB_PASSWORD=hunter2\\r\\n```\\r\\n' + Array.from({ length: 300 }, (_, i) => 'line' + i).join('\\r\\n') + '\\r\\n', () => { window.done = 1; })");
        for (int i = 0; i < 50 && await web.CoreWebView2.ExecuteScriptAsync("window.done") != "1"; i++) await Task.Delay(50);
        string md = await ssh.ExportTextAsync();
        File.WriteAllText(Path.Combine(T.Out, "terminal.md"), md);
        T.Ok(md.StartsWith("# ") && md.Contains(ssh.Profile.Address), "開頭有主機與時間");
        T.Ok(md.Contains("````\n第一行\nxxx") && md.EndsWith("\n````\n"), "內容在程式碼區塊裡，沒有顏色控制碼，內容有反引號時外框加長");
        T.Ok(md.Contains("\nline0\n") && md.Contains("\nline299\n"), "包含已經捲上去的內容");
        T.Ok(System.Text.RegularExpressions.Regex.IsMatch(md, "\nx{" + (int.Parse(await web.CoreWebView2.ExecuteScriptAsync("term.cols")) + 20) + "}\n"), "自動折行的接回同一行");
        T.Lacks(md, "hunter2", "密碼遮住");

        var save = T.TabMenu(w, T.Fld(w, "_active")!).Single(m => (string)m.Header == T.Tr("存下終端機內容"));
        T.Eq(string.Join("|", save.Items.OfType<MenuItem>().Select(m => (string)m.Header)), T.Tr("把目前內容存成 Markdown…") + "|" + T.Tr("從現在開始記錄（文字檔）"), "分頁選單的「存下終端機內容」");
    }

    static async Task UploadMany(MainWindow w, ServerProfile server)
    {
        T.Section("把檔案傳到多台主機");
        ServerProfile Copy(string name, string host) => new() { Kind = ServerKind.Ssh, Name = name, Host = host, Port = server.Port, User = "t" };
        ServerProfile web1 = Copy("web-1", "127.0.0.1"), web2 = Copy("web-2", "localhost"), down = Copy("db-down", "127.0.0.1");
        down.Port = 1;
        ServerProfile[] all = [web1, web2, down];
        string known = Path.Combine(T.Out, "known-upload.txt"), real = File.ReadAllLines(Path.Combine(T.Data, "known_hosts.txt")).First(l => l.StartsWith("ssh:")).Split(' ', 2)[1];
        File.WriteAllLines(known, all.Select(s => $"ssh:{s.KeyHost}:{s.Port} {real}"));
        string from = Directory.CreateDirectory(Path.Combine(T.Out, "deploy")).FullName, file = Path.Combine(from, "app.conf"), folder = Directory.CreateDirectory(Path.Combine(from, "conf.d", "sub")).Parent!.FullName;
        File.WriteAllText(file, "v2");
        File.WriteAllText(Path.Combine(folder, "a.conf"), "a");
        File.WriteAllText(Path.Combine(folder, "sub", "b.conf"), "b");
        string? Remote(string path) { lock (MiniSftp.Files) return MiniSftp.Files.TryGetValue(path, out var n) ? System.Text.Encoding.UTF8.GetString(n.Data) : null; }
        try
        {
            foreach (var s in all) CredentialStore.Save(s.KeyHost, s.Port, s.User, "x");
            MiniSftp.Files["/srv"] = new() { Dir = true };
            var d = new MultiRunDialog(all, [], (TunnelManager)T.Fld(w, "_tunnelManager")!, known, [file, folder], "/srv") { Owner = w, ShowActivated = false };
            var v = d.View;
            d.Show();
            var boxes = ((StackPanel)T.Fld(v, "Hosts")!).Children.OfType<Border>().Select(b => ((DockPanel)b.Child).Children.OfType<CheckBox>().Single()).ToDictionary(b => System.Windows.Automation.AutomationProperties.GetName(b));
            var target = (TextBox)T.Fld(v, "CommandBox")!;
            var run = (Button)T.Fld(v, "RunButton")!;
            var summary = (TextBlock)T.Fld(v, "Summary")!;
            void Click() => run.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            async Task Finish() { await T.Until(() => T.Fld(v, "_cts") == null, 30); await Task.Delay(200); }
            async Task<string> Asked(string shot, int answer)
            {
                var bot = new DialogBot(w, shot, answer);
                Click();
                string text = (await bot.Done(10)).Single();
                await Finish();
                return text;
            }
            T.Ok(d.Title == T.Tr("把檔案傳到多台主機") && ((TextBlock)T.Fld(v, "FilesText")!).Text.Contains("app.conf") && boxes.Values.All(b => b.IsChecked == false), "寫出要傳哪些，主機要自己勾");
            await Task.Delay(200);
            T.Shot(d, "upload-many-start");
            boxes["web-1"].IsChecked = true;
            target.Text = "~/x";
            T.Ok(!run.IsEnabled, "不是完整路徑不能上傳");
            target.Text = "/srv/none";
            Click();
            await Finish();
            T.Ok(v.AllText().Contains("/srv/none") && Remote("/srv/none/app.conf") == null, "沒有那個資料夾：寫出原因，不自己建立");

            target.Text = "/srv";
            boxes["web-2"].IsChecked = boxes["db-down"].IsChecked = true;
            Click();
            await Finish();
            T.Ok(Remote("/srv/app.conf") == "v2" && Remote("/srv/conf.d/a.conf") == "a" && Remote("/srv/conf.d/sub/b.conf") == "b", "檔案、資料夾和子資料夾都傳過去");
            T.Eq(summary.Text, T.Tr("{0} 台成功，{1} 台沒有成功").Replace("{0}", "2").Replace("{1}", "1"), "連不上的不影響其他台");
            T.Shot(d, "upload-many");

            boxes["db-down"].IsChecked = false;
            File.WriteAllText(file, "v3");
            string asked = await Asked("upload-many-cancel", T.IdCancel);
            T.Ok(asked.Contains("web-1") && asked.Contains("web-2") && asked.Contains("app.conf") && asked.Contains("conf.d"), "已經有同名的：先列出哪幾台、哪些項目");
            T.Ok(Remote("/srv/app.conf") == "v2" && v.AllText().Contains(T.Tr("已取消，沒有上傳")), "取消就不傳");
            lock (MiniSftp.Files) MiniSftp.Files.Remove("/srv/conf.d/a.conf");
            await Asked("upload-many-skip", T.IdNo);
            T.Ok(Remote("/srv/app.conf") == "v2" && Remote("/srv/conf.d/a.conf") == null, "略過：同名的都不動");
            await Asked("upload-many-yes", T.IdYes);
            T.Ok(Remote("/srv/app.conf") == "v3" && Remote("/srv/conf.d/a.conf") == "a", "選覆寫才蓋掉");

            // 傳到一半按停止
            string big = Path.Combine(from, "big.bin");
            File.WriteAllBytes(big, new byte[12 << 20]);
            d.Close();
            d = new MultiRunDialog(all, [], (TunnelManager)T.Fld(w, "_tunnelManager")!, known, [big], "/srv") { Owner = w, ShowActivated = false };
            v = d.View;
            d.Show();
            ((StackPanel)T.Fld(v, "Hosts")!).Children.OfType<Border>().Select(b => ((DockPanel)b.Child).Children.OfType<CheckBox>().Single()).First(b => System.Windows.Automation.AutomationProperties.GetName(b) == "web-1").IsChecked = true;
            run = (Button)T.Fld(v, "RunButton")!;
            T.Inv(v, "Refresh");
            MiniSftp.Hold = true;
            Click();
            await T.Until(() => { lock (MiniSftp.Files) return MiniSftp.Files.TryGetValue("/srv/big.bin", out var n) && n.Data.Length > 5 << 20; }, 20);
            Click();
            MiniSftp.Hold = false;
            await Finish();
            T.Ok(v.AllText().Contains("/srv/big.bin") && v.AllText().Contains(T.Tr("✕ 沒有成功")), "傳到一半停止：寫出哪個檔案可能不完整");
            d.Close();
        }
        finally
        {
            MiniSftp.Hold = false;
            foreach (var s in all) CredentialStore.Delete(s.KeyHost, s.Port);
        }
    }

    static async Task Multi(MainWindow w, ServerProfile server)
    {
        T.Section("對多台主機執行指令");
        foreach (var (cmd, want) in new[] { ("uptime", true), ("df -h", true), ("systemctl status nginx", true), ("systemctl restart nginx", false), ("rm -rf /tmp/x", false), ("df -h | sh", false),
            ("uptime; reboot", false), ("ls $(reboot)", false), ("cat a > b", false), ("uptime & reboot", false), ("sudo apt update", false), ("uptime\nreboot", false) })
            T.Eq(MultiRun.IsQuery(cmd), want, $"「{cmd.Replace("\n", "↵")}」{(want ? "是" : "不是")}單純查詢");

        ServerProfile Copy(string name, string host, string group) => new() { Kind = ServerKind.Ssh, Name = name, Host = host, Port = server.Port, User = "t", Group = group };
        ServerProfile web1 = Copy("web-1", "127.0.0.1", "正式"), web2 = Copy("web-2", "localhost", "正式"), fresh = Copy("new-host", "127.0.0.9", ""), noPassword = Copy("no-password", "127.0.0.8", "");
        var down = Copy("db-down", "127.0.0.1", "");
        down.Port = 1;
        ServerProfile[] all = [web1, web2, fresh, noPassword, down];
        ServerProfile[] saved = [web1, web2, fresh, down];
        string path = Path.Combine(T.Out, "known.txt"), real = File.ReadAllLines(Path.Combine(T.Data, "known_hosts.txt")).First(l => l.StartsWith("ssh:")).Split(' ', 2)[1];
        File.WriteAllLines(path, [$"ssh:{web1.KeyHost}:{web1.Port} {real}", $"ssh:{web2.KeyHost}:{web2.Port} {real}", $"ssh:{noPassword.KeyHost}:{noPassword.Port} {real}", $"ssh:{down.KeyHost}:1 {real}"]);
        try
        {
            foreach (var s in saved) CredentialStore.Save(s.KeyHost, s.Port, s.User, "x");
            var ran = new List<string>();
            MiniSsh.Exec = c => { lock (ran) ran.Add(c); return c == "uptime" ? " 10:00 up 3 days, load average: 0.10\n" : null; };
            var d = new MultiRunView(all, [], (TunnelManager)T.Fld(w, "_tunnelManager")!, path, "正式");
            var host = new Window { Owner = w, ShowActivated = false, Width = 1000, Height = 640, Content = d };
            host.Show();
            var boxes = ((StackPanel)T.Fld(d, "Hosts")!).Children.OfType<Border>().Select(b => ((DockPanel)b.Child).Children.OfType<CheckBox>().Single()).ToDictionary(b => System.Windows.Automation.AutomationProperties.GetName(b));
            var command = (TextBox)T.Fld(d, "CommandBox")!;
            var run = (Button)T.Fld(d, "RunButton")!;
            var summary = (TextBlock)T.Fld(d, "Summary")!;
            void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            async Task Finish() { await T.Until(() => T.Fld(d, "_cts") == null, 30); await Task.Delay(200); }
            T.Ok(boxes["web-1"].IsChecked == true && boxes["web-2"].IsChecked == true && boxes["db-down"].IsChecked == false, "從群組打開：只勾選那一組");
            T.Ok(!boxes["new-host"].IsEnabled && !boxes["no-password"].IsEnabled, "沒信任過主機金鑰、沒記住密碼的不能選");
            T.Ok(!run.IsEnabled, "還沒輸入指令不能執行");

            command.Text = "uptime";
            Click(run); // 單純查詢：不必確認
            await Finish();
            T.Eq(ran.Count(c => c == "uptime"), 2, "兩台都執行了");
            T.Eq(summary.Text, T.Tr("{0} 台都成功").Split("||")[^1].Replace("{0}", "2"), "都成功");

            boxes["db-down"].IsChecked = true;
            command.Text = "systemctl restart nginx";
            var bot = new DialogBot(w, "multi-cancel", T.IdCancel);
            Click(run);
            string asked = (await bot.Done(1)).Single();
            T.Ok(asked.Contains("web-1") && asked.Contains("web-2") && asked.Contains("db-down") && asked.Contains("systemctl restart nginx"), "會更改主機的指令：先列出主機確認");
            T.Ok(!ran.Contains("systemctl restart nginx"), "取消就不執行");
            bot = new DialogBot(w, "multi-yes", T.IdYes);
            Click(run);
            await bot.Done(1);
            await Finish();
            string text = d.AllText();
            T.Eq(ran.Count(c => c == "systemctl restart nginx"), 2, "確認後才執行");
            T.Ok(text.Contains("## web-1") && text.Contains("127") && text.Contains("## db-down\n" + T.Tr("✕ 沒有成功") + "\n"), "結束代碼與連不上的原因都看得到");

            command.Text = "uptime";
            Click(run);
            await Finish();
            T.Shot(host, "multi-run");
            foreach (var (theme, palette) in new[] { ("dark", ""), ("light", "forest") })
            {
                Appearance.Set(new(theme, Palette: palette));
                await Task.Delay(300);
                T.Shot(host, "multi-run-" + theme + palette);
            }
            Appearance.Set(new());
            T.Eq(summary.Text, T.Tr("{0} 台成功，{1} 台沒有成功").Replace("{0}", "2").Replace("{1}", "1"), "連不上的算沒有成功");

            // 比對：web-1、web-2 誰拿到哪一份不固定，所以只看分組
            var compare = (Button)T.Fld(d, "CompareButton")!;
            var groups = (StackPanel)T.Fld(d, "Groups")!;
            string Same(int n) => T.Tr("{0} 台相同").Split("||")[^1].Replace("{0}", n.ToString());
            string Differ(int n) => T.Tr("{0} 台不同").Split("||")[n == 1 ? 0 : ^1].Replace("{0}", n.ToString());
            string[] Marked(int i) => [.. ((StackPanel)((Border)groups.Children[i]).Child).Children.OfType<RichTextBox>().Single().Document.Blocks.Where(b => b.BorderThickness.Left > 0)
                .Select(b => new System.Windows.Documents.TextRange(b.ContentStart, b.ContentEnd).Text)];
            Click(compare);
            await Task.Delay(300);
            T.Has(summary.Text, Same(2) + T.Tr("、") + Differ(1), "比對：兩台結果相同，連不上的另外一組");
            T.Ok(groups.IsVisible && groups.Children.Count == 2 && !((UIElement)T.Fld(d, "Results")!).IsVisible, "相同的歸成一張");
            T.Eq(Marked(1).Length, 0, "沒有執行完的不標不同的行");
            T.Shot(host, "multi-compare");
            string md = d.ExportText();
            File.WriteAllText(Path.Combine(T.Out, "multi-export.md"), md);
            T.Ok(md.Contains("```\nuptime\n```") && md.Contains("## " + Same(2) + "\n\nweb-1" + T.Tr("、") + "web-2 · " + T.Tr("✓ 成功")) && System.Text.RegularExpressions.Regex.Matches(md, "load average").Count == 1, "匯出：寫出指令，相同的結果只寫一次");
            var done = (List<(ServerProfile Server, string Status, string Output, int? Code)>)T.Fld(d, "_done")!;
            var kept = done.ToList();
            void Results(params string[] outputs) { done.Clear(); done.AddRange(outputs.Select((o, i) => (all[i], "", o, (int?)0))); T.Inv(d, "ShowGroups"); }
            Results("a\nb\nc\n", "a\r\nb\r\nc", "a\nX\nY\nc", "a\nc");
            T.Eq(string.Join("|", Marked(1)).ReplaceLineEndings("\n"), "X\nY", "只標出不同的行；換行方式不同不算");
            var note = ((StackPanel)((Border)groups.Children[2]).Child).Children.OfType<TextBlock>().Single();
            T.Ok(Marked(2).Length == 0 && note.ToolTip as string == "b", "只是少了幾行時，寫出少了什麼");
            Results("a", "b", "c");
            T.Ok(summary.Text.EndsWith(T.Tr("每台的結果都不同")) && Enumerable.Range(0, 3).All(i => Marked(i).Length == 0), "每台都不同時不標顏色");
            Results("NAME=\"Ubuntu\"\nVERSION=\"24.04.3 LTS\"\nID=ubuntu", "NAME=\"Ubuntu\"\nVERSION=\"24.04.3 LTS\"\nID=ubuntu", "NAME=\"Ubuntu\"\nVERSION=\"22.04.5 LTS\"\nID=ubuntu", "NAME=\"Ubuntu\"\nID=ubuntu");
            foreach (string theme in new[] { "light", "dark" })
            {
                Appearance.Set(new(theme));
                await Task.Delay(300);
                T.Shot(host, "multi-compare-" + theme);
            }
            Appearance.Set(new());
            done.Clear();
            done.AddRange(kept);
            Click(run);
            T.Ok(((UIElement)T.Fld(d, "Results")!).Visibility == Visibility.Visible && ((UIElement)T.Fld(d, "Groups")!).Visibility == Visibility.Collapsed && !compare.IsEnabled, "執行中看得到每一台的進度");
            await Finish();
            T.Ok(groups.IsVisible && groups.Children.Count == 2, "執行完回到比對");
            Click((Button)T.Fld(d, "StackButton")!);
            T.Ok(!groups.IsVisible && summary.Text == T.Tr("{0} 台成功，{1} 台沒有成功").Replace("{0}", "2").Replace("{1}", "1"), "回到上下排列");

            // 結果填滿視窗、單獨放大一台
            MiniSsh.Exec = _ => string.Concat(Enumerable.Range(1, 60).Select(i => $"-rw-r--r-- 1 nan nan {i * 1000,9} Dec 21 08:0{i % 10} a-rather-long-file-name-{i}.tar.gz\n"));
            boxes["db-down"].IsChecked = false;
            command.Text = "ls -al";
            Click(run);
            await Finish();
            var scroll = (ScrollViewer)T.Fld(d, "Scroll")!;
            var grid = (System.Windows.Controls.Primitives.UniformGrid)T.Fld(d, "Results")!;
            var frames = grid.Children.OfType<Border>().ToList();
            Button ZoomButton(Border f) => ((DockPanel)((Border)((DockPanel)f.Child).Children[0]).Child).Children.OfType<Button>().Single();
            double Lowest() => ((FrameworkElement)((DockPanel)frames[^1].Child).Children[1]).TranslatePoint(new Point(0, ((FrameworkElement)((DockPanel)frames[^1].Child).Children[1]).ActualHeight), scroll).Y;
            T.Ok(scroll.ScrollableHeight == 0 && Lowest() > scroll.ActualHeight - 40, $"兩台：填滿視窗高度（{Lowest():0} / {scroll.ActualHeight:0}）");
            T.Shot(host, "multi-fill");
            double full = frames[0].ActualWidth;
            T.Ok(Math.Abs(full + 10 - scroll.ViewportWidth) < 2, "預設上下排列：每台和視窗同寬");
            Click((Button)T.Fld(d, "SideButton")!);
            await Task.Delay(200);
            double half = frames[0].ActualWidth;
            T.Ok(half < full * 0.55 && scroll.ScrollableHeight == 0 && Lowest() > scroll.ActualHeight - 40, "並排：一列兩台，填滿高度");
            T.Shot(host, "multi-side");
            Click(ZoomButton(frames[1]));
            await Task.Delay(300);
            T.Ok(!frames[0].IsVisible && frames[1].ActualWidth > half * 1.8, "放大：只剩那一台，寬度加倍");
            T.Shot(host, "multi-zoom");
            var esc = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(d)!, 0, System.Windows.Input.Key.Escape) { RoutedEvent = UIElement.PreviewKeyDownEvent };
            command.RaiseEvent(esc);
            await Task.Delay(300);
            T.Ok(esc.Handled && d.IsVisible && frames.All(f => f.IsVisible), "Esc 回到全部的結果");
            host.Height = 400;
            boxes["db-down"].IsChecked = true;
            Click(run);
            await Finish();
            T.Ok(scroll.ScrollableHeight > 0 && grid.Children.OfType<Border>().All(f => f.ActualHeight >= 240), "視窗矮、台數多：每台保持看得清楚的高度，改用捲動");

            // 主機金鑰換了：不登入
            var known = (Dictionary<string, string>)T.Fld(d, "_known")!;
            known[$"ssh:{web1.KeyHost}:{web1.Port}"] = "SHA256:other";
            var r = await MultiRun.RunAsync(web1, null, (TunnelManager)T.Fld(w, "_tunnelManager")!, known, "uptime", default);
            T.Ok(r.ExitCode == null && r.Problem == T.Tr("主機金鑰和上次記錄的不同，沒有登入"), "主機金鑰不同就不登入");
            // 停止
            using var release = new ManualResetEventSlim(); // 指令要 15 秒；電腦很忙時登入會慢，但遠比等指令跑完快
            MiniSsh.Exec = _ => { release.Wait(15000); return ""; };
            var stop = new CancellationTokenSource(500);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            r = await MultiRun.RunAsync(web2, null, (TunnelManager)T.Fld(w, "_tunnelManager")!, known, "sleep 9", stop.Token);
            T.Ok(r.ExitCode == null && clock.ElapsedMilliseconds < 8000, $"按停止馬上停，不等指令跑完（{clock.ElapsedMilliseconds} ms）：{r.Problem}");
            release.Set();
            host.Close();
            await MultiTab(w, web1, web2);
        }
        finally
        {
            foreach (var s in saved) CredentialStore.Delete(s.KeyHost, s.Port);
            MiniSsh.Exec = null;
        }
    }

    /// <summary>「多台執行」分頁：執行中可以切到別的分頁，結果留著；關閉時停止。</summary>
    static async Task MultiTab(MainWindow w, ServerProfile web1, ServerProfile web2)
    {
        T.Section("多台執行的分頁");
        var servers = T.Servers(w);
        servers.Add(web1);
        using var release = new ManualResetEventSlim();
        try
        {
            File.AppendAllLines(Path.Combine(T.Data, "known_hosts.txt"), [$"ssh:{web2.KeyHost}:{web2.Port} " + File.ReadAllLines(Path.Combine(T.Data, "known_hosts.txt")).First(l => l.StartsWith("ssh:")).Split(' ', 2)[1]]);
            object home = T.Fld(w, "_home")!;
            int before = T.Tabs(w).Count();
            T.Inv(w, "OpenMultiRun", (string?)null);
            var tab = T.Fld(w, "_active")!;
            var view = (MultiRunView)T.Fld(tab, "Content")!;
            Dictionary<string, CheckBox> Boxes() => ((StackPanel)T.Fld(view, "Hosts")!).Children.OfType<Border>().Select(b => ((DockPanel)b.Child).Children.OfType<CheckBox>().Single()).ToDictionary(b => System.Windows.Automation.AutomationProperties.GetName(b));
            void Run() => ((Button)T.Fld(view, "RunButton")!).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            T.Ok(((TextBlock)T.Fld(tab, "Title")!).Text == T.Tr("多台執行") && T.Tabs(w).Count() == before + 1 && view.IsVisible, "開成分頁");
            Boxes()["web-1"].IsChecked = true;
            servers.Add(web2); // 分頁開著的時候新增的伺服器
            T.Inv(w, "SelectTab", home);
            T.Inv(w, "OpenMultiRun", (string?)null);
            T.Ok(T.Tabs(w).Count() == before + 1 && Boxes().ContainsKey("web-2") && Boxes()["web-1"].IsChecked == true, "已經開著就切過去；列出新的伺服器，勾選保留");
            T.Inv(w, "OpenMultiRun", "正式");
            T.Ok(Boxes()["web-1"].IsChecked == true && Boxes()["web-2"].IsChecked == true, "從群組打開：改勾那一組");

            MiniSsh.Exec = _ => { release.Wait(15000); return "Filesystem      Size  Used Avail Use% Mounted on\n/dev/sda1        98G   61G   33G  66% /\n"; };
            ((TextBox)T.Fld(view, "CommandBox")!).Text = "df -h";
            Run();
            T.Inv(w, "SelectTab", home);
            T.Ok(view.Running && !view.IsVisible, "執行中可以切到別的分頁");
            var bot = new DialogBot(w, "multi-tab-close", T.IdCancel);
            T.Inv(w, "UserCloseTab", tab);
            await bot.Done(1);
            T.Ok(view.Running && T.Tabs(w).Contains(tab), "執行中關閉會先問；取消就繼續執行");
            release.Set();
            await T.Until(() => !view.Running, 30);
            T.Inv(w, "SelectTab", tab);
            T.Eq(System.Text.RegularExpressions.Regex.Matches(view.AllText(), "/dev/sda1").Count, 2, "切回來結果還在");
            await Task.Delay(300);
            T.Shot(w, "multi-tab");
            Appearance.Set(new("dark"));
            await Task.Delay(300);
            T.Shot(w, "multi-tab-dark");
            Appearance.Set(new());

            T.Inv(w, "FillTabMenu", tab);
            var items = ((Border)T.Fld(tab, "Header")!).ContextMenu.Items.OfType<MenuItem>().Select(i => i.Header.ToString()).ToList();
            T.Ok(items.Count == 3 && items[^1] == T.Tr("關閉分頁"), "右鍵選單只有關閉的項目：" + string.Join("、", items));
            release.Reset();
            Run();
            bot = new DialogBot(w, "multi-tab-stop", T.IdYes);
            T.Inv(w, "UserCloseTab", tab);
            await bot.Done(1);
            T.Ok(!T.Tabs(w).Contains(tab), "確認後關閉分頁");
            // 用過的指令：關掉分頁再打開也還在
            T.Inv(w, "OpenMultiRun", (string?)null);
            var again = (MultiRunView)T.Fld(T.Fld(w, "_active")!, "Content")!;
            var box = (TextBox)T.Fld(again, "CommandBox")!;
            await T.Until(() => PresentationSource.FromVisual(box) != null);
            string Press(System.Windows.Input.Key key)
            {
                box.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(box), 0, key) { RoutedEvent = UIElement.PreviewKeyDownEvent });
                return box.Text;
            }
            var used = (List<string>)typeof(MultiRunView).GetField("_used", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            T.Eq(used.Count(c => c == "df -h"), 1, "同一個指令只記一次");
            used.Clear();
            used.AddRange(["uptime", "df -h"]);
            box.Text = "打到一半";
            T.Eq(string.Join("|", new[] { System.Windows.Input.Key.Up, System.Windows.Input.Key.Up, System.Windows.Input.Key.Up, System.Windows.Input.Key.Down, System.Windows.Input.Key.Down, System.Windows.Input.Key.Down }.Select(Press)),
                 "df -h|uptime|uptime|df -h|打到一半|打到一半", "↑↓ 找回用過的指令，↓ 到底回到原本打的字");
            T.Inv(w, "UserCloseTab", T.Fld(w, "_active"));
            T.Ok(await T.Until(() => !view.Running, 8), "主機上的指令也停止等待");
        }
        finally
        {
            release.Set();
            servers.Remove(web1);
            servers.Remove(web2);
        }
    }

    internal static async Task RightClickMenu(MainWindow w, ServerProfile server)
    {
        T.Section("終端機的右鍵選單");
        T.Ok(SshView.OpensMenu(false) && !SshView.OpensMenu(true), "預設：右鍵跳出選單，Shift＋右鍵直接複製或貼上");
        SshView.RightClickMenu = false;
        T.Ok(!SshView.OpensMenu(false) && SshView.OpensMenu(true), "設定關閉後相反");
        SshView.RightClickMenu = true;
        foreach (var (text, path) in new[] { ("/var/log/a.log", "/var/log/a.log"), (" '~/x y' ", null), ("\"/etc/hosts\",", "/etc/hosts"), ("~", "~"), ("~/a", "~/a"), ("etc/hosts", null), ("/a\n/b", null) })
            T.Eq((string?)T.Static("MainWindow", "RemotePathIn", text), path, "路徑：" + text.Replace("\n", "⏎"));

        var ssh = await Open(w, server);
        var web = (Microsoft.Web.WebView2.Wpf.WebView2)T.Fld(ssh, "Web")!;
        async Task<string> Js(string code) => System.Text.Json.JsonSerializer.Deserialize<string>(await web.CoreWebView2.ExecuteScriptAsync($"String({code})"))!;
        // 按右鍵並等選單出現；別的視窗搶走焦點時選單會自己關掉，再按一次
        async Task<ContextMenu> Menu()
        {
            for (int i = 0; i < 5; i++)
            {
                await Js("document.getElementById('term').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 120, clientY: 90 }))");
                if (await T.Until(() => T.Fld(ssh, "_menu") is ContextMenu { IsOpen: true }, 2)) { await Task.Delay(300); if (T.Fld(ssh, "_menu") is ContextMenu m) return m; }
            }
            throw new Exception("右鍵選單沒有出現");
        }
        string Names(ContextMenu m) => string.Join("|", m.Items.OfType<MenuItem>().Select(i => i.Header));
        string Tr(string names) => string.Join("|", names.Split('|').Select(T.Tr));
        async Task Pick(ContextMenu m, string name)
        {
            var item = m.Items.OfType<MenuItem>().Single(i => i.Header as string == T.Tr(name));
            m.IsOpen = false;
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Task.Delay(400);
        }
        await Js("term.write('\\x1bcsee /logs/z_dir\\r\\nsecond line\\r\\n$ ')");
        await Task.Delay(300);

        var menu = await Menu();
        T.Eq(Names(menu), Tr("貼上|全選|指令片段|搜尋|清除畫面"), "沒有選取時的選單");
        T.Shot(((System.Windows.Interop.HwndSource)PresentationSource.FromVisual(menu)!).Handle, "terminal-menu");
        await Js("document.getElementById('term').dispatchEvent(new MouseEvent('mousedown', { bubbles: true }))");
        T.Ok(await T.Until(() => !menu.IsOpen, 3), "點終端機就收起選單");

        await Pick(await Menu(), "全選");
        T.Has(await Js("term.getSelection()"), "second line", "全選");
        menu = await Menu();
        bool Enabled(string name) => menu.Items.OfType<MenuItem>().Single(i => i.Header as string == T.Tr(name)).IsEnabled;
        T.Ok(!Enabled("放進輸入列") && !Enabled("搜尋這段文字") && Enabled("複製"), "選了多行：不能放進輸入列（會直接執行）");
        menu.IsOpen = false;

        await Js("term.select(4, 0, 11)");
        menu = await Menu();
        T.Has(Names(menu), Tr("複製|貼上|放進輸入列|搜尋這段文字"), "有選取時的選單");
        T.Has(Names(menu), T.Tr("在檔案（SFTP）開啟"), "選取的是路徑：可以用 SFTP 開啟");
        T.Shot(((System.Windows.Interop.HwndSource)PresentationSource.FromVisual(menu)!).Handle, "terminal-menu-selected");
        lock (MiniSsh.Typed) MiniSsh.Typed.Clear();
        await Pick(menu, "放進輸入列");
        T.Eq(MiniSsh.TypedText, "/logs/z_dir", "放進輸入列，沒有按 Enter");
        await Js("term.select(4, 0, 11)");
        await Pick(await Menu(), "搜尋這段文字");
        T.Ok(await Js("document.getElementById('q').value") == "/logs/z_dir" && (await Js("document.getElementById('count').textContent")).EndsWith(" / " + await Js("matches.length")) && await Js("matches.length") != "0", "直接搜尋選取的文字");
        await Js("closeSearch()");

        // 路徑：資料夾直接進去，檔案到它的資料夾並選取
        MiniSftp.Files["/logs"] = new() { Dir = true };
        MiniSftp.Files["/logs/z_dir"] = new() { Dir = true };
        MiniSftp.Files["/logs/z_dir/app.log"] = new();
        await Js("term.select(4, 0, 11)");
        await Pick(await Menu(), "在檔案（SFTP）開啟");
        SftpView? files = null;
        T.Ok(await T.Until(() => (files = T.Tabs(w).Select(t => T.Fld(t, "View")).OfType<SftpView>().LastOrDefault()) != null && (string)T.Fld(files, "_remotePath")! == "/logs/z_dir", 20), "開啟檔案分頁並到選取的資料夾");
        await files!.OpenPathAsync("/logs/z_dir/app.log");
        T.Ok((string)T.Fld(files, "_remotePath")! == "/logs/z_dir" && ((ListView)T.Fld(files, "RemoteList")!).SelectedItem is FileItem { Name: "app.log" }, "檔案：到它的資料夾並選取");

        T.Inv(w, "SelectTab", T.Tabs(w).Single(t => T.Fld(t, "View") == ssh));
        await Js("term.clearSelection()");
        await Pick(await Menu(), "清除畫面");
        T.Lacks(await Js("allText()"), "second line", "清除畫面");
        foreach (var tab in T.Tabs(w).Where(t => T.Fld(t, "View") == files || T.Fld(t, "View") == ssh).ToList()) T.Inv(w, "CloseTab", tab);
    }

    static async Task Highlight(MainWindow w, ServerProfile server)
    {
        T.Section("標出關鍵字、往上捲的行數");
        var ssh = await Open(w, server);
        var web = (Microsoft.Web.WebView2.Wpf.WebView2)T.Fld(ssh, "Web")!;
        async Task<string> Js(string code) => System.Text.Json.JsonSerializer.Deserialize<string>(await web.CoreWebView2.ExecuteScriptAsync($"String({code})"))!;
        async Task Write(string js) { await Js("window.done = 0"); await Js($"term.write({js}, () => {{ window.done = 1; }})"); for (int i = 0; i < 60 && await Js("window.done") != "1"; i++) await Task.Delay(50); await Task.Delay(300); }
        // 標到的字：行內容的那一段＋顏色
        const string marked = "marks.map(m => [m.marker.line, m.x, term.buffer.active.getLine(m.marker.line).translateToString(true, m.x, m.x + m.width), m.color]).sort((a, b) => a[0] - b[0] || a[1] - b[1]).map(m => m[2] + (m[3] === term.options.theme.brightRed ? '!' : '?')).join(' ')";
        await Write("'\\x1bcnginx: error upstream\\r\\nWARNING: disk 91%\\r\\n😀 job failed\\r\\n0 errors, no failures\\r\\n\\x1b[32merror\\x1b[0m own colour\\r\\nterror stderr_errors\\r\\n備份失敗，警告\\r\\n'");
        T.Eq(await Js(marked), "error! WARNING? failed! 失敗! 警告?", "標出錯誤與警告；「0 errors」、已經上色的、字的一部分不標");
        // 上色的字在畫面上是一字一個 span：收集每一行裡亮紅色的字
        T.Eq(await Js("[0, 3, 4].map(y => [...document.querySelectorAll('.xterm-rows > div')[y].querySelectorAll('span')].filter(e => getComputedStyle(e).color === 'rgb(231, 72, 86)').map(e => e.textContent).join('')).join('/')"), "error//", "畫面上真的變色，不該標的與已經上色的不動");
        T.Eq(await Js("allText().split('\\n')[0]"), "nginx: error upstream", "內容不變");
        T.Shot(w, "highlight");
        await Write("Array.from({ length: 6000 }, (_, i) => 'error ' + i).join('\\r\\n') + '\\r\\n'");
        int n = int.Parse(await Js("marks.length")), rows = int.Parse(await Js("term.rows")), length = int.Parse(await Js("term.buffer.active.length"));
        T.Ok(n > 5 && n <= rows, $"只標看得見的幾行（{n} 個）");
        T.Ok(length == 5000 + rows, $"預設往上捲 5,000 行（{length}）");
        await Js("term.scrollLines(-100)");
        await Task.Delay(300);
        T.Eq(await Js("marks.every(m => m.marker.line >= term.buffer.active.viewportY && m.marker.line < term.buffer.active.viewportY + term.rows) && marks.length === term.rows"), "true", "往上捲時跟著標");
        await Write("'\\x1b[?1049h\\x1b[Hplain text\\r\\nfatal: in tmux'"); // tmux、less 等使用的另一個畫面
        T.Eq(await Js(marked), "fatal!", "tmux 等全螢幕程式裡也會標，不留下原本畫面的");
        await Write("'\\x1b[?1049l'");

        (server.TerminalHighlight, server.TerminalScrollback) = (false, 1000);
        ssh.ApplyAppearance();
        await Task.Delay(400);
        T.Ok(await Js("marks.length") == "0" && await Js("term.options.scrollback") == "1000", "關掉就不標；行數立刻套用");
        var d = new ServerDialog(server, [], []) { Owner = w, ShowActivated = false };
        d.Show();
        ((ListBox)T.Fld(d, "Sections")!).SelectedIndex = 1;
        await Task.Delay(300);
        var box = (ComboBox)T.Fld(d, "ScrollbackBox")!;
        T.Ok(box.IsVisible && (string)box.SelectedItem == T.Tr("{0} 行").Replace("{0}", "1,000") && ((CheckBox)T.Fld(d, "HighlightBox")!).IsChecked == false, "伺服器設定讀到目前的值");
        T.Shot(d, "server-highlight");
        box.SelectedIndex = 2;
        ((CheckBox)T.Fld(d, "HighlightBox")!).IsChecked = true;
        try { T.Inv(d, "Save_Click", null, null); } catch (InvalidOperationException) { } // 不是用 ShowDialog 開的
        d.Close();
        T.Ok(server is { TerminalHighlight: true, TerminalScrollback: 20000 }, "存下選擇");
        server.TerminalScrollback = 5000;
        foreach (var t in T.Tabs(w).Skip(1).ToList()) T.Inv(w, "CloseTab", t);
    }

    static async Task Overview(MainWindow w, ServerProfile server)
    {
        T.Section("主機總覽");
        ServerProfile Copy(string name, string host) => new() { Kind = ServerKind.Ssh, Name = name, Host = host, Port = server.Port, User = "t" };
        ServerProfile full = Copy("備份主機", "127.0.0.1"), high = Copy("網站主機", "localhost"), fine = Copy("NAS", "127.1"), other = Copy("router", "127.0.1"), noPassword = Copy("開發機", "127.0.0.4"), down = Copy("測試機", "127.0.0.1");
        down.Port = 1;
        ServerProfile[] saved = [full, high, fine, other, down];
        ServerProfile[] all = [fine, noPassword, down, other, high, full, new() { Kind = ServerKind.Vnc, Name = "vnc", Host = "127.0.0.5" }];
        string path = Path.Combine(T.Out, "known-overview.txt"), real = File.ReadAllLines(Path.Combine(T.Data, "known_hosts.txt")).First(l => l.StartsWith("ssh:")).Split(' ', 2)[1];
        File.WriteAllLines(path, saved.Append(noPassword).Select(s => $"ssh:{s.KeyHost}:{s.Port} {real}"));
        // MiniSsh 不知道是哪一台：一次只查一台，照順序給不同的用量
        string Usage(int cpu, int mem, int disk) => $"cpu 0 0 0 1000 0 0 0 0\nomnihost-next\n0.10 0.20 0.30 1/100 999\n5443200.00 100.00\nMemTotal: 1000000 kB\nMemAvailable: {1000000 - mem * 10000} kB\ncpu {cpu} 0 0 {1100 - cpu} 0 0 0 0\n4\n" +
            $"Filesystem 1024-blocks Used Available Capacity Mounted on\n/dev/sda1 1000000 {disk * 10000} {1000000 - disk * 10000} {disk}% /\n";
        try
        {
            foreach (var s in saved) CredentialStore.Save(s.KeyHost, s.Port, s.User, "x");
            ServerProfile? chosen = null;
            async Task<OverviewView> Query(ServerProfile[] servers, Func<string, string?> exec)
            {
                MiniSsh.Exec = exec;
                var d = new OverviewView(servers, [], (TunnelManager)T.Fld(w, "_tunnelManager")!, path);
                chosen = null;
                d.Open += s => chosen = s;
                d.Show(w);
                await T.Until(() => ((Button)T.Fld(d, "RefreshButton")!).IsEnabled, 30);
                return d;
            }
            string[] Texts(OverviewView d) => [.. ((StackPanel)T.Fld(d, "Rows")!).Children.OfType<Button>().Select(b => string.Join("|", ((Grid)b.Content).Children.OfType<TextBlock>().Select(OverviewView.Shown)))];
            var commands = new List<string>();
            var one = await Query([full], c => { lock (commands) commands.Add(c); return Usage(12, 41, 94); });
            T.Eq(Texts(one).Single(), "備份主機|12%|41%|94% " + T.Tr("快滿了") + " · /|" + T.Tr("已開機 {0} 天").Split("||")[^1].Replace("{0}", "63"), "CPU、記憶體、磁碟與開機時間");
            T.Eq(string.Join("\n", commands), OverviewView.FullCommand(full), "只執行固定的查詢指令");
            one.Close();
            // 最滿的不是「/」：網路磁碟由 df -l 排除；光碟和同一個裝置的其他掛載點不算
            const string more = "Filesystem 1024-blocks Used Available Capacity Mounted on\n/dev/sda1 1000000 410000 590000 41% /\n/dev/sda1 1000000 410000 590000 41% /home\n" +
                                "tmpfs 100 100 0 100% /run\n/dev/sr0 900 900 0 100% /media/cd\n/dev/sdb1 1000000 930000 70000 93% /var\n/dev/sdc1 1000000 910000 90000 91% /data\n";
            var disks = await Query([full], _ => Usage(12, 41, 41) + more);
            T.Eq(Texts(disks).Single().Split('|')[3], "93% " + T.Tr("快滿了") + " · /var", "顯示最滿的磁碟和它的位置");
            var diskCell = (TextBlock)((Grid)((StackPanel)T.Fld(disks, "Rows")!).Children.OfType<Button>().Single().Content).Children[3];
            System.Windows.Documents.Hyperlink LinkIn(TextBlock t, int i = 0) => t.Inlines.OfType<System.Windows.Documents.Hyperlink>().ElementAt(i);
            Border[] Panels(OverviewView d) => [.. ((StackPanel)T.Fld(d, "Rows")!).Children.OfType<Border>()];
            string PanelText(OverviewView d) => string.Join("|", Panels(d).SelectMany(All).Select(x => x is TextBlock t ? t.Text : x is TextBox b ? b.Text : null).Where(x => x is { Length: > 0 }));
            IEnumerable<DependencyObject> All(DependencyObject o) => Enumerable.Range(0, System.Windows.Media.VisualTreeHelper.GetChildrenCount(o)).Select(i => System.Windows.Media.VisualTreeHelper.GetChild(o, i)).SelectMany(c => new[] { c }.Concat(c is TextBox ? [] : All(c)));
            T.Has((string)LinkIn(diskCell).ToolTip, "/  41%\n/var  93%\n/data  91%", "滑鼠停在磁碟上列出全部");
            T.Shot(Window.GetWindow(disks)!, "overview-disks");
            // 展開：哪些資料夾佔空間
            commands.Clear();
            MiniSsh.Exec = c => { lock (commands) commands.Add(c); return "omnihost-du 1 3\n35000000\t/var\n21000000\t/var/log\n19000000\t/var/log/journal\n12000000\t/var/lib\n11800000\t/var/lib/mysql\n1900000\t/var/log/nginx\n1000\t/var/tmp\n"; };
            LinkIn(diskCell).DoClick();
            T.Ok(Panels(disks).Length == 1 && !disks.Dispatcher.HasShutdownStarted && disks.IsVisible && chosen == null, "點磁碟是展開，不是連線");
            await T.Until(() => { disks.UpdateLayout(); return PanelText(disks).Contains("journal"); });
            T.Eq(PanelText(disks), T.Tr("複製") + "|" + T.Tr("{0} 最佔空間的資料夾").Replace("{0}", "/var") + "|/var/log/journal|18.1 GB|/var/lib/mysql|11.3 GB|/var/log/nginx|1.8 GB|" + T.Tr("有 {0} 個資料夾沒有權限讀取，沒有算進去。").Split("||")[^1].Replace("{0}", "3"), "列出最大的資料夾，同一份空間不列兩次");
            T.Eq(commands.Single(), OverviewView.FoldersCommand("/var"), "只執行查資料夾大小的指令");
            await Task.Delay(300);
            T.Shot(Window.GetWindow(disks)!, "overview-folders");
            LinkIn(diskCell).DoClick();
            T.Eq(Panels(disks).Length, 0, "再點一次收起");
            T.Has(OverviewView.FoldersCommand("/a'; rm -rf /"), " sh '/a'\\''; rm -rf /'", "掛載位置裡的引號不會變成指令");
            T.Eq(string.Join(",", OverviewView.Biggest("/", ["500\t/home/a/x", "300\t/home/a", "100\t/opt"]).Select(f => f.Path + "=" + f.Kb)), "/home/a/x=500,/opt=100", "沒算完：上層沒有數字也列得出來");
            T.Eq(OverviewView.Biggest("/", ["du: not found"]).Count, 0, "沒有 du：沒有結果");
            disks.Close();
            // 服務狀態
            const string failed = "omnihost-services\n● nginx.service loaded failed failed A web server\nbackup.service loaded failed failed Nightly backup\n";
            var states = await Query([full], _ => Usage(12, 41, 41) + failed + "/var/run/reboot-required\n");
            string Failed(int n, string names) => "⚠ " + T.Tr("{0} 個服務失敗：{1}").Split("||")[n == 1 ? 0 : ^1].Replace("{0}", n.ToString()).Replace("{1}", names);
            T.Eq(Texts(states).Single().Split('|')[5], Failed(2, "nginx" + T.Tr("、") + "backup") + " · " + T.Tr("需要重新開機"), "列出失敗的服務和需要重新開機");
            T.Has(((TextBlock)T.Fld(states, "Summary")!).Text, T.Tr("{0} 台要注意").Split("||")[0].Replace("{0}", "1"), "有服務失敗算要注意");
            T.Has(System.Windows.Automation.AutomationProperties.GetName(((StackPanel)T.Fld(states, "Rows")!).Children[0]), "nginx", "報讀軟體也讀得到");
            T.Shot(Window.GetWindow(states)!, "overview-services");
            commands.Clear();
            MiniSsh.Exec = c => { lock (commands) commands.Add(c); return "× nginx.service - A web server\n     Active: failed (Result: exit-code)\nDec 28 14:02:11 web nginx[812]: bind() to 0.0.0.0:80 failed (98: Address already in use)\n"; };
            var note = ((Grid)((StackPanel)T.Fld(states, "Rows")!).Children.OfType<Button>().Single().Content).Children.OfType<TextBlock>().Last();
            LinkIn(note).DoClick();
            await T.Until(() => { states.UpdateLayout(); return PanelText(states).Contains("Address already in use"); });
            T.Has(PanelText(states), T.Tr("{0} 最近的記錄").Replace("{0}", "nginx") + "|", "點服務：展開最近的記錄");
            T.Eq(commands.Single(), "sh -c 'echo \"omnihost-since $(timeout -s KILL 5 systemctl show -p InactiveEnterTimestampMonotonic \"$1\" 2>/dev/null) $(cat /proc/uptime)\"; timeout -s KILL 20 systemctl status --no-pager --full --lines=20 \"$1\"' sh 'nginx.service'", "只執行查服務狀態的指令");
            await Task.Delay(300);
            T.Shot(Window.GetWindow(states)!, "overview-service-log");
            LinkIn(note, 1).DoClick();
            T.Ok(Panels(states).Length == 1 && System.Windows.Automation.AutomationProperties.GetName(Panels(states)[0]).Contains("backup") && string.Join("|", note.Inlines.OfType<System.Windows.Documents.Hyperlink>().Select(h => ((System.Windows.Documents.Run)h.Inlines.LastInline).Text)) == "\uE70D|\uE70E", "同一台點另一個：換成那一個");
            states.Close();
            states = await Query([full], _ => Usage(12, 41, 41) + "omnihost-services\nsh: 1: systemctl: not found\nls: cannot access '/var/run/reboot-required': No such file or directory\n");
            T.Ok(Texts(states).Single().Split('|').Length == 5 && ((TextBlock)T.Fld(states, "Summary")!).Text.Contains(T.Tr("都正常")), "沒有 systemd、不必重新開機：維持一行，算正常");
            states.Close();
            T.Has(OverviewView.Command, "timeout -s KILL 5 df -Pkl", "只查本機磁碟，而且有時限");

            // 容器
            string Boxes(string lines) => Usage(12, 41, 41) + "omnihost-services\nomnihost-containers\n" + lines;
            const string docker = "omnihost-engine docker\na1b2c3d4e5f6|api|myapp/api:2.4|Up 3 days (healthy)\na1b2c3d4e5f7|web|nginx:1.27|Up 3 days (unhealthy)\na1b2c3d4e5f8|worker|myapp/worker:2.4|Exited (1) 2 hours ago\n" +
                                  "a1b2c3d4e5f9|migrate|myapp/api:2.4|Exited (0) 3 days ago\na1b2c3d4e5fa|db|postgres:17|Up 6 weeks\nx; reboot|bad|x|Up 1 second\n";
            var boxes = await Query([full], _ => Boxes(docker + "omnihost-engine podman\nEmulate Docker CLI\na1b2c3d4e5fa|db|postgres:17|Up 6 weeks\n"));
            string Count(string key, int n) => T.Tr(key).Split("||")[n == 1 ? 0 : ^1].Replace("{0}", n.ToString());
            T.Eq(Texts(boxes).Single().Split('|')[5], "⚠ " + T.Tr("容器：") + string.Join(T.Tr("，"), Count("{0} 個執行中", 2), Count("{0} 個異常", 1), Count("{0} 個停止", 2)), "寫出執行中、異常和停止的容器各有幾個");
            T.Has(((TextBlock)T.Fld(boxes, "Summary")!).Text, T.Tr("{0} 台要注意").Split("||")[0].Replace("{0}", "1"), "容器異常算要注意");
            TextBlock Note(OverviewView d) => ((Grid)((StackPanel)T.Fld(d, "Rows")!).Children.OfType<Button>().Single().Content).Children.OfType<TextBlock>().Last();
            LinkIn(Note(boxes)).DoClick();
            await T.Until(() => { boxes.UpdateLayout(); return PanelText(boxes).Contains("migrate"); });
            var boxLines = Panels(boxes).SelectMany(All).OfType<Grid>().Where(g => g.ColumnDefinitions.Count == 4).ToList();
            string Age(string key, int n) => Count(key, n);
            string Stopped(int code, string age) => T.Tr("停止（結束代碼 {0}）").Replace("{0}", code.ToString()) + " · " + T.Tr("{0}前").Replace("{0}", age);
            T.Eq(string.Join("/", boxLines.Select(g => string.Join("|", g.Children.OfType<TextBlock>().Take(3).Select(x => x.Text)))),
                "web|nginx:1.27|" + T.Tr("異常 · 健康檢查失敗") + " · " + T.Tr("已執行 {0}").Replace("{0}", Age("{0} 天", 3)) + "/worker|myapp/worker:2.4|" + Stopped(1, Age("{0} 小時", 2)) +
                "/api|myapp/api:2.4|" + T.Tr("執行中") + " · " + Age("{0} 天", 3) + "/db|postgres:17|" + T.Tr("執行中") + " · " + Age("{0} 週", 6) + "/migrate|myapp/api:2.4|" + Stopped(0, Age("{0} 天", 3)), "展開：要注意的在前，狀態寫成看得懂的字；編號不對的不收，docker 和 podman 重複的只列一次");
            T.Has(PanelText(boxes), T.Tr("容器（{0}）").Replace("{0}", "Docker"), "標題寫出是 Docker");
            await Task.Delay(300);
            T.Shot(Window.GetWindow(boxes)!, "overview-containers");
            commands.Clear();
            MiniSsh.Exec = c => { lock (commands) commands.Add(c); return "2026/12/28 10:02:11 [error] upstream timed out\n"; };
            LinkIn((TextBlock)boxLines[0].Children[3]).DoClick();
            await T.Until(() => { boxes.UpdateLayout(); return PanelText(boxes).Contains("upstream timed out"); });
            T.Eq(commands.Single(), "sh -c 'timeout -s KILL 20 docker logs --tail 100 a1b2c3d4e5f7 2>&1'", "只執行看記錄的指令");
            T.Ok(chosen == null && Panels(boxes).Length == 1 && PanelText(boxes).Contains(T.Tr("{0} 最近的記錄").Replace("{0}", "web")), "記錄取代清單");
            await Task.Delay(300);
            T.Shot(Window.GetWindow(boxes)!, "overview-container-logs");
            LinkIn(Panels(boxes).SelectMany(All).OfType<TextBlock>().Single(x => OverviewView.Shown(x).Contains(T.Tr("回到容器清單")))).DoClick();
            await T.Until(() => { boxes.UpdateLayout(); return PanelText(boxes).Contains("migrate"); });
            T.Ok(Panels(boxes).Length == 1 && commands.Count == 1, "可以回到清單，不用再查一次");
            boxes.Close();
            boxes = await Query([full], _ => Boxes("omnihost-engine docker\npermission denied while trying to connect to the Docker daemon socket\n"));
            T.Ok(Texts(boxes).Single().Split('|')[5] == T.Tr("沒有權限查詢容器") && ((TextBlock)T.Fld(boxes, "Summary")!).Text.Contains(T.Tr("都正常")), "帳號不能用 Docker：說明原因，不算要注意");
            boxes.Close();
            boxes = await Query([full], _ => Boxes("omnihost-engine podman\n" + string.Concat(Enumerable.Range(10, 15).Select(i => $"a1b2c3d4e5{i}|job{i}|x|Exited (0) About an hour ago\n"))));
            T.Ok(!Texts(boxes).Single().Contains('⚠') && ((TextBlock)T.Fld(boxes, "Summary")!).Text.Contains(T.Tr("都正常")), "正常結束的不算要注意");
            LinkIn(Note(boxes)).DoClick();
            await T.Until(() => { boxes.UpdateLayout(); return PanelText(boxes).Contains("job10"); });
            int Lines() { boxes.UpdateLayout(); return Panels(boxes).SelectMany(All).OfType<Grid>().Count(g => g.ColumnDefinitions.Count == 4); }
            int few = Lines();
            LinkIn(Panels(boxes).SelectMany(All).OfType<TextBlock>().Single(x => OverviewView.Shown(x) == T.Tr("再列出其他 {0} 個").Replace("{0}", "3"))).DoClick();
            T.Ok(few == 12 && Lines() == 15, "太多時先列 12 個，按了列出全部");
            boxes.Close();
            boxes = await Query([full], _ => Boxes("omnihost-engine docker\nCannot connect to the Docker daemon at unix:///var/run/docker.sock. Is the docker daemon running?\n"));
            T.Eq(Texts(boxes).Single().Split('|').Length, 5, "沒有容器或 Docker 沒有啟動：維持一行");
            boxes.Close();
            OverviewView.ContainerState StateOf(string status) => OverviewView.ParseContainers("omnihost-engine docker\nabcdef123456|x|y|" + status)!.Single().State;
            T.Eq(string.Join(",", new[] { "Restarting (1) 3 seconds ago", "Dead", "Up 2 hours (Paused)", "Created", "Exited (143) 2 days ago", "Exited (137) 2 days ago" }.Select(StateOf)), "Bad,Bad,Running,Stopped,Stopped,Failed", "各種狀態");
            T.Ok(!System.Text.RegularExpressions.Regex.IsMatch(OverviewView.Command, @"sudo|(\$c|docker|podman) (?!ps |podman)(rm|stop|start|restart|kill|exec|run|pull)"), "只查詢容器，不用 sudo");

            // 可以更新的套件
            string apt = "omnihost-services\nomnihost-updates\nListing...\nzz-docker-ce/jammy 5:29.10.2-1~ubuntu.22.04~jammy amd64 [upgradable from: 5:29.10.1-1~ubuntu.22.04~jammy]\nnginx/jammy-updates,jammy-security 1.18.0-6ubuntu14.5 amd64 [upgradable from: 1.18.0-6ubuntu14.4]\n" +
                "openssl/stable-security 3.0.15-1 amd64 [upgradable from: 3.0.14-1]\n" + string.Concat(Enumerable.Range(1, 8).Select(i => $"lib{i}/jammy-updates 2.{i} amd64 [upgradable from: 1.{i}]\n")) + "ls: cannot access '/var/run/reboot-required': No such file or directory\n";
            commands.Clear();
            var updates = await Query([full], c => { lock (commands) commands.Add(c); return Usage(12, 41, 41) + apt; });
            T.Eq(Texts(updates).Single().Split('|')[5], T.Tr("{0} 個套件可以更新，其中 {1} 個是安全性更新").Split("||")[^1].Replace("{0}", "11").Replace("{1}", "2"), "寫出幾個套件可以更新、幾個是安全性");
            T.Has(((TextBlock)T.Fld(updates, "Summary")!).Text, T.Tr("都正常"), "有套件可以更新不算要注意");
            var updateNote = ((Grid)((StackPanel)T.Fld(updates, "Rows")!).Children.OfType<Button>().Single().Content).Children.OfType<TextBlock>().Last();
            LinkIn(updateNote).DoClick();
            await T.Until(() => { updates.UpdateLayout(); return PanelText(updates).Contains("nginx"); });
            T.Ok(PanelText(updates).StartsWith(T.Tr("複製") + "|" + T.Tr("可以更新的套件") + "|nginx|1.18.0-6ubuntu14.4 → 1.18.0-6ubuntu14.5|" + T.Tr("安全性") + "|openssl|3.0.14-1 → 3.0.15-1|" + T.Tr("安全性") + "|lib1|1.1 → 2.1|"), "安全性更新在前，寫出現在和新的版本：" + PanelText(updates));
            var lines = Panels(updates).SelectMany(All).OfType<Grid>().Where(g => g.ColumnDefinitions.Count == 3 && g.Children.Count == 3).ToList();
            var moreLink = Panels(updates).SelectMany(All).OfType<TextBlock>().Single(x => OverviewView.Shown(x) == T.Tr("再列出其他 {0} 個").Replace("{0}", "3"));
            T.Ok(lines.Count == 8 && PanelText(updates).EndsWith(T.Tr("這是主機上次檢查更新的結果，可能不是最新的。")), "太多時先列前 8 個");
            Window.GetWindow(updates)!.Width = 1700;
            updates.UpdateLayout();
            await Task.Delay(300);
            T.Ok(lines[0].Children[1].TranslatePoint(new(), lines[0]).X <= 280 && lines[0].Children[2].TranslatePoint(new(), lines[0]).X <= 800, "視窗拉寬時，名稱、版本和安全性不會離太遠");
            T.Shot(Window.GetWindow(updates)!, "overview-updates-wide");
            Window.GetWindow(updates)!.Width = 820;
            LinkIn(moreLink).DoClick();
            updates.UpdateLayout();
            T.Ok(PanelText(updates).Contains("|lib8|1.8 → 2.8|") && Panels(updates).SelectMany(All).OfType<Grid>().Count(g => g.ColumnDefinitions.Count == 3 && g.Children.Count == 3) == 11 && !Panels(updates).SelectMany(All).Contains(moreLink), "按了就列出全部");
            T.Eq(commands.Count, 1, "展開時不用再登入一次");
            var longest = Panels(updates).SelectMany(All).OfType<TextBlock>().Single(x => x.Text.StartsWith("5:29.10.1"));
            var single = (TextBlock)lines[0].Children[1]; // 只有一行的版本，用來比高度
            async Task<double> RowsAt(double width)
            {
                Window.GetWindow(updates)!.Width = width;
                await Task.Delay(300);
                T.Shot(Window.GetWindow(updates)!, "overview-updates-" + width);
                return Math.Round(longest.ActualHeight / single.ActualHeight);
            }
            string Marked(TextBlock x) => string.Join("|", x.Inlines.OfType<System.Windows.Documents.Run>().Where(i => i.FontWeight == FontWeights.Bold && i.Background != null).Select(i => i.Text));
            T.Eq(Marked(longest) + " " + Marked(single), "2 5", "只標出新版本裡不一樣的那一段");
            string Changed(string a, string b) { var (start, end) = OverviewView.Difference(a, b); return a[start..^end] + ">" + b[start..^end]; }
            T.Eq(string.Join(" ", Changed("1:156.0.8078.129-1~deb12u1+rpt1", "1:156.0.8078.159-1~deb12u1+rpt1"), Changed("1.28.17-3+deb12u2", "1.28.17-3+rpt1+deb12u2"), Changed("2.4.2-4~debian.12", "2.4.3-1~debian.12"), Changed("1.9", "1.10"), Changed("1.1.1", "1.1"), Changed("1", "2")),
                "129>159 >rpt1+ 2-4>3-1 9>10 .1> 1>2", "數字整個比，多出來或少掉的也找得到");
            T.Eq(await RowsAt(1100), 1.0, "Docker 這麼長的版本號，一行就放得下");
            T.Eq(await RowsAt(640), 2.0, "視窗很窄時換行，不切掉");
            await RowsAt(820);
            double Base(int i) => lines[0].Children[i].TranslatePoint(new(), lines[0]).Y + ((TextBlock)lines[0].Children[i]).BaselineOffset;
            T.Ok(Math.Abs(Base(0) - Base(2)) < 0.6 && Math.Abs(Base(1) - Base(2)) < 0.6, $"三欄的字上下對齊（{Base(0):0.0}、{Base(1):0.0}、{Base(2):0.0}）");
            await Task.Delay(300);
            T.Shot(Window.GetWindow(updates)!, "overview-updates");
            commands.Clear();
            MiniSsh.Exec = c => { lock (commands) commands.Add(c); return Usage(15, 41, 41) + "omnihost-services\n"; };
            await (Task)T.Inv(updates, "QueryAsync", true)!;
            T.Ok(commands.Single() == OverviewView.Command && Texts(updates).Single().Split('|')[5].Contains("11") && Panels(updates).Length == 1, "自動更新時不查套件，沿用上次的");
            updates.Close();
            string Packages(string text) => string.Join(",", OverviewView.Packages(text).Select(p => p.Name + " " + p.New + (p.Security ? "!" : "")));
            T.Eq(Packages("\nAvailable Upgrades\nkernel.x86_64    5.14.0-503.el9    baseos\nvim-minimal.x86_64\n        2:8.2.2637-21.el9   baseos\nbash.x86_64 5.1.8-9.el9 baseos\nomnihost-security\nRHSA-2024:1234 Important/Sec. kernel-5.14.0-503.el9.x86_64\nRHSA-2024:99 Low/Sec. vim-minimal-2:8.2.2637-21.el9.x86_64\n"), "kernel 5.14.0-503.el9!,vim-minimal 2:8.2.2637-21.el9!,bash 5.1.8-9.el9", "dnf、yum 的格式");
            T.Eq(Packages("Listing...\n") + Packages("Error: Cache-only enabled but no cache for 'baseos'\n") + Packages("omnihost-security\n"), "", "沒有可以更新的，或讀不到：不顯示");
            T.Ok(OverviewView.FullCommand(full).Contains("timeout -s KILL 10 sh -c") && !System.Text.RegularExpressions.Regex.IsMatch(OverviewView.FullCommand(full), @"sudo (?!wheel admin \|)|apt(-get)? (update|upgrade|install)|(dnf|yum) (?!-q -C |>)"), "只讀快取，不檢查更新也不安裝");

            // 憑證：主機自己的 443 port，加上填的網址
            string Cert(int i, int days, string name) => $"cert {i} notAfter={DateTimeOffset.UtcNow.AddDays(days).AddHours(1).ToString("MMM d HH:mm:ss yyyy", System.Globalization.CultureInfo.InvariantCulture)} GMT subject=CN={name},O=Test\n";
            string CertText(string key, string name, int days = 0) { var p = T.Tr(key).Split("||"); return p[^1].Replace("{0}", name).Replace("{1}", days.ToString()); }
            full.CertSites = "www.example.com, https://shop.example.com:8443/";
            commands.Clear();
            string reply = Usage(12, 41, 41) + "omnihost-services\nomnihost-updates\nomnihost-certs\n";
            var certs = await Query([full], c => { lock (commands) commands.Add(c); return reply + Cert(1, 9, "www.example.com") + Cert(0, 3, "backup.internal") + "cert 2\n"; });
            T.Eq(Texts(certs).Single().Split('|')[5], "⚠ " + CertText("憑證 {0} 還有 {1} 天到期", "backup.internal", 3) + " · ⚠ " + CertText("憑證 {0} 還有 {1} 天到期", "www.example.com", 9) + " · " + CertText("憑證 {0} 讀不到", "shop.example.com:8443"), "寫出哪個憑證幾天到期");
            T.Has(((TextBlock)T.Fld(certs, "Summary")!).Text, T.Tr("{0} 台要注意").Split("||")[0].Replace("{0}", "1"), "快到期算要注意");
            T.Ok(commands.Single().Contains("-connect www.example.com:443 -servername www.example.com ") && commands.Single().Contains("-connect shop.example.com:8443 ") && commands.Single().Contains("-connect 127.0.0.1:443 "), "由主機連過去查");
            await Task.Delay(300);
            T.Shot(Window.GetWindow(certs)!, "overview-certs");
            // 匯出
            string csv = OverviewView.Csv((OverviewView.Row[])T.Fld(certs, "_rows")!, new DateTime(2026, 1, 2, 3, 4, 0));
            var cells = csv.Split("\r\n");
            T.Ok(cells.Length == 3 && cells[0].Split(',').Length == 16 && cells[1].StartsWith("備份主機,") && cells[1].Contains(",12,41,/,41,/ 41%,63,") && cells[1].Contains("www.example.com " + DateTime.Now.AddDays(9).AddHours(1).ToString("yyyy-MM-dd")) && cells[1].EndsWith(",2026-01-02 03:04"), "一台一列：" + cells[1]);
            T.Ok(((Button)T.Fld(certs, "ExportButton")!).IsEnabled, "查完可以匯出");
            var evil = new ServerProfile { Kind = ServerKind.Ssh, Name = "=1+1", Host = "h", Group = "a,\"b\"" };
            T.Ok(OverviewView.Csv([new(evil, false, "x")], DateTime.Now).Split("\r\n")[1] is var odd && odd.StartsWith("'=1+1,") && odd.Contains(",\"a,\"\"b\"\"\","), "逗號、引號要包起來，也不會變成公式：" + odd);
            // 自動更新沿用上次的
            MiniSsh.Exec = c => Usage(15, 41, 41) + "omnihost-services\n";
            await (Task)T.Inv(certs, "QueryAsync", true)!;
            T.Has(Texts(certs).Single(), "www.example.com", "自動更新時不查憑證，沿用上次的");
            certs.Close();
            certs = await Query([full], _ => reply + Cert(0, 200, "a.internal") + Cert(1, 200, "www.example.com") + Cert(2, -2, "x"));
            T.Eq(Texts(certs).Single().Split('|')[5], "⚠ " + CertText("憑證 {0} 已經過期", "shop.example.com:8443") + " · " + CertText("憑證 {0} 還有 {1} 天到期", "www.example.com", 200), "過期的在前；自動查到的還很久就不列");
            certs.Close();
            certs = await Query([full], _ => reply + "omnihost-no-openssl\n");
            T.Has(Texts(certs).Single(), CertText("主機沒有 openssl，查不到憑證 {0}", "www.example.com"), "沒有 openssl：說明原因");
            certs.Close();
            full.CertSites = null;
            certs = await Query([full], _ => reply + "omnihost-no-openssl\n");
            T.Eq(Texts(certs).Single().Split('|').Length, 5, "沒有填網址、主機也沒有網站：維持一行");
            certs.Close();
            string? Sites(string text) => ServerProfile.ParseSites(text) is { } l ? string.Join(" ", l.Select(s => s.Host + ":" + s.Port)) : null;
            T.Ok(Sites("a.com，https://b.com:8443/ a.com") == "a.com:443 b.com:8443" && Sites("") == "" && new[] { "a.com;id", "$(id)", "-connect", "a.com:0", "a'b", "`id`", "a.com/x" }.All(x => Sites(x) == null), "網址只接受主機名稱和 Port，不會變成指令");
            var form = new ServerDialog(full, [], []) { Owner = w, ShowActivated = false };
            form.Show();
            ((ListBox)T.Fld(form, "Sections")!).SelectedIndex = 2;
            ((TextBox)T.Fld(form, "CertBox")!).Text = "a.com;id";
            T.Inv(form, "Save_Click", null, null);
            T.Ok(((TextBlock)T.Fld(form, "ErrorText")!).IsVisible && full.CertSites == null, "格式不對不能儲存");
            ((TextBox)T.Fld(form, "CertBox")!).Text = "www.example.com, shop.example.com:8443";
            await Task.Delay(300);
            T.Shot(form, "server-certs");
            form.Close();

            // 磁碟用量趨勢
            var today = DateOnly.FromDateTime(DateTime.Now);
            var past = new HostWatch();
            OverviewView.Row Used(double percent) => new(full, false) { Disks = [new("/dev/sda1", "/", (int)Math.Ceiling(percent), (long)(percent * 10000), 1000000)] };
            for (int i = 40; i > 0; i--) past.History.Add([Used(83 - i * 0.8)], today.AddDays(-i));
            MiniSsh.Exec = c => c.Contains("omnihost-du") ? "omnihost-du 1 0\n35000000\t/var\n" : Usage(12, 41, 83);
            var trend = new OverviewView([full], [], (TunnelManager)T.Fld(w, "_tunnelManager")!, path, past);
            trend.Show(w);
            await T.Until(() => ((Button)T.Fld(trend, "RefreshButton")!).IsEnabled, 30);
            var history = past.History.Of(full.Id, "/");
            T.Ok(history.Count == 31 && history[0].Day == today.AddDays(-30) && history[^1] == new DiskHistory.Point(today, 83), "一天一筆，只留 31 天，查完就記下今天的");
            LinkIn((TextBlock)((Grid)((StackPanel)T.Fld(trend, "Rows")!).Children.OfType<Button>().Single().Content).Children[3]).DoClick();
            await T.Until(() => { trend.UpdateLayout(); return PanelText(trend).Contains("/var"); });
            var above = Panels(trend).SelectMany(All).OfType<TextBlock>().Select(OverviewView.Shown).First(x => x.Contains("30"));
            T.Eq(above, T.Tr("{0} 最近 30 天").Replace("{0}", "/") + "　" + T.Tr("照最近的速度，大約 {0} 天後會滿").Split("||")[^1].Replace("{0}", "22"), "估算幾天後會滿");
            var chart = Panels(trend).SelectMany(All).OfType<DiskChart>().Single();
            T.Ok(chart.ActualHeight > 100 && System.Windows.Automation.AutomationProperties.GetName(chart).Contains("83%"), "有折線圖，報讀軟體也讀得到");
            await Task.Delay(300);
            T.Shot(Window.GetWindow(trend)!, "overview-trend");
            T.Inv(chart, "Hover", 10);
            Appearance.Set(new("dark"));
            await Task.Delay(500);
            T.Shot(Window.GetWindow(trend)!, "overview-trend-dark");
            Appearance.Set(new());
            trend.Close();
            List<DiskHistory.Point> Points(params double[] v) => [.. v.Select((x, i) => new DiskHistory.Point(today.AddDays(i - v.Length + 1), x))];
            T.Ok(DiskHistory.DaysLeft(Points(50, 51, 52, 53, 54, 55)) == 45 && DiskHistory.DaysLeft(Points(50, 51, 52)) == null && DiskHistory.DaysLeft(Points(55, 54, 53, 53, 52, 52)) == null && DiskHistory.DaysLeft(Points(95, 96, 40, 41, 42, 43, 44, 45)) == 55, "資料太少或沒有增加時不估算；清理過就只看清理之後");
            string file = Path.Combine(T.Out, "disk-history.json");
            new DiskHistory(file).Add([Used(50)], today);
            T.Eq(new DiskHistory(file).Of(full.Id, "/").Single().Percent, 50.0, "存檔後讀得回來");
            File.WriteAllText(file, "{broken");
            T.Eq(new DiskHistory(file).Of(full.Id, "/").Count, 0, "檔案壞掉就重新累積");

            // 和上次相比的變化
            T.Section("主機總覽：最近變化");
            string Facts(string boot, string kernel, string listen, string passwd, string admins, string log, bool whole = true) => "omnihost-containers\nomnihost-engine docker\nabcdef123456|web|nginx:" + kernel + "|Up 2 days\nomnihost-facts\n" +
                $"now {DateTimeOffset.UtcNow.ToUnixTimeSeconds()} {DateTime.Now.AddHours(-3):yyyy-MM-dd HH:mm:ss}\nboot {boot}\nkernel {kernel}\nPRETTY_NAME=\"Ubuntu 22.04.5 LTS\"\nrange 32768 60999\nState Recv-Q Send-Q Local Address:Port Peer Address:Port\n" +
                string.Concat(listen.Split(' ').Select(a => $"LISTEN 0 128 {a} 0.0.0.0:*\n")) + "user root:0:/bin/bash\nuser daemon:1:/usr/sbin/nologin\n" + passwd + $"admin sudo:x:27:{admins}\n" + log + (whole ? "omnihost-facts-end\n" : "");
            string Deb(double hoursAgo, string rest) => $"deb {DateTime.Now.AddHours(-3 - hoursAgo):yyyy-MM-dd HH:mm:ss} {rest}\n"; // 主機的時區慢 3 小時
            string old = Deb(24 * 20, "upgrade tzdata:all 1 2") + Deb(30, "upgrade curl:amd64 7.81.0-1ubuntu1.32 7.81.0-1ubuntu1.33");
            string listen = "0.0.0.0:22 127.0.0.1:5432 127.0.0.53%lo:53 [::1]:631 [::]:45123 [::]:80", alice = "user alice:1000:/bin/bash\n";
            string changesFile = Path.Combine(T.Out, "host-changes.json");
            var memory = new HostWatch(null, new HostChanges(changesFile));
            commands.Clear();
            async Task<OverviewView> Ask(HostWatch use, string facts, string usage = "")
            {
                MiniSsh.Exec = c => { lock (commands) commands.Add(c); return (usage.Length > 0 ? usage : Usage(12, 41, 41)) + facts; };
                var v = new OverviewView([full], [], (TunnelManager)T.Fld(w, "_tunnelManager")!, path, use);
                v.Show(w);
                await T.Until(() => ((Button)T.Fld(v, "RefreshButton")!).IsEnabled, 30);
                return v;
            }
            string[] Said() => [.. memory.Changes.Of(full.Id).Select(OverviewView.ChangeText)];
            string Say(string key, string value) => T.Tr(key).Replace("{0}", value);
            (await Ask(memory, Facts("b1", "5.15.0-208", listen, alice, "alice", old))).Close();
            T.Eq(string.Join(";", Said()), Say("更新套件：{0}", "curl"), "第一次查：只列主機自己記過時間的，太久以前的不列");
            T.Ok(Math.Abs((DateTime.UtcNow - memory.Changes.Of(full.Id)[0].At).TotalHours - 30) < 0.1, "主機的時區不同，時間也對");
            (await Ask(memory, Facts("b1", "5.15.0-208", listen, alice, "alice", old))).Close();
            T.Eq(Said().Length, 1, "沒有變化就不增加");
            (await Ask(memory, Facts("b2", "9", "0.0.0.0:22", "", "", "", whole: false))).Close();
            T.Eq(Said().Length, 1, "主機沒有回答完：整份不用，不會誤以為東西不見了");
            string now = old + string.Concat(Enumerable.Range(1, 9).Select(i => Deb(1, $"upgrade lib{i}:amd64 1.{i} 2.{i}"))) + Deb(1, "install htop:amd64 <none> 3.0.5-7") + Deb(1, "upgrade same:amd64 1 1");
            string rebooted = Usage(12, 41, 41).Replace("5443200.00", "600.00");
            var after = await Ask(memory, Facts("b2", "5.15.0-217", listen.Replace("127.0.0.1:5432", "0.0.0.0:5432").Replace(" [::]:80", ""), alice + "user bob:1001:/bin/bash\nuser postgres:110:/usr/sbin/nologin\nuser toor:0:/bin/sh\n", "alice,bob", now), rebooted);
            var said = Said();
            File.WriteAllLines(Path.Combine(T.Out, "changes.txt"), said);
            foreach (var (text, why) in new[]
            {
                (T.Tr("重新開機"), "重新開機"), (T.Tr("核心：") + "5.15.0-208 → 5.15.0-217", "換了核心"), (Say("新開放的 port：{0}", "5432"), "原本只給自己用的 port，變成別人連得到"), (Say("不再開放的 port：{0}", "80"), "關掉的 port；隨機分配的不算"),
                (Say("新的登入帳號：{0}", "bob" + T.Tr("、") + "toor"), "新帳號；不能登入的不算"), (Say("新的管理員：{0}", "bob" + T.Tr("、") + "toor"), "新的管理員，包含 UID 是 0 的"), (Say("安裝套件：{0}", "htop"), "安裝的套件"),
                (T.Tr("容器換了映像檔：") + T.Tr("{0}（{1}）").Replace("{0}", "web").Replace("{1}", "nginx:5.15.0-208 → nginx:5.15.0-217"), "容器換了映像檔"),
            }) T.Ok(said.Contains(text), why + "：" + text);
            T.Eq(said.Length, 10, "一次更新很多套件只算一項，重新安裝同一版不算");
            T.Ok(Math.Abs((DateTime.UtcNow - memory.Changes.Of(full.Id).Single(c => c.Kind == "boot").At).TotalMinutes - 10) < 1 && memory.Changes.Of(full.Id).Single(c => c.Kind == "user+").Since != null, "重新開機寫確切時間；帳號只寫在哪次之後");
            T.Eq(new HostChanges(changesFile).Of(full.Id).Count, 10, "存檔後讀得回來");
            var changeNote = ((Grid)((StackPanel)T.Fld(after, "Rows")!).Children.OfType<Button>().Single().Content).Children.OfType<TextBlock>().Last();
            T.Ok(OverviewView.Shown(changeNote).StartsWith(T.Tr("{0} 項變化（最近 {1} 天）").Split("||")[^1].Replace("{0}", "10").Replace("{1}", "7") + " · "), "這一台下面寫幾項，要確認的直接寫出來：" + OverviewView.Shown(changeNote));
            commands.Clear();
            LinkIn(changeNote).DoClick();
            after.UpdateLayout();
            T.Has(string.Join("|", Panels(after).SelectMany(All).OfType<TextBlock>().Select(OverviewView.Shown)), "5432", "按一下展開這一台的變化");
            await Task.Delay(300);
            T.Shot(Window.GetWindow(after)!, "overview-changes-host");
            var toggle = (System.Windows.Controls.Primitives.ToggleButton)T.Fld(after, "ShowChanges")!;
            void Toggle(bool on) { toggle.IsChecked = on; T.Inv(after, "Filter_Changed", null, null); after.UpdateLayout(); }
            Toggle(true);
            string Line() => string.Join("|", All((StackPanel)T.Fld(after, "Rows")!).OfType<TextBlock>().Select(OverviewView.Shown));
            T.Ok(Line().Contains("備份主機") && Line().Contains(T.Tr("今天")) && Line().Contains("htop"), "「最近變化」列出全部主機的時間軸");
            var versions = All((StackPanel)T.Fld(after, "Rows")!).OfType<TextBlock>().First(t => OverviewView.Shown(t).Contains("lib1"));
            LinkIn(versions).DoClick();
            after.UpdateLayout();
            T.Has(Line(), "1.1 → 2.1", "看得到每個套件的版本");
            T.Inv(after, "Show", (string)T.Fld(after, "_summary")!);
            T.Has(Line(), "1.1 → 2.1", "沒有新變化時不重畫，展開的不會收起來");
            await Task.Delay(300);
            T.Shot(Window.GetWindow(after)!, "overview-changes");
            Appearance.Set(new("dark"));
            await Task.Delay(500);
            T.Shot(Window.GetWindow(after)!, "overview-changes-dark");
            Appearance.Set(new());
            Toggle(false);
            Toggle(true);
            T.Ok(Line().Contains("htop") && Texts(after).Length == 0, "只有一台主機時，再切一次也會換");
            Toggle(false);
            T.Ok(Texts(after).Length == 1 && commands.Count == 0, "切回來還是主機清單，都不用再登入");
            after.Close();
            T.Ok(!System.Text.RegularExpressions.Regex.IsMatch(HostFacts.Command, @"sudo (?!wheel)|[!]| (rm|mv|kill|apt|dnf|yum|tee|chmod|useradd|usermod) ") && HostFacts.Command.Count(c => c == '\'') == 2, "只讀取，不用 sudo，也不更改主機");
            // 失敗的服務：之前 24 小時改過什麼
            string status = "● mysql.service - MySQL\n     Active: failed (Result: exit-code)\n";
            string FailedAgo(double minutesAgo) => $"omnihost-since InactiveEnterTimestampMonotonic={(long)((90000 - minutesAgo * 60) * 1_000_000)} 90000.55 4000.10\n{status}";
            int whys = 0;
            async Task<string> Why(string answer)
            {
                var v = await Ask(memory, "", Usage(12, 41, 41) + "omnihost-services\n● mysql.service loaded failed failed MySQL\n");
                MiniSsh.Exec = _ => answer;
                var note = ((Grid)((StackPanel)T.Fld(v, "Rows")!).Children.OfType<Button>().Single().Content).Children.OfType<TextBlock>().First(t => OverviewView.Shown(t).Contains("mysql"));
                LinkIn(note).DoClick();
                await T.Until(() => { v.UpdateLayout(); return Panels(v).SelectMany(All).OfType<TextBox>().Any(); });
                string all = string.Join("|", Panels(v).SelectMany(All).Select(x => x is TextBlock t ? OverviewView.Shown(t) : x is TextBox b ? b.Text : ""));
                await Task.Delay(300);
                T.Shot(Window.GetWindow(v)!, "overview-why" + ++whys);
                v.Close();
                return all;
            }
            string why1 = await Why(FailedAgo(5));
            T.Ok(why1.Contains(T.Tr("{0} 失敗，之前 24 小時內的變化").Split("{0}")[0] + DateTime.Now.AddMinutes(-5).ToString("MM/dd HH:")) && why1.Contains("htop") && why1.Contains(T.Tr("重新開機")) && why1.Contains(T.Tr("時間接近，不一定就是原因。")), "列出失敗之前的變化，並說明不一定是原因");
            T.Ok(!why1.Contains("curl") && why1.Contains("Active: failed") && !why1.Contains("omnihost-since"), "超過 24 小時的不列；記錄照樣看得到");
            why1 = await Why(FailedAgo(60 * 5));
            T.Ok(!why1.Contains("htop") && !why1.Contains(T.Tr("重新開機")), "失敗之後才發生的不列");
            T.Ok((await Why("omnihost-since  90000.55 4000.10\n" + status)).EndsWith(status.TrimEnd().Split('\n')[^1]) , "查不到失敗的時間：只列記錄");
            string quoted = OverviewView.ServiceCommand("a@b");
            T.Ok(quoted.EndsWith("sh 'a@b.service'") && quoted.Contains("--lines=20 \"$1\"'"), "服務名稱只當參數，不會變成指令");

            // 哪台跟別台不一樣、好幾台同時發生
            ServerProfile[] group = [.. Enumerable.Range(1, 5).Select(i => new ServerProfile { Kind = ServerKind.Ssh, Name = "web-" + i, Host = "127.0.9." + i, Group = "web" })];
            HostFacts Same() => new() { Os = "Ubuntu 22.04", Kernel = "5.15.0-217", Ports = [22, 443], Users = ["alice", "deploy", "root"], Admins = ["alice"], At = DateTime.UtcNow };
            HostFacts[] facts = [Same(), Same(), Same(), Same() with { Kernel = "5.15.0-208", Admins = ["alice", "eve"], Ports = [22, 443, 8080] }, Same() with { Ports = [22], Users = ["alice", "root"], Admins = [] }];
            string[] Odd(IEnumerable<int> which) => [.. HostChanges.Different(which.Select(i => (group[i], facts[i]))).Select(o => o.Server.Name + "|" + o.Kind + "|" + o.Value + "|" + o.Common + "|" + o.Count)];
            T.Eq(string.Join(" ; ", Odd([0, 1, 2, 3, 4])), "web-4|kernel|5.15.0-208|5.15.0-217|4 ; web-4|admin+|eve||4 ; web-5|admin-|alice||4 ; web-5|user-|deploy||4 ; web-5|port-|443||4", "找出跟別台不一樣的；多開 port 是用途不同，不列");
            T.Eq(Odd([0, 3]).Length + Odd([0, 1, 2]).Length, 0, "不到 3 台不比；都一樣就不列");
            group[4].Group = "db";
            T.Eq(Odd([0, 1, 2, 4]).Length, 0, "不同群組不互相比");
            group[4].Group = "web";
            var noon = DateTime.UtcNow.AddHours(-2);
            HostChange Boot(int minutes) => new(noon.AddMinutes(minutes), null, "boot", []);
            HostChange Admin(string who) => new(noon, noon.AddHours(-5), "admin+", [who]);
            var shared = HostChanges.Together([(group[0], Boot(0)), (group[1], Boot(4)), (group[2], Boot(40)), (group[0], Boot(3)), (group[3], Admin("eve")), (group[4], Admin("eve")), (group[2], Admin("bob")), (group[0], new(noon, null, "pkg", ["curl\t1\t2"])), (group[1], new(noon, null, "pkg", ["curl\t1\t2"]))]);
            T.Eq(string.Join(" ; ", shared.Select(s => s.Change.Kind + "|" + string.Join(",", s.Servers.Select(x => x.Name)))), "boot|web-1,web-2 ; admin+|web-4,web-5", "幾乎同時重新開機、多了同一個管理員才串起來；套件一起更新不算");
            var fleet = new HostWatch();
            OverviewView.Row Seen(int i, HostFacts f, double up) => new(group[i], false) { Status = HostStatus.Parse(Usage(1, 1, 1).Replace("5443200.00", up.ToString(System.Globalization.CultureInfo.InvariantCulture))), Facts = f };
            fleet.Changes.Add(Enumerable.Range(0, 5).Select(i => Seen(i, facts[i] with { Boot = "a", At = DateTime.UtcNow.AddHours(-20) }, 9e6)));
            fleet.Changes.Add(Enumerable.Range(0, 5).Select(i => Seen(i, facts[i] with { Boot = i < 3 ? "b" : "a", At = DateTime.UtcNow }, i < 3 ? 7200 + i * 60 : 9e6)));
            MiniSsh.Exec = _ => Usage(1, 1, 1);
            var everyone = new OverviewView(group, [], (TunnelManager)T.Fld(w, "_tunnelManager")!, path, fleet);
            everyone.Show(w);
            await T.Until(() => ((Button)T.Fld(everyone, "RefreshButton")!).IsEnabled, 30);
            ((System.Windows.Controls.Primitives.ToggleButton)T.Fld(everyone, "ShowChanges")!).IsChecked = true;
            T.Inv(everyone, "Filter_Changed", null, null);
            everyone.UpdateLayout();
            string page = string.Join("|", All((StackPanel)T.Fld(everyone, "Rows")!).OfType<TextBlock>().Select(OverviewView.Shown));
            T.Ok(page.IndexOf(T.Tr("幾乎同時發生，可能是同一個原因")) == 0 && page.Contains(T.Tr("和同一組的其他主機不一樣")) && page.Contains("eve") && page.Contains(string.Join(T.Tr("、"), "web-3", "web-2", "web-1")), "「最近變化」上面先列同時發生的，再列不一樣的：" + page);
            await Task.Delay(300);
            T.Shot(Window.GetWindow(everyone)!, "overview-fleet");
            everyone.Close();
            string moved = full.Host;
            full.Host = "127.1";
            memory.Changes.Add([new(full, false) { Status = HostStatus.Parse(Usage(1, 1, 1)), Facts = HostFacts.Parse(Facts("x", "x", "0.0.0.0:1", "", "", ""), DateTime.UtcNow) }]);
            T.Eq(Said().Length, 0, "改成連到別台主機：重新開始，不拿兩台來比");
            full.Host = moved;
            var rpm = HostFacts.Parse($"now {DateTimeOffset.UtcNow.ToUnixTimeSeconds()} 2026-01-01 00:00:00\nrpm {DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds()} curl 7.76.1-29.el9\nomnihost-facts-end\n", DateTime.UtcNow)!;
            T.Ok(rpm.Ports == null && rpm.Users == null && OverviewView.ChangeText(HostChanges.Compare(null, rpm, 9e9).Single()) == Say("安裝或更新套件：{0}", "curl"), "RHEL 系列也列得出套件；讀不到的項目不比");
            File.WriteAllText(changesFile, "{broken");
            T.Eq(new HostChanges(changesFile).Of(full.Id).Count, 0, "記錄檔壞掉就重新開始");

            // 依連線先後給用量：哪一台拿到哪一份不固定，所以只看排序
            int n = 0;
            var usage = new[] { Usage(12, 41, 94), Usage(35, 83, 58), Usage(4, 37, 62), "Not Linux\n" };
            var d = await Query(all, _ => usage[Interlocked.Increment(ref n) - 1]);
            var rows = Texts(d);
            File.WriteAllLines(Path.Combine(T.Out, "overview.txt"), rows);
            T.Eq(rows.Length, 6, "只列 SSH 主機");
            T.Has(rows[0], "94%", "快滿的排最前面");
            T.Ok(rows[1..3].Any(r => r.StartsWith("測試機|")) && rows[1..3].Any(r => r.EndsWith("|" + T.Tr("讀不到用量，可能不是 Linux"))), "接著是連不上和讀不到的");
            T.Has(rows[3], "83%", "再來是 80% 以上");
            T.Has(rows[4], "62%", "正常的在後面");
            T.Eq(rows[5], "開發機|" + T.Tr("沒有查詢：") + T.Tr("沒有記住密碼"), "不能查的在最後，寫明原因");
            T.Has(((TextBlock)T.Fld(d, "Summary")!).Text, T.Tr("{0} 台要注意").Split("||")[^1].Replace("{0}", "4"), "統計要注意的台數");
            T.Shot(Window.GetWindow(d)!, "overview");
            // 搜尋與篩選
            var search = (TextBox)T.Fld(d, "SearchBox")!;
            var only = (System.Windows.Controls.Primitives.ToggleButton)T.Fld(d, "OnlyAttention")!;
            var groups = (ComboBox)T.Fld(d, "GroupBox")!;
            string Names() => string.Join(",", Texts(d).Select(r => r.Split('|')[0]).Order(StringComparer.Ordinal));
            T.Ok(!groups.IsVisible, "沒有分群組時不顯示群組選單");
            search.Text = "主機";
            T.Eq(Names(), "備份主機,網站主機", "用名稱搜尋");
            T.Ok(((TextBlock)T.Fld(d, "Summary")!).Text.EndsWith(T.Tr("列出 {0} 台").Replace("{0}", "2")) && !((UIElement)T.Fld(d, "SearchHint")!).IsVisible, "寫出列出幾台");
            T.Eq(OverviewView.Csv((List<OverviewView.Row>)T.Inv(d, "Visible")!, DateTime.Now).Split("\r\n").Length, 4, "只匯出列出的主機");
            search.Text = "127.0.0.4";
            T.Eq(Names(), "開發機", "用位址搜尋");
            search.Text = "zzz";
            T.Ok(Texts(d).Length == 0 && ((StackPanel)T.Fld(d, "Rows")!).Children.OfType<TextBlock>().Single().Text == T.Tr("沒有符合的主機"), "找不到時有說明");
            search.Clear();
            only.IsChecked = true;
            T.Inv(d, "Filter_Changed", null, new RoutedEventArgs());
            T.Ok(Texts(d).Length == 4 && !Texts(d).Any(r => r.Contains("62%") || r.StartsWith("開發機")), "只看要注意的：正常和不能查的不列");
            await Task.Delay(300);
            T.Shot(Window.GetWindow(d)!, "overview-attention");
            only.IsChecked = false;
            T.Inv(d, "Filter_Changed", null, new RoutedEventArgs());
            T.Eq(Texts(d).Length, 6, "取消後全部都列出來");
            (full.Group, high.Group) = ("正式", "正式");
            var grouped = await Query([full, high, fine], _ => Usage(12, 41, 41));
            var pick = (ComboBox)T.Fld(grouped, "GroupBox")!;
            T.Ok(pick.IsVisible && pick.Items.Count == 3, "有群組時可以選：所有群組、正式、未分組");
            pick.SelectedIndex = 1;
            T.Eq(string.Join(",", Texts(grouped).Select(r => r.Split('|')[0])), "備份主機,網站主機", "只看一個群組");
            await (Task)T.Inv(grouped, "QueryAsync", true)!;
            T.Eq(Texts(grouped).Length, 2, "更新後篩選還在");
            await Task.Delay(300);
            T.Shot(Window.GetWindow(grouped)!, "overview-group");
            grouped.Close();
            (full.Group, high.Group) = ("", "");
            var first = ((StackPanel)T.Fld(d, "Rows")!).Children.OfType<Button>().First();
            chosen = null;
            first.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            T.Ok(chosen == first.Tag && Texts(d).Length == 6 && d.IsVisible, "按一下就交給主視窗連線，總覽和結果都還在");
            d.Close();

            // 伺服器清單改了：切回來才重新查；沒改就保留結果
            var list = new List<ServerProfile> { full };
            int times = 0;
            MiniSsh.Exec = _ => { Interlocked.Increment(ref times); return Usage(12, 41, 41); };
            var kept = new OverviewView(list, [], (TunnelManager)T.Fld(w, "_tunnelManager")!, path);
            kept.Show(w);
            Task<bool> Idle() => T.Until(() => ((Button)T.Fld(kept, "RefreshButton")!).IsEnabled, 30);
            await Idle();
            T.Inv(kept, "Reopen");
            T.Ok(((Button)T.Fld(kept, "RefreshButton")!).IsEnabled && times == 1, "切回來：清單沒變就不重新查");
            list.Add(high);
            T.Inv(kept, "Reopen");
            await Idle();
            T.Ok(times == 3 && Texts(kept).Length == 2, "多了一台：重新查，兩台都列出來");
            kept.Close();
        }
        finally
        {
            foreach (var s in saved) CredentialStore.Delete(s.KeyHost, s.Port);
            MiniSsh.Exec = null;
        }
    }

    static async Task Watch(MainWindow w, ServerProfile server)
    {
        T.Section("主機總覽：自動更新與通知");
        ServerProfile Copy(string name, string host) => new() { Kind = ServerKind.Ssh, Name = name, Host = host, Port = server.Port, User = "t" };
        ServerProfile db = Copy("db-1", "127.0.0.1"), web = Copy("web-1", "localhost");
        // 用量的判斷
        string Usage(int cpu, int mem, int disk) => $"cpu 0 0 0 1000 0 0 0 0\nomnihost-next\n0.10 0.20 0.30 1/100 999\n5443200.00 100.00\nMemTotal: 1000000 kB\nMemAvailable: {1000000 - mem * 10000} kB\ncpu {cpu} 0 0 {1100 - cpu} 0 0 0 0\n4\n" +
            $"Filesystem 1024-blocks Used Available Capacity Mounted on\n/dev/sda1 1000000 {disk * 10000} {1000000 - disk * 10000} {disk}% /\n";
        OverviewView.Row Row(ServerProfile s, int cpu, int mem, int disk) => (OverviewView.Row)typeof(OverviewView).GetMethod("Read", T.F | System.Reflection.BindingFlags.Static)!.Invoke(null, [s, new MultiRun.Result(Usage(cpu, mem, disk), 0, "", 1)])!;
        var told = new List<string>();
        var rule = new HostWatch();
        rule.Alert += (title, text) => told.Add(title + "|" + text);
        string Report(bool watched, params OverviewView.Row[] rows) { told.Clear(); rule.Report(rows, watched); return string.Join(";", told); }
        string Disk(int v, string mount = "/") => T.Tr("磁碟 {0} 已用 {1}%").Replace("{0}", mount).Replace("{1}", v.ToString());
        T.Eq(Report(false, Row(db, 1, 1, 95)), "", "沒開自動更新就不通知");
        rule = new HostWatch();
        rule.Alert += (title, text) => told.Add(title + "|" + text);
        rule.Set(5, true);
        T.Eq(Report(false, Row(db, 1, 1, 89)), "", "沒超過不通知");
        T.Eq(Report(false, Row(db, 1, 1, 93)), "db-1|" + Disk(93), "超過 90% 通知");
        T.Eq(Report(false, Row(db, 1, 1, 94)), "", "同一件事不重複通知");
        T.Eq(Report(false, Row(db, 1, 1, 88)) + Report(false, Row(db, 1, 1, 91)), "", "在 90% 上下時不一直通知");
        T.Eq(Report(false, Row(db, 1, 1, 80)) + Report(false, Row(db, 1, 1, 91)), "db-1|" + Disk(91), "恢復後又超過，再通知一次");
        OverviewView.Row Two(int root, int var) => Row(db, 1, 1, root) with { Disks = [new("/dev/sda1", "/", root, 1, 1), new("/dev/sdb1", "/var", var, 1, 1)] };
        T.Eq(Report(false, Two(91, 95)), "db-1|" + Disk(95, "/var"), "每個磁碟分開算：「/」通知過了，「/var」滿了還是要通知");
        T.Eq(Report(false, Row(web, 99, 1, 1)) + Report(false, Row(web, 5, 1, 1)) + Report(false, Row(web, 99, 1, 1)), "", "CPU 只是一下子很高，不通知");
        T.Eq(Report(false, Row(web, 98, 1, 1)), "web-1|" + T.Tr("CPU 用量 {0}%").Replace("{0}", "98"), "CPU 連續兩次都高才通知");
        rule.Set(5, true);
        T.Eq(Report(true, Row(web, 1, 95, 1)) + Report(false, Row(web, 1, 95, 1)), "", "正看著總覽時不通知");
        var both = new HostWatch();
        both.Set(1, true);
        both.Alert += (title, text) => told.Add(title + "|" + text);
        told.Clear();
        both.Report([Row(db, 1, 1, 95), Row(web, 1, 92, 1)], false);
        T.Ok(told.Count == 1 && told[0].Contains("db-1") && told[0].Contains("web-1"), "好幾台同時超過，合成一則");

        // 服務、容器、憑證、連不上
        var state = new HostWatch { Online = () => true };
        state.Set(5, true);
        state.Alert += (title, text) => told.Add(title + "|" + text);
        string Tell(OverviewView.Row row) { told.Clear(); state.Report([row], false); return string.Join(";", told); }
        var calm = Row(db, 1, 1, 1);
        string Named(string key, string name) => "db-1|" + T.Tr(key).Replace("{0}", name);
        T.Eq(Tell(calm with { Failed = ["mysql"] }) + Tell(calm with { Failed = ["mysql"] }), Named("服務失敗：{0}", "mysql"), "服務失敗：通知一次");
        T.Eq(Tell(calm with { Failed = ["mysql", "nginx"] }), Named("服務失敗：{0}", "nginx"), "又多一個：只通知新的");
        T.Eq(Tell(calm) + Tell(calm with { Failed = ["mysql"] }), Named("服務失敗：{0}", "mysql"), "恢復後又失敗：再通知一次");
        OverviewView.Row Box(string status) => calm with { Containers = OverviewView.ParseContainers("omnihost-engine docker\nabcdef123456|web|x|" + status) };
        T.Eq(Tell(Box("Exited (1) 2 months ago")) + Tell(Box("Up 2 hours")), "", "早就停止的容器不通知");
        T.Eq(Tell(Box("Up 2 hours (unhealthy)")), Named("容器異常：{0}", "web"), "容器異常：通知");
        T.Eq(Tell(Box("Up 3 seconds")) + Tell(Box("Restarting (1) 1 second ago")) + Tell(calm) + Tell(Box("Restarting (1) 1 second ago")), "", "一直重新啟動、或這次讀不到時，不重複通知");
        T.Eq(Tell(Box("Up 10 minutes")) + Tell(Box("Restarting (1) 1 second ago")), Named("容器異常：{0}", "web"), "恢復後又異常：再通知一次");
        OverviewView.Row Expiring(int days) => calm with { AskedCerts = true, Certs = [new("www.example.com", "", DateTimeOffset.UtcNow.AddDays(days).AddHours(1))] };
        string Days(int n) { var p = T.Tr("憑證 {0} 還有 {1} 天到期").Split("||"); return "db-1|" + p[^1].Replace("{0}", "www.example.com").Replace("{1}", n.ToString()); }
        T.Ok(state.CertsDue(db.Id), "還沒查過憑證：要查");
        T.Eq(Tell(Expiring(20)) + Tell(Expiring(6)) + Tell(Expiring(5)), Days(6), "憑證 7 天內到期：通知一次");
        T.Ok(!state.CertsDue(db.Id) && state.CertsDue(web.Id), "今天查過了就不再查");
        OverviewView.Row Gone(bool away) => new(db, false, "x") { Unreachable = away };
        T.Eq(Tell(Gone(true)) + Tell(calm) + Tell(Gone(true)), "", "只有一次連不上：不通知");
        T.Eq(Tell(Gone(true)) + Tell(Gone(true)), "db-1|" + T.Tr("連續兩次都連不上"), "連續兩次連不上：通知一次");
        T.Eq(Tell(Gone(false)) + Tell(calm) + Tell(Gone(true)) + Tell(Gone(true)), "db-1|" + T.Tr("連續兩次都連不上"), "連上後又連不上：再通知一次");
        state.Online = () => false;
        T.Eq(Tell(calm) + Tell(Gone(true)) + Tell(Gone(true)) + Tell(Gone(true)), "", "這台電腦自己沒有網路：不通知");

        // 主視窗：背景更新
        var servers = T.Servers(w);
        var before = servers.ToList();
        var watch = (HostWatch)T.Fld(w, "_watch")!;
        var timer = (System.Windows.Threading.DispatcherTimer)T.Fld(w, "_watchTimer")!;
        string[] Saved() => File.ReadAllLines(Path.Combine(T.Data, "settings.txt"));
        string known = Path.Combine(T.Data, "known_hosts.txt"), real = File.ReadAllLines(known).First(l => l.StartsWith("ssh:")).Split(' ', 2)[1], original = File.ReadAllText(known);
        try
        {
            foreach (var s in new[] { db, web }) CredentialStore.Save(s.KeyHost, s.Port, s.User, "x");
            File.WriteAllLines(known, File.ReadAllLines(known).Append($"ssh:localhost:{server.Port} {real}").Distinct());
            servers.Clear();
            servers.AddRange([db, web]);
            T.Ok(!timer.IsEnabled && watch.Minutes == 0, "預設不自動更新");
            int asked = 0, disk = 60;
            var sent = new List<string>();
            MiniSsh.Exec = c => { Interlocked.Increment(ref asked); lock (sent) sent.Add(c); return Usage(5, 20, disk); };
            T.Notices.Clear();
            object? OverviewTab() => T.Tabs(w).SingleOrDefault(t => T.Fld(t, "Content") is OverviewView);
            async Task InTab()
            {
                T.Inv(w, "Overview_Click", null, null);
                var d = (OverviewView)T.Fld(OverviewTab()!, "Content")!;
                await T.Until(() => ((Button)T.Fld(d, "RefreshButton")!).IsEnabled, 20);
                var interval = (ComboBox)T.Fld(d, "Interval")!;
                T.Ok(!((UIElement)T.Fld(d, "Notify")!).IsEnabled, "沒開自動更新時，通知的開關不能按");
                interval.SelectedIndex = 1;
                T.Ok(timer.IsEnabled && timer.Interval == TimeSpan.FromMinutes(1) && Saved()[18] == "1" && Saved()[19] == "1", "選「每 1 分鐘」：開始計時並存檔");
                await Task.Delay(200);
                T.Shot(w, "overview-watch");
                (asked, disk) = (0, 96);
                await (Task)T.Inv(w, "WatchAsync")!;
                T.Ok(asked == 2 && T.Notices.Count == 1, "分頁開著時由分頁更新，還是會通知（視窗不在前景）");
                T.Inv(w, "SelectTab", T.Tabs(w)[0]);
                asked = 0;
                T.Inv(w, "Overview_Click", null, null);
                await Task.Delay(300);
                T.Ok(asked == 0 && d.IsVisible && OverviewTab() != null, "再按一次「總覽」：切回同一個分頁，不重新查");
                T.Inv(w, "CloseTab", OverviewTab());
                T.Ok(OverviewTab() == null, "可以關掉");
            }
            await InTab();
            asked = 0;
            await (Task)T.Inv(w, "WatchAsync")!;
            T.Ok(asked == 2 && T.Notices.Count == 1, "關掉分頁後在背景繼續查，不重複通知");
            ((Dictionary<Guid, DateTime>)T.Fld(watch, "_certs")!)[db.Id] = DateTime.UtcNow.AddDays(-2);
            lock (sent) sent.Clear();
            await (Task)T.Inv(w, "WatchAsync")!;
            T.Ok(sent.Count(c => c == OverviewView.Command) == 1 && sent.Count(c => c.StartsWith(OverviewView.Command + "; echo omnihost-certs; ")) == 1, "背景更新：過了一天的才加查憑證");
            CredentialStore.Delete(web.KeyHost, web.Port);
            asked = 0;
            await (Task)T.Inv(w, "WatchAsync")!;
            T.Eq(asked, 1, "沒有記住密碼的不查，也不跳出詢問");

            // 登入被拒絕：不再自動重試
            MiniSsh.Accept = (_, _) => false;
            await (Task)T.Inv(w, "WatchAsync")!;
            T.Ok(watch.Paused.Contains(db.Id), "登入失敗就暫停這一台");
            MiniSsh.Accept = null;
            asked = 0;
            await (Task)T.Inv(w, "WatchAsync")!;
            T.Eq(asked, 0, "之後不再自動登入，免得帳號被鎖");
            var jump = new TunnelProfile { Host = "127.0.0.7", User = "t", RememberPassword = true };
            var manager = (TunnelManager)T.Fld(w, "_tunnelManager")!;
            T.Ok(!manager.IsQuiet(jump, new Dictionary<string, string> { ["ssh:127.0.0.7:22"] = "x" }), "跳板主機沒有存密碼：不自動查，免得跳出詢問");
            watch.Set(0, true);
            T.Ok(!timer.IsEnabled && Saved()[18] == "0", "選「不自動更新」就停止");
        }
        finally
        {
            MiniSsh.Exec = null;
            MiniSsh.Accept = null;
            watch.Set(0, true);
            servers.Clear();
            servers.AddRange(before);
            File.WriteAllText(known, original);
            foreach (var s in new[] { db, web }) CredentialStore.Delete(s.KeyHost, s.Port);
        }
    }

    static async Task Alerts(MainWindow w, ServerProfile server)
    {
        T.Section("背景分頁提醒");
        foreach (var (line, entered, want) in new[] { ("t@mini:~$ ", "", true), ("root@h:/etc# ", "", true), ("[a@b ~]$ ", "", true), ("mac% ", "", true), ("PS C:\\> ", "", true), ("➜  ~ ", "➜  ~ make", true),
            ("Downloading 50%", "", false), ("Downloading 50 %", "", false), ("[=====>", "", false), ("#######", "", false), ("", "$ make", false), ("Password: ", "", false), ("compiling foo.c", "$ make", false) })
            T.Eq(SshView.IsPrompt(line, entered), want, $"「{line}」{(want ? "是" : "不是")}提示字元");

        var view = await Open(w, server);
        var tab = T.Tabs(w)[^1];
        var bell = (TextBlock)T.Fld(tab, "Bell")!;
        async Task Command(double seconds, bool notice = false)
        {
            T.Notices.Clear();
            await Task.Delay(1300); // 等前一個指令的檢查結束
            typeof(SshView).GetField("_runningSince", T.F)!.SetValue(view, DateTime.Now.AddSeconds(-seconds));
            view.SendInput("make\r");
            if (notice) await T.Until(() => T.Notices.Count > 0, 10); // 電腦忙的時候會晚一點
            else await Task.Delay(2500);
        }
        T.Inv(w, "SelectTab", T.Tabs(w)[0]);
        await Command(2);
        T.Ok(T.Notices.Count == 0 && bell.Visibility == Visibility.Collapsed, "很快就完成的指令不提醒");
        await Command(75, notice: true);
        T.Ok(T.Notices.Count == 1 && bell.Visibility == Visibility.Visible, "在別的分頁時，長指令完成會提醒（終端機沒顯示也看得出來）");
        T.Eq(T.Notices.FirstOrDefault().Text ?? "", T.Tr("指令執行完了，花了 {0}").Replace("{0}", T.Tr("{0} 分 {1} 秒").Replace("{0}", "1").Replace("{1}", "15")), "寫出花了多久");
        T.Shot(w, "tab-alert");
        T.Notices[0].Open();
        await Task.Delay(300);
        T.Ok(ReferenceEquals(T.Fld(w, "_active"), tab) && bell.Visibility == Visibility.Collapsed, "點通知就切到那個分頁，鈴鐺消失");

        var setting = (Option)T.Fld(w, "TabAlerts")!;
        T.Inv(w, "SelectTab", T.Tabs(w)[0]);
        setting.IsChecked = false;
        await Command(75);
        T.Ok(T.Notices.Count == 0 && bell.Visibility == Visibility.Collapsed, "關掉設定後不提醒");
        setting.IsChecked = true;

        T.Notices.Clear();
        view.SendInput("exit\r");
        await T.Until(() => T.Notices.Count > 0, 10);
        T.Ok(T.Notices.Count == 1 && T.Notices[0].Text == T.Tr("連線已結束") && bell.Visibility == Visibility.Visible, "背景分頁的連線結束會提醒");
        T.Notices.Clear();
        T.Inv(w, "CloseTab", tab);
        await Task.Delay(300);
        T.Eq(T.Notices.Count, 0, "自己關掉分頁不提醒");
    }

    internal static async Task<SshView> Open(MainWindow w, ServerProfile server)
    {
        var before = Terminals(w);
        _ = T.Inv(w, "ConnectToAsync", server, false, null, "x", 0, -1, true, null, null, 0, null);
        await T.Until(() => Terminals(w).Except(before).Any(v => v.State == SessionState.Connected), 30);
        await Task.Delay(300);
        return Terminals(w).Except(before).Single();
    }

    static async Task Ending(MainWindow w, ServerProfile server)
    {
        T.Section("斷線原因");
        string Why(string tail, double minutes, bool broken = false, bool resumed = false, bool network = true) => EndReason.Explain(tail, TimeSpan.FromMinutes(minutes), broken, resumed, network);
        T.Has(Why("t@mini:~$ \r\ntimed out waiting for input: auto-logout\r\n", 15), "TMOUT", "閒置自動登出");
        T.Eq(Why("The system will reboot now!\n", 0, true), T.Tr("主機正在關機或重新開機。"), "重新開機");
        T.Eq(Why("Broadcast message from root:\nThe system is going down for poweroff NOW!", 0, true), T.Tr("主機正在關機或重新開機。"), "關機");
        T.Eq(Why("", 20, true, network: false), T.Tr("這台電腦目前沒有網路連線。"), "沒有網路");
        T.Eq(Why("", 60, true, resumed: true), T.Tr("這台電腦剛從睡眠恢復，睡眠時連線會中斷。"), "剛從睡眠恢復");
        T.Has(Why("", 15.4, true), "15", "閒置一段時間後斷線：寫出多久沒有輸入");
        T.Eq(Why("$ exit\nlogout\n", 0.1), "", "自己登出的不寫");
        T.Eq(Why("", 1, true), "", "看不出來就不寫");

        ConnectionLog.Clear(null);
        var view = await Open(w, server);
        T.Inv(view, "OnOutput", System.Text.Encoding.UTF8.GetBytes("\r\n\u001b[1mtimed out waiting for input: auto-logout\u001b[0m\r\n"));
        view.SendInput("exit\r");
        T.Ok(await T.Until(() => view.State == SessionState.Ended, 10) && !view.EndedWithError, "正常結束，不會自動重新連線");
        await Task.Delay(300);
        T.Has(((TextBlock)T.Fld(view, "OverlayText")!).Text, "TMOUT", "結束畫面寫出原因");
        T.Has(ConnectionLog.Load().Entries[^1].Error, "TMOUT", "連線記錄也有");
        T.Shot(w, "end-reason");
        T.Inv(w, "CloseTab", T.Tabs(w)[^1]);
        view = await Open(w, server);
        view.SendInput("exit\r");
        await T.Until(() => view.State == SessionState.Ended, 10);
        await Task.Delay(200);
        T.Ok(((TextBlock)T.Fld(view, "OverlayText")!).Text == server.Address && ConnectionLog.Load().Entries[^1].Error == "", "自己登出時跟以前一樣");
        T.Inv(w, "CloseTab", T.Tabs(w)[^1]);

        // 還有輸出沒畫完就關閉分頁：終端機已經釋放，不能再送過去（以前會讓程式出錯）
        view = await Open(w, server);
        T.Inv(view, "OnOutput", System.Text.Encoding.UTF8.GetBytes("last output\r\n"));
        T.Inv(w, "CloseTab", T.Tabs(w)[^1]);
        Exception? error = null;
        try { T.Inv(view, "FlushOutput"); } catch (Exception ex) { error = ex.InnerException ?? ex; }
        T.Ok(error == null, "還有輸出時關閉分頁不會出錯" + (error == null ? "" : "：" + error.GetType().Name));
    }

    static async Task Variables(MainWindow w)
    {
        T.Section("指令片段的變數");
        T.Eq(string.Join(",", VariablesDialog.Names("systemctl {動作} {服務} && journalctl -u {服務} -n {line-count}")), "動作,服務,line-count", "同名的只問一次");
        foreach (string plain in new[] { "awk '{print}' a", "awk '{print $1}' a", "awk 'NR>1{next}{print}'", "echo ${HOME}", "docker ps --format '{{.Names}}'", "docker ps --format '{{json}}'", "mv a.{txt,md}", "echo {1..5}", "find . -exec ls {} \\;", "f() { ls; }" })
            T.Eq(VariablesDialog.Names(plain).Count, 0, "不是變數：" + plain);
        T.Eq(VariablesDialog.Fill("a {x} {y} {x}", new Dictionary<string, string> { ["x"] = "{y}$1", ["y"] = "2" }), "a {y}$1 2 {y}$1", "填的內容照原樣放進去");
        var d = new VariablesDialog("systemctl status {服務} -n {行數}") { Owner = w, ShowActivated = false };
        d.Show();
        var boxes = ((StackPanel)T.Fld(d, "Fields")!).Children.OfType<TextBox>().ToList();
        var run = (Button)T.Fld(d, "RunButton")!;
        T.Ok(boxes.Count == 2 && !run.IsEnabled, "還沒填完不能執行");
        (boxes[0].Text, boxes[1].Text) = ("nginx", "20");
        await Task.Delay(100);
        T.Ok(run.IsEnabled && ((TextBlock)T.Fld(d, "Preview")!).Text == "systemctl status nginx -n 20" && d.Result == "systemctl status nginx -n 20", "顯示填好後的完整指令");
        T.Shot(d, "variables");
        d.Close();
    }

    static async Task Snippets(MainWindow w, ServerProfile server)
    {
        T.Section("指令片段的名稱與群組");
        string All(IEnumerable<Snippet> list) => string.Join("|", list.Select(s => $"{s.Group},{s.Name},{s.Command}"));
        string file = Path.Combine(T.Data, "snippets.json"), old = Path.Combine(T.Data, "snippets.txt");
        File.Delete(file);
        File.WriteAllText(old, "uptime\r\n\r\ndf -h_x\r\n");
        T.Eq(All(SnippetStore.Load()), ",,uptime|,,df -h_x", "以前一行一個的片段帶過來");

        SnippetsDialog Open()
        {
            var d = new SnippetsDialog { Owner = w, ShowActivated = false };
            d.Show();
            return d;
        }
        var d = Open();
        await Task.Delay(100);
        var list = (ListBox)T.Fld(d, "List")!;
        var (name, group, command) = ((TextBox)T.Fld(d, "NameBox")!, (ComboBox)T.Fld(d, "GroupBox")!, (TextBox)T.Fld(d, "CommandBox")!);
        bool Can(string button) => ((Button)T.Fld(d, button)!).IsEnabled;
        void Press(string button) => ((Button)T.Fld(d, button)!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        string Rows() => string.Join("|", list.Items.Cast<SnippetsDialog.Row>().Select(r => r.Group + ":" + r.Title));
        void Select(string title) => list.SelectedItem = list.Items.Cast<SnippetsDialog.Row>().Single(r => r.Title == title);
        void Add(string n, string g, string c) { Press("AddButton"); (name.Text, group.Text, command.Text) = (n, g, c); }
        string none = T.Tr("未分組");
        T.Ok(command.Text == "uptime" && name.Text == "" && list.Items.GroupDescriptions!.Count == 0, "打開時選第一個；都沒有群組時不顯示群組標題");
        (name.Text, group.Text) = ("開機多久", "系統");
        Add("磁碟用量", "系統", "df -h");
        Add("檢查設定", "網站", "sudo nginx -t");
        Add("重新啟動服務", "系統", "sudo systemctl restart {服務}");
        T.Eq(Rows(), $"系統:開機多久|系統:磁碟用量|系統:重新啟動服務|網站:檢查設定|{none}:df -h_x", "依群組排，未分組的在最後，沒有名稱的顯示指令");
        T.Eq(string.Join(",", group.Items.Cast<string>()), "系統,網站", "群組可以選現有的");
        T.Ok(Can("UpButton") && !Can("DownButton"), "只在同一個群組裡移動");
        Press("UpButton");
        T.Ok(Rows().StartsWith("系統:開機多久|系統:重新啟動服務|系統:磁碟用量") && name.Text == "重新啟動服務", "上移，選取跟著走");
        await Task.Delay(200);
        T.Shot(d, "snippets");
        Select("磁碟用量");
        T.Eq(name.Text + group.Text + command.Text, "磁碟用量系統df -h", "選另一個就換成它的內容");
        group.Text = "網站";
        T.Eq(Rows(), $"系統:開機多久|系統:重新啟動服務|網站:檢查設定|網站:磁碟用量|{none}:df -h_x", "換群組時排到那一群的最後");
        Press("DeleteButton");
        T.Ok(!Rows().Contains("磁碟用量") && command.Text == "df -h_x", "刪除後選下一個");
        T.Ok(!File.Exists(file), "按儲存之前不寫入");
        Add("忘了填", "", "");
        Press("SaveButton");
        T.Ok(d.IsVisible && ((UIElement)T.Fld(d, "ErrorText")!).IsVisible && !File.Exists(file), "有名稱但沒有指令：指出來，不儲存");
        d.Close();
        T.Ok(!File.Exists(file), "取消就不變");

        SnippetStore.Save([new() { Command = "df -h_x" }, new() { Name = "開機_多久", Group = "系統", Command = "uptime" }, new() { Name = "重新啟動服務", Group = "系統", Command = "sudo systemctl restart {服務}" }, new() { Name = "檢查設定", Group = "網站", Command = "sudo nginx -t" }]);
        T.Eq(All(SnippetStore.Load()), "系統,開機_多久,uptime|系統,重新啟動服務,sudo systemctl restart {服務}|網站,檢查設定,sudo nginx -t|,,df -h_x", "存檔後讀回來一樣；有新檔案就不再讀舊的");
        T.Eq(File.ReadAllText(old), "uptime\r\n\r\ndf -h_x\r\n", "舊檔案不動");

        var view = await ToolTests.Open(w, server);
        var menu = T.TabMenu(w, T.Fld(w, "_active")!).Single(m => m.Header as string == T.Tr("指令片段"));
        string Label(object item) => item is Separator ? "-" : System.Windows.Automation.AutomationProperties.GetName((MenuItem)item) is { Length: > 0 } n ? n : (string)((MenuItem)item).Header;
        T.Eq(string.Join("|", menu.Items.Cast<object>().Select(Label)), $"系統|網站|-|df -h_x|-|{T.Tr("編輯指令片段…")}", "群組是子選單，未分組的列在下面");
        var sub = (MenuItem)menu.Items[0];
        T.Eq(string.Join("|", sub.Items.Cast<object>().Select(Label)), "開機_多久，uptime|重新啟動服務，sudo systemctl restart {服務}", "子選單有名稱與指令");
        lock (MiniSsh.Typed) MiniSsh.Typed.Clear();
        ((MenuItem)sub.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await T.Until(() => MiniSsh.TypedText.Length > 0, 5);
        T.Eq(MiniSsh.TypedText, "uptime\r", "按一下就送出指令，不是名稱");

        var popup = new ContextMenu { PlacementTarget = w, FontFamily = Appearance.UiFont, FontSize = 14 };
        T.Inv(w, "FillSnippets", popup, T.Fld(w, "_active")!, view);
        popup.IsOpen = true;
        await Task.Delay(300);
        T.Shot(((System.Windows.Interop.HwndSource)PresentationSource.FromVisual(popup)!).Handle, "snippets-menu");
        var first = (MenuItem)popup.Items[0];
        first.IsSubmenuOpen = true;
        await Task.Delay(400);
        T.Shot(((System.Windows.Interop.HwndSource)PresentationSource.FromVisual((MenuItem)first.Items[0])!).Handle, "snippets-submenu");
        popup.IsOpen = false;
        T.Inv(w, "CloseTab", T.Tabs(w)[^1]);
        SnippetStore.Save([]);
        File.Delete(old);
    }

    static async Task KeepSession(MainWindow w, ServerProfile server)
    {
        T.Section("斷線後接回原本的工作");
        T.Eq(SshView.TmuxEnter("omnihost", true, "htop"), "tmux attach-session -d -t '=omnihost'", "接回時不再執行登入後的指令");
        T.Eq(SshView.TmuxEnter("omnihost", false, ""), "tmux new-session -s omnihost", "沒有登入後的指令");
        // 給真的 tmux 驗證用（見檔案內容）
        File.WriteAllText(Path.Combine(T.Out, "tmux-commands.txt"), string.Join("\n", SshView.TmuxCheck("omnihost"),
            SshView.TmuxEnter("omnihost", false, "cd /usr/lib; echo \"it's $HOME\" 'a b' \\;;"), SshView.TmuxEnter("omnihost", true, ""), SshView.TmuxPath("omnihost")) + "\n");

        server.KeepSession = true;
        server.StartupCommand = "cd /srv";
        string state = "new", path = "/srv/app";
        MiniSsh.Exec = c => c == SshView.TmuxCheck("omnihost") || c == SshView.TmuxCheck("omnihost-2") ? state + "\n" : c == SshView.TmuxPath("omnihost") ? path + "\n" : null;
        lock (MiniSsh.Typed) MiniSsh.Typed.Clear();
        var view = (SshView)(await UiTests.ConnectSsh(w))!;
        await T.Until(() => MiniSsh.TypedText.Length > 0, 5);
        T.Eq(MiniSsh.TypedText, SshView.TmuxEnter("omnihost", false, "cd /srv") + "\r", "第一次：新建工作並執行登入後的指令");
        T.Ok(view.SessionKept, "知道終端機在 tmux 裡");
        T.Eq((string)T.Inv(view, "CurrentDirectory", T.Fld(view, "_remote"))!, "/srv/app", "目前的資料夾問 tmux");

        async Task<SshView> Another(string expected)
        {
            lock (MiniSsh.Typed) MiniSsh.Typed.Clear();
            var before = Terminals(w);
            _ = T.Inv(w, "ConnectToAsync", server, false, null, "x", 0, -1, true, null, null, 0, null);
            await T.Until(() => Terminals(w).Except(before).Any(v => v.State == SessionState.Connected) && MiniSsh.TypedText.Length > 0, 30);
            await Task.Delay(200);
            T.Eq(MiniSsh.TypedText, expected, "再開一個分頁：" + expected);
            return Terminals(w).Except(before).Single();
        }
        state = "old";
        var second = await Another("tmux attach-session -d -t '=omnihost-2'\r");

        // 兩個分頁都斷線後各自重新連線：各自接回自己的工作，不會少一個分頁
        foreach (var v in new[] { view, second }) ((TaskCompletionSource<string?>)T.Fld(v, "_ended")!).TrySetResult("測試斷線");
        T.Ok(await T.Until(() => Terminals(w).All(v => v.State == SessionState.Ended), 5), "兩個都斷了");
        foreach (var name in new[] { "omnihost-2", "omnihost" })
        {
            // 切過去等它自動重新連線
            T.Inv(w, "SelectTab", T.Tabs(w).Single(t => T.Fld(t, "View") is SshView v && v.SessionName == name));
            await T.Until(() => Terminals(w).Any(v => v.SessionName == name && v.State == SessionState.Connected), 20);
        }
        T.Eq(string.Join(",", Terminals(w).Select(v => v.SessionName).Order()), "omnihost,omnihost-2", "重新連線後兩個分頁都還在，各用各的");

        state = "none";
        foreach (var t in T.Tabs(w).Skip(1).ToList()) T.Inv(w, "CloseTab", t);
        view = await Another("cd /srv\r");
        T.Ok(!view.SessionKept, "沒有 tmux：照一般方式執行登入後的指令");
        foreach (var t in T.Tabs(w).Skip(1).ToList()) T.Inv(w, "CloseTab", t);
        (server.KeepSession, server.StartupCommand, MiniSsh.Exec) = (false, "", null);

        var d = new ServerDialog(server, [], []) { Owner = w, ShowActivated = false };
        d.Show();
        ((ListBox)T.Fld(d, "Sections")!).SelectedIndex = 1;
        await Task.Delay(300);
        T.Ok(((CheckBox)T.Fld(d, "KeepSessionBox")!) is { IsVisible: true, IsChecked: false }, "伺服器設定裡有勾選，預設關閉");
        T.Shot(d, "server-terminal");
        d.Close();
    }
}

/// <summary>總覽平常在主視窗的分頁裡；測試把它放進自己的視窗，才能同時開好幾個、改大小。</summary>
static class OverviewHost
{
    public static void Show(this OverviewView view, Window owner) => new Window { Owner = owner, ShowActivated = false, Width = 820, Height = 560, Content = view }.Show();
    public static void Close(this OverviewView view) { view.Stop(); Window.GetWindow(view)!.Close(); }
}
