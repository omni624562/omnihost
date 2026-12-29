using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using OmniHost;

/// <summary>終端機一次收到大量輸出，以及顯示終端機的 WebView2 停掉。</summary>
static class FloodTests
{
    static long Memory() { using var me = Process.GetCurrentProcess(); return me.PrivateMemorySize64 / 1048576; }

    public static async Task Run(MainWindow w, SshView view)
    {
        T.Section("關掉的分頁會釋放");
        async Task<WeakReference> OpenAndClose()
        {
            T.Inv(w, "OpenAnother", T.Tabs(w)[1]);
            await T.Until(() => T.Tabs(w).Count == 3 && T.Tabs(w).Skip(1).All(t => T.Fld(t, "View") is SshView { State: SessionState.Connected }));
            var other = T.Tabs(w).First(t => T.Fld(t, "View") is SshView v && v != view);
            var gone = new WeakReference(T.Fld(other, "View"));
            T.Inv(w, "CloseTab", other);
            return gone;
        }
        var closed = await OpenAndClose();
        T.Ok(await T.Until(() => { GC.Collect(); GC.WaitForPendingFinalizers(); return !closed.IsAlive; }, 10), "關掉終端機分頁後，記憶體會還回去");
        T.Inv(w, "SelectTab", T.Tabs(w)[1]);

        T.Section("大量輸出");
        var web = (Microsoft.Web.WebView2.Wpf.WebView2)T.Fld(view, "Web")!;
        async Task<string> Js(string code) => await web.CoreWebView2.ExecuteScriptAsync(code);
        await Js("window.lines = 0; term.onLineFeed(() => lines++)");
        const string Last = "[...Array(term.rows).keys()].some(i => term.buffer.active.getLine(term.buffer.active.baseY + i).translateToString(true) === 'flood-end')";
        const int Mb = 64;
        long before = Memory(), peak = 0, slowest = 0;
        var clock = Stopwatch.StartNew();
        await Js("lines = 0");
        view.SendInput($"flood {Mb * 1024}\r");
        while (clock.Elapsed.TotalSeconds < 60 && await Js(Last) != "true")
        {
            var one = Stopwatch.StartNew();
            await Js("1");
            (slowest, peak) = (Math.Max(slowest, one.ElapsedMilliseconds), Math.Max(peak, Memory()));
            await Task.Delay(50);
        }
        T.Log($"  {Mb} MB 用了 {clock.ElapsedMilliseconds} ms，記憶體 {before} → 最高 {peak} MB，頁面最久 {slowest} ms 沒回應");
        T.Eq(int.Parse(await Js("lines")) - Mb * 32 * 320, 1, "每一行都有畫出來（另外一行是結尾）");
        T.Ok(peak - before < 400, "記憶體不會跟著輸出量一直漲");
        T.Eq((int)T.Fld(view, "_drawing")! < 65536, true, "畫完後沒有卡著的量");
        view.SendInput("after\r");
        T.Ok(await T.Until(() => MiniSsh.TypedText.EndsWith("after\r"), 5), "之後照常可以打字");

        T.Section("看不到首頁時不檢查線上狀態");
        object home = T.Tabs(w)[0], tab = T.Tabs(w)[1];
        T.Ok(!(bool)T.Prop(w, "TilesShown")!, "在終端機分頁：不檢查");
        typeof(MainWindow).GetField("_checkedOnline", T.F)!.SetValue(w, DateTime.UtcNow.AddMinutes(-1));
        T.Inv(w, "SelectTab", home);
        T.Ok((bool)T.Prop(w, "TilesShown")! && DateTime.UtcNow - (DateTime)T.Fld(w, "_checkedOnline")! < TimeSpan.FromSeconds(10), "回到首頁：馬上檢查一次");
        T.Inv(w, "SelectTab", tab);

        T.Section("WebView2 停掉");
        using (var browser = Process.GetProcessById((int)web.CoreWebView2.BrowserProcessId)) browser.Kill(); // 測試自己開的
        SshView? Now() => T.Tabs(w).Select(t => T.Fld(t, "View")).OfType<SshView>().FirstOrDefault();
        T.Ok(await T.Until(() => view.State == SessionState.Ended, 10), "連線結束，不會留下空白的分頁");
        T.Has(view.EndError ?? "", T.Tr("顯示終端機的 WebView2 意外停止了"), "說明原因");
        T.Ok(await T.Until(() => Now() is { State: SessionState.Connected } v && v != view, 30), "自動重新連線，終端機重新出現");
        T.Shot(w, "after-webview-crash");
    }
}
