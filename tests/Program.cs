using System.Collections;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using OmniHost;

/// <summary>
/// 測試的進入點與共用工具。
/// 用法：OmniHost.Tests.exe &lt;組別&gt; &lt;輸出資料夾&gt; &lt;專案資料夾&gt; &lt;語言 zh-TW|en&gt; [要檢查的執行檔]（平常由 run.ps1 呼叫）
///
/// 安全規則：
/// ・一定要設定 OMNIHOST_DATA，而且要在暫存資料夾的 OmniHostTests 底下、是空的，否則不執行。
///   主程式看到這個變數會改用該資料夾存設定，認證管理員的項目也會加上不同的前綴。
/// ・只連 127.0.0.1；不動剪貼簿、不移動滑鼠、不送鍵盤輸入；視窗不搶焦點。
/// </summary>
static class T
{
    public const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
    public const int IdOk = 1, IdCancel = 2, IdYes = 6, IdNo = 7;
    public const string SshServerId = "77e53f1f-2f83-4228-84c8-9c8ec069d730";

    public static readonly Assembly App = typeof(MainWindow).Assembly;
    public static string Out = "", Repo = "", Lang = "", Data = "";
    static int _failed, _passed;
    static readonly object Lock = new();

    public static void Log(string s)
    {
        lock (Lock) { Console.WriteLine(s); File.AppendAllText(Path.Combine(Out, "log.txt"), s + "\n"); }
    }
    static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    public static void Section(string name) => Log("■ " + name);
    public static void Ok(bool ok, string what)
    {
        if (ok) Interlocked.Increment(ref _passed); else Interlocked.Increment(ref _failed);
        Log((ok ? "  OK   " : "  FAIL ") + what);
    }
    public static void Eq<TV>(TV actual, TV expected, string what) =>
        Ok(Equals(actual, expected), Equals(actual, expected) ? what : $"{what}（預期「{expected}」，實際「{actual}」）");
    public static void Has(string text, string part, string what) =>
        Ok(text.Contains(part), text.Contains(part) ? what : $"{what}（找不到「{part}」，內容：{OneLine(text)}）");
    public static void Lacks(string text, string part, string what) =>
        Ok(!text.Contains(part), !text.Contains(part) ? what : $"{what}（不該出現「{part}」，內容：{OneLine(text)}）");
    public static string OneLine(string s) => s.Replace("\r", "").Replace("\n", "⏎");

    // ── 反射：主程式大多數成員不是公開的 ─────────────────
    public static Type Type(string name) => App.GetType("OmniHost." + name) ?? throw new Exception("找不到類別 " + name);
    public static object? Fld(object o, string name) =>
        (o.GetType().GetField(name, F) ?? throw new Exception($"{o.GetType().Name} 沒有欄位 {name}")).GetValue(o);
    public static object? Prop(object o, string name) =>
        (o.GetType().GetProperty(name, F) ?? throw new Exception($"{o.GetType().Name} 沒有屬性 {name}")).GetValue(o);
    public static object? Inv(object o, string name, params object?[] args) => Call(o.GetType(), o, name, args);
    public static object? Static(string type, string name, params object?[] args) => Call(Type(type), null, name, args);
    static object? Call(Type t, object? o, string name, object?[] args)
    {
        var m = t.GetMethods(F).FirstOrDefault(x => x.Name == name && x.GetParameters().Length == args.Length)
                ?? throw new Exception($"{t.Name} 沒有 {args.Length} 個參數的方法 {name}");
        try { return m.Invoke(o, args); }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }
    /// <summary>主程式的翻譯（測試比對畫面文字時用，兩種語言都能跑）。</summary>
    public static string Tr(string text) => (string)Static("L", "T", text)!;

    public static async Task<bool> Until(Func<bool> done, int seconds = 15)
    {
        for (int i = 0; i < seconds * 20 && !done(); i++) await Task.Delay(50);
        return done();
    }

    // ── 截圖（只拍自己的視窗）─────────────────────────────
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Rect r);
    struct Rect { public int L, T, R, B; }

    public static void Shot(IntPtr hwnd, string name)
    {
        try
        {
            if (!GetWindowRect(hwnd, out var r) || r.R - r.L <= 0 || r.B - r.T <= 0) return;
            using var bmp = new System.Drawing.Bitmap(r.R - r.L, r.B - r.T);
            using (var g = System.Drawing.Graphics.FromImage(bmp)) { var hdc = g.GetHdc(); PrintWindow(hwnd, hdc, 2); g.ReleaseHdc(hdc); }
            bmp.Save(Path.Combine(Out, name + ".png"));
        }
        catch (Exception e) when (e is ExternalException or ArgumentException) { Log("  （截圖失敗：" + e.Message + "）"); }
    }
    public static void Shot(Window w, string name) => Shot(new WindowInteropHelper(w).Handle, name);

    // ── 進入點 ───────────────────────────────────────────
    [STAThread]
    static int Main(string[] a)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (a.Length < 4) { Console.Error.WriteLine("用法：OmniHost.Tests <unit|import|paste|status|about|titlebar|ux|more|vnc|forward|ai|tools|multi|overview|sftp|relay|edit|panes|accounts|palette|look|published> <輸出資料夾> <專案資料夾> <zh-TW|en>"); return 2; }
        string group = a[0];
        (Out, Repo, Lang) = (Path.GetFullPath(a[1]), Path.GetFullPath(a[2]), a[3]);
        if (!PrepareData()) return 2;
        Directory.CreateDirectory(Out);
        if (group == "crash") { Crash(); return 0; }
        if (group != "unit") CredentialStore.Memory = []; // 真的認證管理員由 unit 組測
        Log($"== {group}（{Lang}）");
        // 卡住時（例如跳出沒預期的視窗）自己結束，不留下程式
        var watchdog = new Timer(_ => { Ok(false, "逾時 120 秒，測試中止"); KillChildren(); Environment.Exit(3); }, null, 120_000, Timeout.Infinite);
        try
        {
            switch (group)
            {
                case "unit": Start(null); UnitTests.Run(); DiffTests.Unit(); break;
                case "import": Start(null); RunUi(UiTests.Import); break;
                case "titlebar": Start(null); RunUi(async w => { await UiTests.TitleBar(w); await ColorTests.Run(w); }); break;
                case "paste": Start(MiniSsh.Start(Log)); RunUi(UiTests.Paste); break;
                case "status": Start(MiniSsh.Start(Log), hostStatus: true); RunUi(UiTests.Status); break;
                case "about": Start(null); RunUi(async w => { await UiTests.About(w); await LogTests.Run(w); }); break;
                case "ux": Start(MiniSsh.Start(Log)); RunUi(UxTests.Run); break;
                case "more": Start(MiniSsh.Start(Log)); RunUi(MoreTests.Run); break;
                case "forward": Start(MiniSsh.Start(Log)); RunUi(ForwardTests.Run); break;
                case "ai": Start(MiniSsh.Start(Log)); RunUi(AiTests.Run); break;
                case "tools": Start(MiniSsh.Start(Log)); RunUi(ToolTests.Run); break;
                case "multi": Start(MiniSsh.Start(Log)); RunUi(ToolTests.RunMany); break;
                case "overview": Start(MiniSsh.Start(Log)); RunUi(ToolTests.RunOverview); break;
                case "relay": Start(MiniSsh.Start(Log)); RunUi(SftpTests.RunRelay); break;
                case "sftp": Start(MiniSsh.Start(Log)); RunUi(SftpTests.Run); break;
                case "edit": Start(MiniSsh.Start(Log)); RunUi(EditTests.Run); break;
                case "panes": Start(MiniSsh.Start(Log)); RunUi(PaneTests.Run); break;
                case "accounts": Start(MiniSsh.Start(Log)); RunUi(AccountTests.Run); break;
                case "palette": Start(MiniSsh.Start(Log), hostStatus: true); RunUi(PaletteTests.Run); break;
                case "look": Start(MiniSsh.Start(Log)); RunUi(LookTests.Run); break;
                case "vnc": Start(null); RunUi(VncTests.Run); break;
                case "published": Published.Run(a.ElementAtOrDefault(4) ?? ""); break;
                default: Console.Error.WriteLine("沒有這個組別：" + group); return 2;
            }
        }
        catch (Exception e) { Ok(false, "例外：" + e); }
        GC.KeepAlive(watchdog);
        return Finish();
    }

    [DllImport("kernel32.dll")] static extern uint SetErrorMode(uint mode);
    /// <summary>由 about 組另外啟動：啟動主程式後故意丟出沒人處理的例外，看有沒有留下記錄。</summary>
    static void Crash()
    {
        SetErrorMode(3); // 不跳 Windows 的錯誤視窗
        Start(null);
        Window.ShowActivatedProperty.OverrideMetadata(typeof(MainWindow), new FrameworkPropertyMetadata(false));
        Dispatcher.CurrentDispatcher.BeginInvoke(() => throw new InvalidOperationException("test-crash"), DispatcherPriority.ApplicationIdle);
        App.EntryPoint!.Invoke(null, BindingFlags.DoNotWrapExceptions, null, App.EntryPoint.GetParameters().Length == 0 ? null : [Array.Empty<string>()], null);
    }

    // 測試自己啟動的程式：逾時中止時一併結束，不留在背景
    static readonly List<System.Diagnostics.Process> Children = [];
    public static System.Diagnostics.Process Track(System.Diagnostics.Process p) { lock (Children) Children.Add(p); return p; }
    static void KillChildren()
    {
        lock (Children)
            foreach (var p in Children)
                try { if (!p.HasExited) p.Kill(true); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
    }

    static int Finish()
    {
        if (_passed == 0 && _failed == 0) Ok(false, "沒有執行任何檢查");
        Log($"== 結果：通過 {_passed}，失敗 {_failed}");
        return _failed > 0 ? 1 : 0;
    }

    /// <summary>確認設定資料夾是隔離的，沒問題才建立。</summary>
    static bool PrepareData()
    {
        Data = Environment.GetEnvironmentVariable("OMNIHOST_DATA") ?? "";
        string temp = Path.GetFullPath(Path.GetTempPath());
        bool isolated = Data.Length > 0 && Path.GetFullPath(Data).StartsWith(temp, StringComparison.OrdinalIgnoreCase) &&
                        Data.Contains("OmniHostTests", StringComparison.OrdinalIgnoreCase);
        if (!isolated)
        {
            Console.Error.WriteLine("拒絕執行：OMNIHOST_DATA 必須指到暫存資料夾裡的 OmniHostTests 底下（避免動到平常使用的設定）。請用 tests\\run.ps1 執行。");
            return false;
        }
        if (Directory.Exists(Data) && Directory.EnumerateFileSystemEntries(Data).Any())
        {
            Console.Error.WriteLine("拒絕執行：設定資料夾不是空的：" + Data);
            return false;
        }
        Directory.CreateDirectory(Data);
        return true;
    }

    /// <summary>寫入測試用的設定與伺服器清單（要在主程式的任何類別被用到之前）。</summary>
    public static void Start(int? sshPort, string? keyFile = null, bool hostStatus = false)
    {
        // 設定檔 v2：同步剪貼簿關、解析度跟隨視窗開、視窗位置用預設、排序依名稱…第 13 行是語言
        // 第 14 行（主機狀態列）平常不寫，用程式的預設值（關閉）；要測狀態列的組別才寫 1
        File.WriteAllLines(Path.Combine(Data, "settings.txt"), ["v2", "0", "1", "", "name", "", "", "0", "0", "", "0", "0", Lang, .. hostStatus ? new[] { "1" } : []]);
        string servers = """[{"Kind":0,"Name":"Test VNC","Host":"127.0.0.1","Port":1,"Id":"0043499f-53cd-49fd-a030-53ccda72c4b6"}""";
        if (sshPort is { } p)
            servers += $$""",{"Kind":2,"Name":"Test SSH","Host":"127.0.0.1","Port":{{p}},"User":"t","Id":"{{SshServerId}}","SshKeyFile":{{System.Text.Json.JsonSerializer.Serialize(keyFile ?? "")}}}""";
        File.WriteAllText(Path.Combine(Data, "servers.json"), servers + "]");
    }

    /// <summary>啟動主程式的視窗，視窗載入後在介面執行緒執行測試，做完就結束程式。</summary>
    public static readonly List<(string Title, string Text, Action Open)> Notices = [];
    static void RunUi(Func<MainWindow, Task> test)
    {
        // 測試視窗不搶使用者正在用的視窗的焦點
        Window.ShowActivatedProperty.OverrideMetadata(typeof(MainWindow), new FrameworkPropertyMetadata(false));
        Window.ShowActivatedProperty.OverrideMetadata(typeof(DetachedWindow), new FrameworkPropertyMetadata(false));
        Window.ShowActivatedProperty.OverrideMetadata(typeof(SettingsWindow), new FrameworkPropertyMetadata(false));
        Window.ShowActivatedProperty.OverrideMetadata(typeof(OverviewDialog), new FrameworkPropertyMetadata(false));
        Window.ShowActivatedProperty.OverrideMetadata(typeof(MultiRunDialog), new FrameworkPropertyMetadata(false));
        Window.ShowActivatedProperty.OverrideMetadata(typeof(FolderDiffDialog), new FrameworkPropertyMetadata(false));
        Window.ShowActivatedProperty.OverrideMetadata(typeof(FindFilesDialog), new FrameworkPropertyMetadata(false));
        Window.ShowActivatedProperty.OverrideMetadata(typeof(NameDialog), new FrameworkPropertyMetadata(false));
        var dispatcher = Dispatcher.CurrentDispatcher;
        dispatcher.UnhandledException += (_, e) => { e.Handled = true; Ok(false, "主程式發生例外：" + e.Exception); Environment.Exit(Finish()); };
        dispatcher.BeginInvoke(async () =>
        {
            try
            {
                while (Application.Current?.MainWindow is not { IsLoaded: true }) await Task.Delay(100);
                await Task.Delay(500);
                var main = (MainWindow)Application.Current.MainWindow;
                // 測試時不跳真的 Windows 通知，記下來就好
                main.GetType().GetField("_showNotice", F)!.SetValue(main, (Action<string, string, Action>)((title, text, open) => Notices.Add((title, text, open))));
                await test(main);
            }
            catch (Exception e) { Ok(false, "例外：" + e); }
            Environment.Exit(Finish()); // 直接結束：不存檔、不留在通知區
        }, DispatcherPriority.ApplicationIdle);
        App.EntryPoint!.Invoke(null, App.EntryPoint.GetParameters().Length == 0 ? null : [Array.Empty<string>()]);
        // 測試做完會直接結束程式，走到這裡表示主程式先結束了（例如視窗被關掉），後面的檢查沒有做
        Ok(false, "主程式在測試做完前就結束了");
    }

    /// <summary>重建並取得分頁右鍵選單的項目（不顯示選單）。</summary>
    public static List<MenuItem> TabMenu(MainWindow w, object tab)
    {
        Inv(w, "FillTabMenu", tab);
        return ((FrameworkElement)Fld(tab, "Header")!).ContextMenu!.Items.OfType<MenuItem>().ToList();
    }

    /// <summary>按分頁右鍵選單裡的一項（中文名稱）。</summary>
    public static void PickTab(MainWindow w, object tab, string zh) =>
        TabMenu(w, tab).Single(m => (string)m.Header == Tr(zh)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    /// <summary>分頁選單的「分割窗格」：右邊開哪一台（null = 這一台）。</summary>
    public static void PickSplit(MainWindow w, object tab, string? server = null)
    {
        var items = TabMenu(w, tab).Single(m => (string)m.Header == Tr("分割窗格")).Items.OfType<MenuItem>().ToList();
        (server == null ? items[0] : items.Single(m => m.IsEnabled && (string)m.Header == server)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    public static List<object> Tabs(MainWindow w) => ((IEnumerable)Fld(w, "_tabs")!).Cast<object>().ToList();
    public static List<ServerProfile> Servers(MainWindow w) => (List<ServerProfile>)Fld(w, "_servers")!;
}

/// <summary>
/// 在背景回答接下來跳出的訊息視窗（MessageBox）：依序按指定的按鈕，並記下視窗裡的文字。
/// 多出來、沒預期到的視窗會被關掉並算成失敗，測試才不會卡住。
/// </summary>
sealed class DialogBot
{
    [DllImport("user32.dll")] static extern IntPtr GetLastActivePopup(IntPtr h);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc proc, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int max);
    delegate bool EnumProc(IntPtr h, IntPtr l);

    readonly Queue<int> _answers;
    readonly IntPtr _owner;
    readonly string _shot;
    readonly Task _task;
    volatile bool _stop;
    public readonly List<string> Texts = [];
    public int Unexpected;

    public DialogBot(Window owner, string shotName, params int[] answers)
    {
        _owner = new WindowInteropHelper(owner).Handle;
        _shot = shotName;
        _answers = new Queue<int>(answers);
        _task = Task.Run(Loop);
    }

    static string Class(IntPtr h) { var s = new StringBuilder(64); GetClassName(h, s, 64); return s.ToString(); }

    void Loop()
    {
        while (!_stop)
        {
            // 程式自己的確認視窗（按鈕寫出動作的那種）：IdYes 按主要動作、IdNo 按另一個動作、其他按取消
            var app = Application.Current;
            var confirm = app?.Dispatcher.Invoke(() => app.Windows.OfType<OmniHost.ConfirmDialog>().FirstOrDefault(w => w.IsVisible));
            if (confirm != null)
            {
                Thread.Sleep(250);
                int n = 0;
                app!.Dispatcher.Invoke(() =>
                {
                    lock (Texts) { Texts.Add(confirm.Title + "\n" + confirm.FullText.Replace("\r", "")); n = Texts.Count; }
                    T.Shot(confirm, $"{_shot}-{n}");
                });
                int? reply;
                lock (_answers) reply = _answers.Count > 0 ? _answers.Dequeue() : null;
                if (reply == null) Interlocked.Increment(ref Unexpected);
                var result = reply switch { T.IdYes => MessageBoxResult.Yes, T.IdNo => MessageBoxResult.No, _ => MessageBoxResult.Cancel };
                app.Dispatcher.Invoke(() => confirm.Answer(result));
                for (int i = 0; i < 40 && app.Dispatcher.Invoke(() => confirm.IsVisible); i++) Thread.Sleep(50);
                continue;
            }
            var popup = GetLastActivePopup(_owner);
            if (popup == _owner || !IsWindowVisible(popup) || Class(popup) != "#32770") { Thread.Sleep(50); continue; }
            Thread.Sleep(250); // 等畫完再讀文字與截圖
            var text = new StringBuilder();
            EnumChildWindows(popup, (child, _) =>
            {
                if (Class(child) != "Static") return true;
                var s = new StringBuilder(8192);
                GetWindowText(child, s, s.Capacity);
                if (s.Length > 0) text.Append(s).Append('\n');
                return true;
            }, IntPtr.Zero);
            int index;
            lock (Texts) { Texts.Add(text.ToString().Replace("\r", "")); index = Texts.Count; }
            T.Shot(popup, $"{_shot}-{index}");
            int? answer;
            lock (_answers) answer = _answers.Count > 0 ? _answers.Dequeue() : null;
            if (answer == null) Interlocked.Increment(ref Unexpected);
            // 只有「確定」的訊息視窗，那顆按鈕的代號其實是 IDCANCEL，所以兩個都試
            int[] tries = answer switch { null => [T.IdCancel, T.IdNo, T.IdOk], T.IdOk => [T.IdOk, T.IdCancel], { } id => [id] };
            foreach (int id in tries)
            {
                PostMessage(popup, 0x0111 /* WM_COMMAND */, id, IntPtr.Zero);
                for (int i = 0; i < 10 && IsWindow(popup); i++) Thread.Sleep(50);
                if (!IsWindow(popup)) break;
            }
            for (int i = 0; i < 40 && IsWindow(popup); i++) Thread.Sleep(50);
        }
    }

    /// <summary>等預期的視窗都回答完（最多幾秒），停止監看；回傳各視窗的文字。</summary>
    public async Task<List<string>> Done(int seconds = 4)
    {
        await T.Until(() => { lock (_answers) return _answers.Count == 0; }, seconds);
        await Task.Delay(300); // 多等一下，抓多跳出來的視窗
        _stop = true;
        await _task;
        if (Unexpected > 0) T.Ok(false, $"跳出 {Unexpected} 個沒預期的視窗：{T.OneLine(Texts[^1])}");
        return Texts;
    }
}
