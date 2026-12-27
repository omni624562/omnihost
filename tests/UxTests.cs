using System.Windows;
using System.Windows.Controls;
using OmniHost;

/// <summary>操作上的保護：搜尋、切換分頁、關閉前確認、同步輸入的提示、背景分頁重新連線。</summary>
static class UxTests
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hwnd, uint msg, nint w, nint l);

    public static async Task Run(MainWindow w)
    {
        var server = T.Servers(w).Single(s => s.Kind == ServerKind.Ssh);
        var home = T.Tabs(w)[0];
        object Active() => T.Fld(w, "_active")!;

        T.Section("主機欄寫成「帳號@主機:Port」");
        T.Eq(ServerProfile.SplitHost(" pi@192.168.1.5:2222 "), ("192.168.1.5", "pi", "2222"), "帳號、主機、Port 拆開");
        T.Eq(ServerProfile.SplitHost("192.168.1.10:3390"), ("192.168.1.10", null, "3390"), "只有 Port");
        T.Eq(ServerProfile.SplitHost("nas.local"), ("nas.local", null, null), "一般主機名稱不動");
        T.Eq(ServerProfile.SplitHost("fe80::1:2"), ("fe80::1:2", null, null), "IPv6 位址不拆");
        T.Eq(ServerProfile.SplitHost("host:99999"), ("host:99999", null, null), "不是 Port 的數字不拆");

        T.Section("首頁搜尋");
        server.Group = "機房";
        T.Inv(w, "RefreshServers");
        var search = (TextBox)T.Fld(w, "SearchBox")!;
        var cards = (System.Collections.IEnumerable)T.Fld(w, "_serverCards")!;
        search.Text = "機房";
        await Task.Delay(300);
        T.Ok(cards.Cast<object>().Contains(server), "打群組名稱找得到那個群組的伺服器");
        string summary = ((TextBlock)T.Fld(w, "ServerSummary")!).Text;
        T.Has(summary, "Enter", "寫出按 Enter 會連線");
        T.Has(summary, server.DisplayName, "寫出會連到哪一台");
        T.Eq(((FrameworkElement)T.Fld(w, "TunnelAddLink")!).Visibility, Visibility.Collapsed, "搜尋中不顯示跳板主機那一區");
        search.Text = "";
        await Task.Delay(200);

        object? view = await UiTests.ConnectSsh(w);
        if (view == null) return;
        object Tab() => T.Tabs(w).Single(t => T.Fld(t, "View")?.GetType().Name == "SshView");
        var web = (Microsoft.Web.WebView2.Wpf.WebView2)T.Fld(view, "Web")!;
        async Task<string> Bar() => System.Text.Json.JsonSerializer.Deserialize<string>((string)await web.CoreWebView2.ExecuteScriptAsync(
            "(() => { const b = document.getElementById('broadcast'); return getComputedStyle(b).display + '|' + b.textContent; })()"))!;

        T.Section("看得出現在是哪一台");
        T.Eq(w.Title, server.DisplayName + " - OmniHost", "視窗標題是伺服器名稱");
        T.Inv(w, "SelectTab", home);
        T.Eq(w.Title, "OmniHost", "回首頁變回 OmniHost");

        T.Section("已連線的 SSH：再點一次是切過去");
        T.Inv(w, "ConnectServer", server);
        await Task.Delay(500);
        T.Eq(T.Tabs(w).Count, 2, "沒有多開一個分頁");
        T.Ok(ReferenceEquals(Active(), Tab()), "切到原本的分頁");

        T.Section("切換分頁的快速鍵");
        T.Inv(w, "StepTab", 1);
        T.Ok(ReferenceEquals(Active(), home), "下一個分頁（繞回首頁）");
        T.Inv(w, "StepTab", -1);
        T.Ok(ReferenceEquals(Active(), Tab()), "上一個分頁");
        // 直接送快速鍵的訊息給自己的視窗，不模擬按鍵
        void Hotkey(int number) => SendMessage(new System.Windows.Interop.WindowInteropHelper(w).Handle, 0x0312, 0x5150 + number, 0);
        Hotkey(1);
        T.Ok(ReferenceEquals(Active(), home), "Ctrl+Alt+1 是首頁");
        Hotkey(2);
        T.Ok(ReferenceEquals(Active(), Tab()), "Ctrl+Alt+2 是第一個連線分頁");
        Hotkey(9);
        T.Ok(ReferenceEquals(Active(), Tab()), "沒有那個分頁時不動");

        T.Section("關閉連線中的 SSH 分頁");
        var bot = new DialogBot(w, "close-cancel", T.IdCancel);
        T.Inv(w, "UserCloseTab", Tab());
        var texts = await bot.Done();
        T.Eq(texts.Count, 1, "先問");
        if (texts.Count > 0) T.Has(texts[0], server.DisplayName, "寫出是哪一台");
        T.Eq(T.Tabs(w).Count, 2, "取消：分頁還在");
        T.Eq(T.Prop(view, "State")!.ToString(), "Connected", "取消：連線還在");

        T.Section("同步輸入");
        void Click() => T.PickTab(w, Tab(), "同步輸入");
        bot = new DialogBot(w, "broadcast-cancel", T.IdCancel);
        Click();
        texts = await bot.Done();
        T.Eq(texts.Count, 1, "打開前先問");
        if (texts.Count > 0) T.Has(texts[0], server.DisplayName, "列出會收到的分頁");
        T.Eq(T.Fld(w, "_broadcast"), false, "取消：沒有打開");
        T.Has(await Bar(), "none|", "取消：終端機沒有提示");
        bot = new DialogBot(w, "broadcast-on", T.IdYes);
        Click();
        await bot.Done();
        T.Eq(T.Fld(w, "_broadcast"), true, "確認後打開");
        T.Ok(T.TabMenu(w, Tab()).Single(m => (string)m.Header == T.Tr("同步輸入")).IsChecked, "選單裡「同步輸入」打勾");
        string bar = "";
        for (int i = 0; i < 30 && !(bar = await Bar()).StartsWith("block|"); i++) await Task.Delay(100);
        T.Ok(bar.StartsWith("block|") && bar.Length > 8, "終端機上方顯示提示：" + bar);
        T.Inv(view, "ShowNotice", "別的訊息", false);
        await Task.Delay(400);
        T.Has(await Bar(), "block|", "跳出別的訊息時，提示還在");
        T.Shot(w, "broadcast");
        bot = new DialogBot(w, "broadcast-paste", T.IdCancel);
        T.Inv(view, "PasteText", "id\nwhoami\n");
        texts = await bot.Done();
        T.Eq(texts.Count, 1, "貼上多行仍然先問");
        bot = new DialogBot(w, "broadcast-off");
        Click();
        T.Eq((await bot.Done(1)).Count, 0, "關閉不用確認");
        T.Eq(T.Fld(w, "_broadcast"), false, "關閉了");
        await Task.Delay(300);
        T.Has(await Bar(), "none|", "提示收起來");

        T.Section("正常登出的分頁");
        T.Inv(view, "SendInput", "exit\r");
        await T.Until(() => T.Prop(view, "State")!.ToString() == "Ended", 8);
        T.Inv(w, "SelectTab", home);
        await Task.Delay(300);
        T.Eq(server.TileStatus, "", "磚不標成錯誤");
        T.Has(server.TileText, T.Tr("已結束 · 按一下重新連線"), "磚上寫已結束");

        T.Section("背景的 SSH 分頁自動重新連線");
        var ended = Tab();
        _ = T.Inv(w, "AutoReconnectAsync", ended, view, server, false, "x", 1);
        await Task.Delay(4500); // 倒數 3 秒後原本會切過去重連
        T.Ok(ReferenceEquals(Active(), home), "沒有把畫面從首頁切走");
        T.Ok(T.Tabs(w).Contains(ended), "分頁留在原地等");
        T.Inv(w, "SelectTab", ended);
        bool again = await T.Until(() => T.Tabs(w).Select(t => T.Fld(t, "View")).Any(v => v?.GetType().Name == "SshView" && !ReferenceEquals(v, view) &&
                                                                                    T.Prop(v!, "State")!.ToString() == "Connected"), 20);
        T.Ok(again, "切到那個分頁才重新連線");

        T.Section("關閉視窗前");
        bot = new DialogBot(w, "exit-cancel", T.IdCancel);
        var closing = new System.ComponentModel.CancelEventArgs();
        T.Inv(w, "Window_Closing", null, closing);
        texts = await bot.Done();
        T.Eq(texts.Count, 1, "還有 SSH 連線時先問");
        T.Ok(closing.Cancel, "取消：視窗不關");
    }
}
