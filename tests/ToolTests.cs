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
        await Ending(w, server);
        await Alerts(w, server);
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
        async Task Command(double seconds)
        {
            T.Notices.Clear();
            await Task.Delay(1300); // 等前一個指令的檢查結束
            typeof(SshView).GetField("_runningSince", T.F)!.SetValue(view, DateTime.Now.AddSeconds(-seconds));
            view.SendInput("make\r");
            await Task.Delay(2500);
        }
        T.Inv(w, "SelectTab", T.Tabs(w)[0]);
        await Command(2);
        T.Ok(T.Notices.Count == 0 && bell.Visibility == Visibility.Collapsed, "很快就完成的指令不提醒");
        await Command(75);
        T.Ok(T.Notices.Count == 1 && bell.Visibility == Visibility.Visible, "在別的分頁時，長指令完成會提醒（終端機沒顯示也看得出來）");
        T.Eq(T.Notices.FirstOrDefault().Text ?? "", T.Tr("指令執行完了，花了 {0}").Replace("{0}", T.Tr("{0} 分 {1} 秒").Replace("{0}", "1").Replace("{1}", "15")), "寫出花了多久");
        T.Shot(w, "tab-alert");
        T.Notices[0].Open();
        await Task.Delay(300);
        T.Ok(ReferenceEquals(T.Fld(w, "_active"), tab) && bell.Visibility == Visibility.Collapsed, "點通知就切到那個分頁，鈴鐺消失");

        var setting = (MenuItem)T.Fld(w, "TabAlerts")!;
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

    static async Task<SshView> Open(MainWindow w, ServerProfile server)
    {
        var before = Terminals(w);
        _ = T.Inv(w, "ConnectToAsync", server, false, null, "x", 0, -1, true, null, null, 0);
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
        var help = new SnippetsDialog { Owner = w, ShowActivated = false };
        help.Show();
        await Task.Delay(100);
        T.Shot(help, "snippets");
        help.Close();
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
        T.Eq((string)T.Inv(view, "CurrentDirectory", T.Fld(view, "_ssh"))!, "/srv/app", "目前的資料夾問 tmux");

        async Task<SshView> Another(string expected)
        {
            lock (MiniSsh.Typed) MiniSsh.Typed.Clear();
            var before = Terminals(w);
            _ = T.Inv(w, "ConnectToAsync", server, false, null, "x", 0, -1, true, null, null, 0);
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
