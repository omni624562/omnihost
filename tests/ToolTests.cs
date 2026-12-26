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
