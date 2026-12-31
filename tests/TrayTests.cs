using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using OmniHost;

/// <summary>通知區圖示的右鍵選單：開著的分頁、最近連線、主機很多時的長度、鎖定。</summary>
static class TrayTests
{
    static ContextMenu Menu(MainWindow w) => (ContextMenu)T.Inv(w, "TrayMenu")!;
    static string Name(object item) => item is Separator s ? s.Tag is string t ? "【" + t + "】" : "－" : AutomationProperties.GetName((MenuItem)item);
    static List<string> Names(ItemsControl menu) => [.. menu.Items.Cast<object>().Select(Name)];

    static async Task Shot(MainWindow w, string name, string? sub = null)
    {
        var menu = Menu(w);
        (menu.PlacementTarget, menu.Placement) = (w, System.Windows.Controls.Primitives.PlacementMode.Center);
        for (int i = 0; i < 5 && !menu.IsOpen; i++) { menu.IsOpen = true; await Task.Delay(300); }
        if (PresentationSource.FromVisual(menu) is HwndSource shown) T.Shot(shown.Handle, name);
        if (sub != null && menu.Items.OfType<MenuItem>().Single(m => Name(m).StartsWith(sub)) is var more)
        {
            more.IsSubmenuOpen = true;
            await Task.Delay(400);
            if (PresentationSource.FromVisual((MenuItem)more.Items[0]) is HwndSource child) T.Shot(child.Handle, name + "-more");
        }
        menu.IsOpen = false;
        await Task.Delay(100);
    }

    static async Task Click(ContextMenu menu, string start)
    {
        menu.Items.OfType<MenuItem>().First(m => Name(m).StartsWith(start)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Task.Delay(300);
    }

    public static async Task Run(MainWindow w)
    {
        T.Section("通知區選單");
        foreach (var t in T.Tabs(w).Skip(1)) T.Inv(w, "CloseTab", t);
        await Task.Delay(300);
        string open = T.Tr("開啟 OmniHost"), tabsTitle = "【" + T.Tr("開著的分頁") + "】", recentTitle = "【" + T.Tr("最近連線") + "】", settings = T.Tr("設定…"), exit = T.Tr("結束 OmniHost");
        string moreTabs(int n) => L.F($"其他分頁（{n}）");
        string moreServers(int n) => L.F($"其他伺服器（{n}）");
        var servers = T.Servers(w);
        var ssh = servers.Single(s => s.IsSsh);
        servers.Clear();
        var menu = Menu(w);
        T.Ok(Names(menu).SequenceEqual([open, "－", settings, exit]), "沒有伺服器也沒有分頁：只有開啟、設定、結束");

        // 10 台：連不上的位址，開了就是「已中斷」
        for (int i = 0; i < 10; i++)
            servers.Add(new ServerProfile { Kind = ServerKind.Vnc, Name = $"host_{i}", Host = "127.0.0.1", Port = 1, RememberPassword = true, LastConnected = i < 9 ? DateTime.Today.AddDays(-i).AddHours(9) : null });
        CredentialStore.Save("127.0.0.1", 1, "", "x"); // 測試時只放在記憶體；有密碼才不會跳出來問
        menu = Menu(w);
        T.Ok(Names(menu).SequenceEqual([open, "－", recentTitle, .. servers.Take(6).Select(s => $"{s.DisplayName} {s.LastConnectedShort}"), moreServers(4), "－", settings, exit]),
             "10 台都沒開：列最近連線的 6 台，其餘收進子選單：" + string.Join("｜", Names(menu)));
        T.Ok(Names(menu.Items.OfType<MenuItem>().Single(m => Name(m) == moreServers(4))).Select(n => n.Split(' ')[0]).SequenceEqual(["host_6", "host_7", "host_8", "host_9"]), "子選單有其餘 4 台，沒連過的也找得到");
        await Shot(w, "tray-recent", moreServers(4));

        // 按選單上的伺服器：連線並切過去
        await Click(Menu(w), "host_2 ");
        T.Ok(await T.Until(() => T.Tabs(w).Count == 2 && T.Fld(T.Tabs(w)[1], "View") is ISessionView { State: SessionState.Ended }), "按伺服器就連線");
        T.Ok(ReferenceEquals(T.Fld(w, "_active"), T.Tabs(w)[1]), "切到那個分頁");
        var tab = T.Tabs(w)[1];
        T.Inv(w, "SelectTab", T.Tabs(w)[0]);
        menu = Menu(w);
        T.Ok(Names(menu).SequenceEqual([open, "－", tabsTitle, $"host_2 {T.Tr("已中斷")}", recentTitle, .. servers.Where(s => s.Name != "host_2").Take(5).Select(s => $"{s.DisplayName} {s.LastConnectedShort}"), moreServers(4), "－", settings, exit]),
             "開著的排最前面，不在最近連線裡重複，合計還是 6 台：" + string.Join("｜", Names(menu)));
        await Click(menu, "host_2 ");
        T.Ok(T.Tabs(w).Count == 2 && ReferenceEquals(T.Fld(w, "_active"), tab), "按開著的分頁：切過去，沒有多開");

        // 10 台全開，再加一個連線中的 SSH：斷線的排前面
        foreach (var s in servers.Where(s => s.Name != "host_2").ToList()) T.Inv(w, "ConnectServer", s);
        T.Ok(await T.Until(() => T.Tabs(w).Count == 11 && T.Tabs(w).Skip(1).All(t => T.Fld(t, "View") is ISessionView { State: SessionState.Ended })), "（準備）10 台都開著");
        menu = Menu(w);
        T.Ok(Names(menu).Count == 13 && Names(menu)[9] == moreTabs(4) && !Names(menu).Contains(recentTitle), "10 台全開著：列 6 個分頁，其餘收進「其他分頁」：" + string.Join("｜", Names(menu)));

        // 換成一台已連線的 SSH 和一個斷線的，斷線的即使後開也排前面
        foreach (var t in T.Tabs(w).Skip(1)) T.Inv(w, "CloseTab", t);
        servers.Insert(0, ssh);
        _ = T.Inv(w, "ConnectToAsync", ssh, false, null, "x", 0, -1, true, null, null, 0, null); // 前面的測試已經信任主機金鑰
        bool connected = await T.Until(() => T.Tabs(w).Count == 2 && T.Fld(T.Tabs(w)[1], "View") is ISessionView { State: SessionState.Connected }, 40);
        T.Ok(connected, "（準備）SSH 連上了");
        if (connected)
        {
            T.Inv(w, "ConnectServer", servers.Single(s => s.Name == "host_0"));
            await T.Until(() => T.Tabs(w).Count == 3 && T.Fld(T.Tabs(w)[2], "View") is ISessionView { State: SessionState.Ended });
            menu = Menu(w);
            T.Ok(Names(menu).Skip(3).Take(2).SequenceEqual([$"host_0 {T.Tr("已中斷")}", $"{ssh.DisplayName} {T.Tr("已連線")}"]), "斷線的排在已連線的前面：" + string.Join("｜", Names(menu)));
            await Shot(w, "tray-tabs");
            Appearance.Set(new("dark", Palette: "forest"));
            await Shot(w, "tray-dark");
            Appearance.Set(new("light"));
        }

        // 主視窗縮在通知區時，從選單開回來
        w.Hide();
        await Click(Menu(w), open);
        T.Ok(w.IsVisible, "「開啟 OmniHost」：視窗開回來");
        await Click(Menu(w), settings);
        T.Ok(T.Fld(w, "_settings") is SettingsWindow { IsVisible: true }, "「設定…」：打開設定視窗");
        (T.Fld(w, "_settings") as SettingsWindow)?.Close();

        // 問要不要結束時，又從通知區開啟或結束：WPF 這時不允許打開或關閉主視窗，不能當掉
        async Task<string> AskExit(Action during)
        {
            _ = w.Dispatcher.BeginInvoke(() => Menu(w).Items.OfType<MenuItem>().Last().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)));
            ConfirmDialog? Dialog() => Application.Current.Windows.OfType<ConfirmDialog>().SingleOrDefault(d => d.IsVisible);
            if (!await T.Until(() => Dialog() != null, 5)) return "";
            string text = Dialog()!.FullText;
            during();
            await Task.Delay(300);
            Dialog()?.Answer(MessageBoxResult.Cancel);
            await Task.Delay(300);
            return text;
        }
        if (connected)
        {
            string error = "";
            string text = await AskExit(() =>
            {
                try { T.Inv(w, "ShowFromTray"); foreach (var i in Menu(w).Items.OfType<MenuItem>().Where(m => Name(m) == open || Name(m) == exit || Name(m) == settings)) i.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); }
                catch (Exception ex) { error = (ex.InnerException ?? ex).Message; }
            });
            T.Ok(text.Contains(ssh.DisplayName) && error == "", "正在問要不要結束時再按開啟、設定、結束：不會當掉 " + error);
            T.Ok(w.IsVisible && T.Fld(w, "_settings") == null, "按取消就繼續使用");
        }

        for (int i = 10; i < 60; i++) servers.Add(new ServerProfile { Kind = ServerKind.Rdp, Name = $"host_{i}", Host = "127.0.0.1", Port = 1 });
        T.Ok(Menu(w).Items.Count <= 14, "60 台：選單不會變長");
        await Shot(w, "tray-many", T.Tr("其他伺服器（{0}）").Split('{')[0]);

        var left = Menu(w);
        (left.PlacementTarget, left.Placement) = (w, System.Windows.Controls.Primitives.PlacementMode.Center);
        for (int i = 0; i < 5 && !left.IsOpen; i++) { left.IsOpen = true; await Task.Delay(300); }
        T.Ok(left.IsOpen, "（準備）鎖定時選單開著");
        T.Inv(w, "Lock");
        T.Ok(!left.IsOpen, "鎖定時關掉已經打開的選單");
        T.Notices.Clear();
        T.Inv(w, "ShowNotice", "secret-host", "secret text", (Action)(() => { }));
        T.Ok(T.Notices.Count == 1 && !(T.Notices[0].Item1 + T.Notices[0].Item2).Contains("secret"), "鎖定中的通知不露出伺服器名稱");
        if (connected)
        {
            string text = await AskExit(() => { });
            T.Ok(text.Length > 0 && !text.Contains(ssh.DisplayName), "鎖定中結束：只說有幾個連線，不列名稱：" + text);
        }
        T.Inv(w, "Settings_Click", null, null);
        T.Ok(T.Fld(w, "_settings") == null, "鎖定中打不開設定");
        T.Ok(Names(Menu(w)).SequenceEqual([open, "－", exit]), "鎖定中：只能開啟或結束，看不到伺服器：" + string.Join("｜", Names(Menu(w))));
    }
}
