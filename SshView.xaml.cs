using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace OmniHost;

/// <summary>
/// 一個 SSH 終端機分頁：WebView2 顯示 xterm.js（隨程式附帶，離線可用），SSH.NET 開互動式 shell，
/// 必要時經由 SSH tunnel。複製貼上由主程式存取 Windows 剪貼簿。
/// </summary>
public partial class SshView : UserControl, ISessionView
{
    public ServerProfile Profile { get; }
    public TunnelProfile? Tunnel { get; }
    public SessionState State { get; private set; } = SessionState.Connecting;
    public string Detail { get; private set; } = "";
    public string ShortDetail { get; private set; } = "";

    public event Action? Changed;
    public event Action? LoggedIn;
    public event Action? CloseRequested;
    public event Action? ReconnectRequested;

    /// <summary>驗證 SSH 主機金鑰（known_hosts 鍵、顯示名稱、SHA-256 指紋）。</summary>
    public Func<string, string, string, bool>? VerifyHostKey { get; init; }
    /// <summary>金鑰檔需要密語時詢問；回傳 null 代表取消。</summary>
    public Func<string?>? AskPassphrase { get; init; }

    SshClient? _ssh;
    RemoteCommands? _remote; // 另外執行指令用：主機狀態、AI、tmux
    Stream? _shell;
    readonly CancellationTokenSource _stop = new();
    TunnelLease? _lease;
    bool _closing;
    TaskCompletionSource<string?>? _ended;              // 結果：null = 正常結束，否則為錯誤說明
    TaskCompletionSource<(int cols, int rows)>? _ready; // 終端機頁面載入完成
    /// <summary>終端機頁面已經量好大小；在這之前切到別的分頁，會停在「連線中」。</summary>
    public bool PageReady => _ready?.Task.IsCompleted == true;
    int _cols = 80, _rows = 24;

    // 遠端輸出先累積，再一次送進頁面，避免大量輸出時訊息過多
    readonly StringBuilder _pending = new();
    readonly Decoder _utf8 = new UTF8Encoding(false).GetDecoder();
    bool _flushScheduled;
    volatile bool _pageGone; // WebView2 停掉了
    int _drawing; // 已經送進頁面、還沒畫完的字數
    // 輸出比畫面快時（例如 cat 到很大的檔案）一段一段送，不然全部堆在頁面裡，記憶體會漲到好幾 GB
    const int MaxPiece = 256 * 1024, MaxDrawing = 1024 * 1024, MaxPending = 1024 * 1024, MaxUnread = 32 * 1024 * 1024;

    // 所有 SSH 分頁共用一個 WebView2 環境，資料放在設定資料夾
    static Task<CoreWebView2Environment>? _environment;

    public SshView(ServerProfile profile, TunnelProfile? tunnel)
    {
        InitializeComponent();
        Profile = profile;
        Tunnel = tunnel;
        ShortDetail = tunnel == null ? L.T("連線中…") : L.F($"經由 {tunnel.DisplayName} 連線中…");
        PaintFrame();
        Loaded += (_, _) => WatchWindow();
        Unloaded += (_, _) => WatchWindow();
    }

    // ── 視窗縮到通知區或最小化時，讓 WebView2 少用記憶體 ──────────

    Window? _window; // 目前所在的視窗：主視窗，或移出去的獨立視窗

    void WatchWindow()
    {
        var window = Window.GetWindow(this);
        if (window == _window) return;
        if (_window != null) { _window.StateChanged -= Window_StateChanged; _window.IsVisibleChanged -= Window_VisibleChanged; }
        _window = window;
        if (_window != null) { _window.StateChanged += Window_StateChanged; _window.IsVisibleChanged += Window_VisibleChanged; }
        UpdateMemoryUse();
    }

    void Window_StateChanged(object? sender, EventArgs e) => UpdateMemoryUse();
    void Window_VisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateMemoryUse();

    /// <summary>看不到視窗時請 WebView2 把用不到的記憶體還給系統；頁面照常執行，連線與輸出不受影響。</summary>
    void UpdateMemoryUse()
    {
        if (_closing || _window == null) return;
        bool hidden = !_window.IsVisible || _window.WindowState == WindowState.Minimized;
        try
        {
            if (Web.CoreWebView2 is { } core)
                core.MemoryUsageTargetLevel = hidden ? CoreWebView2MemoryUsageTargetLevel.Low : CoreWebView2MemoryUsageTargetLevel.Normal;
        }
        catch (Exception) { } // 舊版 WebView2 沒有這個設定：不影響使用
    }

    public async Task RunAsync(string? password, TunnelManager tunnels)
    {
        string? error = null;
        _ended = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            (_cols, _rows) = await InitTerminalAsync();
            if (_closing) return;

            if (Profile.UsesJumpShell) await OpenOnJumpAsync(password, tunnels);
            else await OpenDirectAsync(password, tunnels);
            if (_closing || _shell == null) return;

            // 直接讀取輸出，不用 DataReceived 事件：事件要等 shell 開好才能掛上，伺服器太快時會漏掉最前面的登入訊息
            var (shell, ended, remote) = (_shell, _ended, _remote!);
            _ = Task.Factory.StartNew(() =>
            {
                var buffer = new byte[65536];
                while (shell.Read(buffer, 0, buffer.Length) is > 0 and int n) { OnOutput(buffer[..n]); WaitForRoom(); }
                // 使用者 exit 時 shell 關閉但 SSH 連線還在；連線本身斷了才算意外中斷（會自動重連）
                ended.TrySetResult(remote.IsConnected && shell is not JumpSsh { ExitCode: null or 255 } ? null : L.T("與伺服器的連線中斷了"));
            }, TaskCreationOptions.LongRunning);

            State = SessionState.Connected;
            _lastInput = DateTime.Now;
            LoggedIn?.Invoke();
            if (Profile.AutoLog) Toast(LogPath != null ? L.T("開始記錄終端機輸出：") + LogPath : L.T("無法建立記錄檔（文件資料夾無法寫入）"));
            if (_ssh != null) _ = StartForwardsAsync(_ssh);
            _ = HostStatusLoopAsync(remote);
            if (TailPath != null) Send(TailCommand(TailPath) + "\r");
            else if (Profile.KeepSession) await EnterSessionAsync(remote);
            else if (Profile.StartupCommand.Length > 0) Send(Profile.StartupCommand + "\r"); // 登入後自動執行
            UpdateDetail();
            FocusScreen();
            error = await _ended.Task;
        }
        catch (Exception ex)
        {
            error = ex is OperationCanceledException ? null : OverlayLook.Friendly(ex);
            LogonFailed = ex is LoginFailedException;
            if (error != null && State == SessionState.Connecting && ex is not (LoginFailedException or HostKeyRejectedException) && _lease is { } lease)
            {
                error = await lease.ExplainAsync(error);
                if (lease.Prohibited && !Profile.UsesKeyFile) error += "\n\n" + L.T("也可以不用轉接：編輯這台伺服器，在「網路」勾選「從跳板主機執行 ssh 登入」。");
            }
        }
        finally
        {
            Cleanup();
            if (!_closing)
            {
                var before = State;
                State = SessionState.Ended;
                EndedWithError = error != null;
                string reason = before == SessionState.Connected ? EndReason.Explain(Tail(), DateTime.Now - _lastInput, error != null) : "";
                EndError = reason.Length > 0 ? (error == null ? "" : error.TrimEnd('。') + "。") + reason : error;
                _endText = (error ?? Profile.Address) + (reason.Length > 0 ? "\n\n" + reason : "");
                ShowOverlay(error == null ? L.T("連線已結束") : L.T("連線中斷"), _endText);
                Changed?.Invoke();
            }
        }
    }

    /// <summary>登入跳板主機後，在上面執行 ssh 登入這一台（跳板主機不允許轉接時用）。</summary>
    async Task OpenOnJumpAsync(string? password, TunnelManager tunnels)
    {
        var tunnel = Tunnel ?? throw new IOException(L.T("找不到設定的跳板主機，請編輯伺服器重新選擇"));
        var lease = _lease = await tunnels.ShellAsync(tunnel, _stop.Token);
        if (_closing) return;
        Task<JumpSsh> Open(string? command, CancellationToken ct) => JumpSsh.OpenAsync(lease, tunnel, Profile, password, VerifyHostKey, command, _cols, _rows, ct);
        var shell = await Open(null, _stop.Token);
        if (_closing) { shell.Dispose(); return; }
        if (Profile.AutoLog) StartLog();
        _shell = shell;
        shell.Resize(_cols, _rows); // 登入時可能改過視窗大小
        _remote = new JumpCommands(lease.Ssh, async (command, ct) =>
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
            return await Open(command, either.Token);
        });
    }

    async Task OpenDirectAsync(string? password, TunnelManager tunnels)
    {
        string host = Profile.Host;
        int port = Profile.Port;
        if (Tunnel != null)
        {
            _lease = await tunnels.ForwardAsync(Tunnel, host, port, CancellationToken.None);
            (host, port) = ("127.0.0.1", _lease.LocalPort);
        }
        if (_closing) return;

        (_host, _port, _password) = (host, port, password); // 拖曳上傳檔案時另開 SFTP 連線用
        var ssh = new SshClient(SshLogin.Info(Profile, host, port, password, AskPassphrase))
        {
            KeepAliveInterval = TimeSpan.FromSeconds(30),
        };
        _ssh = ssh;
        await SshLogin.ConnectAsync(ssh, Profile, Tunnel, VerifyHostKey);
        if (_closing) return;

        if (Profile.AutoLog) StartLog(); // 開 shell 之前就開始，登入訊息也記得到
        var shell = ssh.CreateShellStream("xterm-256color", (uint)_cols, (uint)_rows, 0, 0, 65536);
        shell.ErrorOccurred += (_, e) => _ended?.TrySetResult(e.Exception.Message);
        // 來不及讀的太多時先不收，讓主機那邊的程式等一下（和一般的 ssh 相同），記憶體才不會一直漲
        shell.DataReceived += (_, _) => { while (shell.Length > MaxUnread && !_stop.Token.WaitHandle.WaitOne(20)) { } };
        (_shell, _remote) = (shell, new DirectCommands(ssh));
    }

    /// <summary>這個分頁用來即時查看的檔案（從檔案分頁打開）：登入後直接顯示它，不執行登入後的指令，也不進 tmux。</summary>
    public string? TailPath { get; init; }

    /// <summary>先列出最後 200 行，再持續顯示新增的內容；-F：檔案輪替後接著看新的那個。</summary>
    internal static string TailCommand(string path) => $"tail -n 200 -F -- '{path.Replace("'", "'\\''")}'";

    // ── 斷線後接回原本的工作（tmux） ─────────────

    /// <summary>這個分頁在遠端的 tmux 工作名稱；同一台開好幾個分頁時各用各的（主視窗指定）。</summary>
    public string SessionName { get; init; } = "omnihost";
    /// <summary>終端機在 tmux 裡：關閉分頁或斷線後，程式會留在主機上繼續執行。</summary>
    public bool SessionKept { get; private set; }

    /// <summary>另開通道看主機有沒有 tmux、工作是不是還在，再進入。沒有 tmux 就照一般的方式用。</summary>
    async Task EnterSessionAsync(RemoteCommands remote)
    {
        string state = "";
        try
        {
            state = await Task.Run(() => remote.Run(TmuxCheck(SessionName), 8).Output.Trim());
        }
        catch (Exception ex) when (ex is SshException or IOException or ObjectDisposedException or InvalidOperationException or TimeoutException) { }
        if (_closing || _remote != remote) return;
        SessionKept = state is "old" or "new";
        if (SessionKept) Send(TmuxEnter(SessionName, state == "old", Profile.StartupCommand) + "\r");
        else if (Profile.StartupCommand.Length > 0) Send(Profile.StartupCommand + "\r");
        if (state == "old") Toast(L.T("已接回上次的工作"));
        else if (!SessionKept) Toast(L.T("這台主機沒有 tmux，斷線後無法接回原本的工作"));
    }

    internal static string TmuxCheck(string name) =>
        $"sh -c 'PATH=\"$PATH:/usr/local/bin:/opt/homebrew/bin\"; if command -v tmux >/dev/null 2>&1; then if tmux has-session -t \"={name}\" 2>/dev/null; then echo old; else echo new; fi; else echo none; fi'";

    /// <summary>進入 tmux 的指令。登入後執行的指令只在新建工作時執行，接回時不再跑一次。</summary>
    internal static string TmuxEnter(string name, bool exists, string startup)
    {
        if (exists) return $"tmux attach-session -d -t '={name}'"; // 引號：zsh 會把 =名稱 當成找指令
        string enter = $"tmux new-session -s {name}";
        if (startup.Length == 0) return enter;
        if (startup.EndsWith(';')) startup += " "; // 結尾的分號會被 tmux 當成指令分隔
        return $"{enter} \\; send-keys -l '{startup.Replace("'", "'\\''")}' \\; send-keys Enter";
    }

    internal static string TmuxPath(string name) =>
        $"sh -c 'PATH=\"$PATH:/usr/local/bin:/opt/homebrew/bin\"; tmux display-message -p -t \"={name}:\" \"#{{pane_current_path}}\"'";

    /// <summary>終端機目前的資料夾；在 tmux 裡要問 tmux，外層 shell 的資料夾不會跟著變。</summary>
    string CurrentDirectory(RemoteCommands remote)
    {
        if (SessionKept)
        {
            try
            {
                if (remote.Run(TmuxPath(SessionName), 8).Output.Trim() is ['/', ..] path) return path;
            }
            catch (Exception ex) when (ex is SshException or InvalidOperationException or IOException or TimeoutException) { }
        }
        return ShellDirectory(remote);
    }

    /// <summary>
    /// 關掉 WebView2 的「打字時隱藏滑鼠游標」：新版藏起來後可能不再顯示，整個程式（包括設定視窗）都看不到游標
    /// （WebView2Feedback #5708）。也關掉「頁面藏起來後放慢計時器」（每秒一次，5 分鐘後每分鐘一次）：背景分頁的輸出會來不及畫，主機上的程式也跟著等。
    /// 同一個資料夾不能同時用不同的參數，舊版 OmniHost 可能還開著，所以換一個資料夾。
    /// </summary>
    static Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        _ = Task.Run(() => // 舊版用的資料夾只有快取；還在使用中刪不掉就下次再刪
        {
            foreach (string old in new[] { "WebView2", "Terminal" })
                try { if (Directory.Exists(AppPaths.File(old))) Directory.Delete(AppPaths.File(old), true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        });
        return CoreWebView2Environment.CreateAsync(null, AppPaths.File("Terminal2"), new() { AdditionalBrowserArguments = "--disable-background-timer-throttling --disable-features=HideCursorWhileTyping,IntensiveWakeUpThrottling" });
    }

    const string TerminalPage = "https://omnihost.terminal/terminal.html";

    /// <summary>建立 WebView2、載入終端機頁面，等頁面回報欄列數。</summary>
    async Task<(int, int)> InitTerminalAsync()
    {
        _ready = new TaskCompletionSource<(int, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _environment ??= CreateEnvironmentAsync();
        await Web.EnsureCoreWebView2Async(await _environment);
        var core = Web.CoreWebView2;
        UpdateMemoryUse(); // 在通知區自動重新連線時，視窗一開始就是藏著的
        core.Settings.AreDefaultContextMenusEnabled = false;   // 右鍵交給終端機（複製／貼上）
        core.Settings.AreBrowserAcceleratorKeysEnabled = false; // Ctrl+F、F5 等送進終端機
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.SetVirtualHostNameToFolderMapping("omnihost.terminal",
            Path.Combine(AppContext.BaseDirectory, "Assets", "terminal"), CoreWebView2HostResourceAccessKind.Deny);
        core.WebMessageReceived += OnWebMessage;
        core.ProcessFailed += OnProcessFailed;
        core.NewWindowRequested += (_, e) => e.Handled = true; // 頁面不開新視窗，網址一律由 OpenUrl 處理
        await core.AddScriptToExecuteOnDocumentCreatedAsync("window.L10N = " + L.Json); // 終端機網頁的文字也跟著介面語言
        _statusReserved = ShowsStatus;
        if (_statusReserved) await core.AddScriptToExecuteOnDocumentCreatedAsync("window.HOST_STATUS = true"); // 頁面先留狀態列的位置
        if (FollowsApp) await core.AddScriptToExecuteOnDocumentCreatedAsync("window.COLORS = " + JsonSerializer.Serialize(Appearance.TerminalColors)); // 一開始就是這個顏色，不會先閃一下黑底
        core.NavigationStarting += (_, e) => e.Cancel = e.Uri != TerminalPage; // 只顯示自己的頁面
        core.Navigate(TerminalPage);
        return await _ready.Task;
    }

    /// <summary>畫終端機的 WebView2 自己停掉了：結束這個連線並說明，登入過的會自動重新連線，不留下空白又不能打字的分頁。</summary>
    void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        if (e.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)) return;
        if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited) _environment = null; // 下一個終端機重新啟動 WebView2
        _pageGone = true;
        string why = L.T("顯示終端機的 WebView2 意外停止了");
        _ready?.TrySetException(new IOException(why));
        _ended?.TrySetResult(why);
    }

    void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (e.Source != TerminalPage) return;
        using var doc = JsonDocument.Parse(e.WebMessageAsJson);
        var m = doc.RootElement;
        switch (m.GetProperty("type").GetString())
        {
            case "ready":
                ApplyAppearance();
                _ready?.TrySetResult((m.GetProperty("cols").GetInt32(), m.GetProperty("rows").GetInt32()));
                break;
            case "input":
                string? typed = m.GetProperty("data").GetString();
                if (m.TryGetProperty("line", out var line)) _enteredLine = line.GetString() ?? "";
                Send(typed);
                if (!string.IsNullOrEmpty(typed)) Typed?.Invoke(typed);
                break;
            case "resize":
                _cols = m.GetProperty("cols").GetInt32();
                _rows = m.GetProperty("rows").GetInt32();
                try { if (_shell is JumpSsh jump) jump.Resize(_cols, _rows); else (_shell as ShellStream)?.ChangeWindowSize((uint)_cols, (uint)_rows, 0, 0); } catch (Exception) { }
                UpdateDetail();
                break;
            case "drawn":
                _drawing -= m.GetProperty("size").GetInt32();
                FlushOutput();
                break;
            case "cursor":
                CheckFinished(m.GetProperty("line").GetString() ?? "");
                break;
            case "copy":
                try { Clipboard.SetText(m.GetProperty("data").GetString() ?? ""); } catch (ExternalException) { }
                break;
            case "paste":
                Dispatcher.BeginInvoke(Paste); // 可能要跳出確認視窗，不在 WebView2 的事件裡直接顯示
                break;
            case "fontSize":
                Profile.TerminalFontSize = m.GetProperty("size").GetInt32() is var size && size == Appearance.TerminalSize ? 0 : size; // 和設定的字級相同：跟著設定
                ProfileChanged?.Invoke();
                break;
            case "context":
                string text = m.GetProperty("data").GetString() ?? "";
                bool shift = m.GetProperty("shift").GetBoolean();
                var at = new Point(m.GetProperty("x").GetDouble(), m.GetProperty("y").GetDouble());
                Dispatcher.BeginInvoke(() => RightClick(text, shift, at)); // 可能要跳出確認視窗，不在 WebView2 的事件裡直接顯示
                break;
            case "press":
                if (_menu != null) _menu.IsOpen = false;
                break;
            case "ai":
                string selected = m.GetProperty("data").GetString() ?? "";
                Dispatcher.BeginInvoke(() => ShowAi(selected)); // 可能要開設定視窗，不在 WebView2 的事件裡直接顯示
                break;
            case "selected":
                if (AiHost.Visibility == Visibility.Visible) _ai?.Attach(m.GetProperty("data").GetString() ?? "");
                break;
            case "openUrl":
                OpenUrl(m.GetProperty("url").GetString());
                break;
            case "statusDetail":
                _ = StatusDetailAsync(m.GetProperty("kind").GetString());
                break;
            case "drop":
                var paths = e.AdditionalObjects?.OfType<CoreWebView2File>().Select(f => f.Path).ToList() ?? [];
                _ = UploadAsync(paths);
                break;
        }
    }

    // ── 右鍵 ─────────────

    /// <summary>按右鍵跳出選單；關閉時有選取就複製、沒有就貼上。按住 Shift 再按右鍵是另一種。</summary>
    public static bool RightClickMenu { get; set; } = true;
    /// <summary>右鍵選單的內容由主視窗提供；參數是選取的文字。</summary>
    public Func<string, ContextMenu>? BuildMenu { get; set; }
    ContextMenu? _menu;

    internal static bool OpensMenu(bool shift) => RightClickMenu != shift;

    void RightClick(string selected, bool shift, Point at)
    {
        if (_closing) return;
        if (!OpensMenu(shift) || BuildMenu == null)
        {
            if (selected.Length > 0) CopySelection(selected); else Paste();
            return;
        }
        var menu = _menu = BuildMenu(selected);
        (menu.PlacementTarget, menu.Placement, menu.HorizontalOffset, menu.VerticalOffset) = (Web, System.Windows.Controls.Primitives.PlacementMode.RelativePoint, at.X, at.Y);
        menu.Closed += (_, _) =>
        {
            if (_menu != menu || _closing) return;
            _menu = null;
            FocusScreen();
        };
        menu.IsOpen = true;
    }

    public void CopySelection(string selected)
    {
        try { Clipboard.SetText(selected); } catch (ExternalException) { }
        PostType("clearSelection");
    }

    public void PasteClipboard() => Paste();
    /// <summary>把選取的文字放到輸入列，不會按 Enter。</summary>
    public void PutInInput(string text) { PasteText(text.Trim()); FocusScreen(); }
    public void SelectAll() => PostType("selectAll");
    /// <summary>清掉畫面和往上捲的內容，留下目前這一行；遠端的程式不受影響。</summary>
    public void ClearScreen() => PostType("clear");
    /// <summary>問 AI 選取的文字（同 Ctrl+Shift+A）。</summary>
    public void AskAi(string selected) => ShowAi(selected);

    void PostType(string type) => Web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new { type }));

    /// <summary>打開終端機的搜尋框（同 Ctrl+Shift+F）；有給文字就直接找。</summary>
    public void OpenSearch(string? text = null)
    {
        FocusScreen();
        Web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "search", text }));
    }

    // ── AI 助理 ─────────────

    AiPanel? _ai;

    /// <summary>標題列的 AI 鈕：請頁面回報目前選取的文字，再打開面板（同 Ctrl+Shift+A）。</summary>
    public void ToggleAi() => Web.CoreWebView2?.PostWebMessageAsJson("{\"type\":\"ai\"}");

    /// <summary>打開 AI 面板（已經開著就不動）。</summary>
    public void OpenAi() { if (AiHost.Visibility != Visibility.Visible) ToggleAi(); }

    /// <summary>打開 AI 面板並附上選取的文字；已經開著又沒有選取時就收起來。還沒開啟 AI 時先開設定視窗。</summary>
    void ShowAi(string selected)
    {
        if (_closing) return;
        if (!AiSettings.Current.Enabled)
        {
            AiSettingsDialog.Open(Window.GetWindow(this));
            if (!AiSettings.Current.Enabled) { FocusScreen(); return; }
        }
        bool open = AiHost.Visibility == Visibility.Visible;
        if (open && selected.Trim().Length == 0) { HideAi(); return; }
        if (_ai == null)
        {
            _ai = new AiPanel(RemoteSystemAsync()) { HostName = Profile.DisplayName };
            _ai.SetTerminalColor(TerminalColor);
            _ai.Fit(ActualWidth);
            SizeChanged += (_, _) => _ai.Fit(ActualWidth);
            _ai.CloseRequested += HideAi;
            _ai.FindFiles = text => _remote is { IsConnected: true } remote ? AiFiles.FindAsync(remote, CurrentDirectory, text) : Task.FromResult(new List<RemoteFile>());
            _ai.ReadFile = file => _remote is { IsConnected: true } remote ? AiFiles.ReadAsync(remote, file) : throw new AiException(L.T("連線已經中斷"));
            _ai.RunQuery = (query, ct) => _remote is { IsConnected: true } remote ? AiQuery.RunAsync(remote, CurrentDirectory, query, ct) : throw new AiException(L.T("連線已經中斷"));
            _ai.InsertRequested += command =>
            {
                if (State != SessionState.Connected || command.Length == 0) return;
                PasteText(command); // 多行時一樣先確認
                FocusScreen();
            };
            AiHost.Content = _ai;
        }
        AiHost.Visibility = Visibility.Visible;
        if (selected.Trim().Length > 0) _ai.Attach(selected);
        _ai.FocusInput();
    }

    /// <summary>用另一個通道查遠端的作業系統版本（不會出現在終端機裡）；查不到回傳空字串。</summary>
    async Task<string> RemoteSystemAsync()
    {
        if (_remote is not { IsConnected: true } remote) return "";
        foreach (string text in new[] { AiClient.SystemCommand, AiClient.WindowsCommand })
        {
            try
            {
                string found = AiClient.ParseSystem(await Task.Run(() => remote.Run(text, 8).Output));
                if (found.Length > 0) return found;
            }
            catch (Exception ex) when (ex is SshException or IOException or ObjectDisposedException or InvalidOperationException or TimeoutException) { }
        }
        return "";
    }

    void HideAi()
    {
        AiHost.Visibility = Visibility.Collapsed;
        FocusScreen();
    }

    void Paste()
    {
        string? text = null;
        try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); } catch (ExternalException) { }
        PasteText(text);
    }

    /// <summary>
    /// 把文字貼進終端機。文字裡有換行時，每一行貼上後都會立刻被遠端執行，
    /// 所以先列出內容請使用者確認（剪貼簿可能被網頁或其他程式換成別的內容）。
    /// </summary>
    void PasteText(string? text)
    {
        text = text?.Replace("\r\n", "\r").Replace('\n', '\r'); // 終端機的換行是 CR
        // 看不見的控制字元不送：Ctrl+O 之類的在 shell 裡等於按 Enter，會跳過下面的確認
        if (text != null) text = string.Concat(text.Where(c => c is '\r' or '\t' || !char.IsControl(c)));
        if (string.IsNullOrEmpty(text)) return;
        if (text.Contains('\r'))
        {
            int others = OtherTargets?.Invoke() ?? 0;
            bool ok = ConfirmDialog.Ask(Window.GetWindow(this), L.T("貼上多行文字"),
                PasteWarning(text) + (others > 0 ? "\n\n" + L.F($"同步輸入開啟中：也會送到其他 {others} 個 SSH 分頁。") : ""),
                L.T("貼上")) == MessageBoxResult.Yes;
            FocusScreen();
            if (!ok) return;
        }
        Send(text);
        Typed?.Invoke(text);
    }

    /// <summary>貼上確認視窗的文字：行數與前幾行內容（太長的行會截斷）。</summary>
    internal static string PasteWarning(string text)
    {
        var lines = text.TrimEnd('\r').Split('\r');
        const int maxLines = 8, maxChars = 100;
        var shown = lines.Take(maxLines).Select(l => ImportReview.Visible(l.Length > maxChars ? l[..maxChars] + "…" : l));
        return L.F($"要貼上的文字含有換行（共 {lines.Length} 行），\n貼上後會立刻在遠端執行：") + "\n\n" + string.Join("\n", shown) +
               (lines.Length > maxLines ? "\n…" : "");
    }

    /// <summary>終端機裡 Ctrl＋點一下的網址：只開 http／https，交給預設瀏覽器（遠端輸出不能叫本機執行其他東西）。</summary>
    static void OpenUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    /// <summary>
    /// 是否在終端機底部顯示主機狀態（設定選單的開關，所有 SSH 分頁共用）。
    /// 預設關閉：開啟後每台 SSH 主機都會被定時另外執行查詢指令，有登入通知、稽核或兩步驟驗證的主機不適合。
    /// </summary>
    public static bool HostStatusEnabled { get; set; }
    /// <summary>這台要不要顯示：伺服器自己有設定就照它的，沒有就跟著上面的開關。</summary>
    bool ShowsStatus => Profile.HostStatusBar ?? HostStatusEnabled;
    /// <summary>每次重新執行指令時，多久查一次主機狀態（持續回報的間隔寫在 HostStatus.Watch）。</summary>
    internal static TimeSpan HostStatusInterval = TimeSpan.FromSeconds(5);
    /// <summary>原本查得到的主機連續查不到時，隔多久再試一次。</summary>
    internal static TimeSpan HostStatusRetryInterval = TimeSpan.FromSeconds(30);
    /// <summary>查程式的 CPU 用量時，兩次取樣隔多久。</summary>
    internal static TimeSpan HostStatusSampleGap = TimeSpan.FromSeconds(1);
    /// <summary>載入終端機頁面時就先留了狀態列的位置（當時開關是開的），登入後終端機大小才不會再變一次。</summary>
    bool _statusReserved;

    /// <summary>
    /// 連線期間定時查主機狀態（見 HostStatus），送給頁面顯示在底部。
    /// 能持續回報的連線只執行一次指令（HostStatus.Watch）；經由跳板主機 ssh 的本來就共用一個登入，照舊每次問。
    /// 分頁沒顯示、視窗最小化或開關關掉時不查，也關掉回報。
    /// 連續兩次查不到（指令失敗、逾時、回應看不懂）就收起狀態列：從來沒查到過的主機當成不支援，不再查；
    /// 原本查得到的隔久一點再試。開關關掉再打開會重新開始。
    /// </summary>
    async Task HostStatusLoopAsync(RemoteCommands remote)
    {
        HostStatus? previous = null;
        bool shown = _statusReserved, worked = false, gaveUp = false;
        int failures = 0;
        var second = TimeSpan.FromSeconds(1);
        RemoteFeed? feed = null;
        void Stop() { feed?.Dispose(); feed = null; }
        while (!_closing && _remote == remote && remote.IsConnected)
        {
            if (!ShowsStatus)
            {
                Stop();
                if (shown) { PostStatus(null); shown = false; }
                (previous, gaveUp, failures) = (null, false, 0);
                await Task.Delay(500);
                continue;
            }
            if (gaveUp || !IsVisible || Window.GetWindow(this)?.WindowState == WindowState.Minimized)
            {
                Stop();
                await Task.Delay(500);
                continue;
            }
            HostStatus? now = null;
            try
            {
                now = HostStatus.Parse(await Task.Run(() => (feed ??= remote.Feed(HostStatus.Watch)) is { } f ? f.Next(HostStatus.End, 13) : remote.Run(HostStatus.Command, 8).Output));
            }
            catch (Exception ex) when (ex is SshException or IOException or ObjectDisposedException or InvalidOperationException or TimeoutException) { }
            if (_closing) break;
            if (now == null)
            {
                Stop();
                if (++failures >= 2)
                {
                    if (shown) { PostStatus(null); shown = false; } // 不留著過期的數字
                    previous = null;
                    if (!worked) { gaveUp = true; continue; }
                }
                await Task.Delay(failures >= 2 ? HostStatusRetryInterval : worked || HostStatusInterval < second ? HostStatusInterval : second);
                continue;
            }
            (failures, worked) = (0, true);
            if (previous != null && ShowsStatus) { PostStatus(now.Items(previous)); shown = true; }
            // 第一次只隔一秒就再查，CPU 用量要兩次取樣才算得出來
            if (feed == null) await Task.Delay(previous == null && HostStatusInterval > second ? second : HostStatusInterval);
            previous = now;
        }
        Stop();
        if (shown && !_closing) PostStatus(null);
    }

    void PostStatus(List<HostStatus.Item>? items) =>
        Web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            type = "status",
            items = items?.Select(i => new
            {
                label = i.Label, value = i.Value, level = i.Level, right = i.Right,
                kind = i.Kind, title = i.Title, rows = StatusRows(i.Rows), note = i.Note, more = i.More,
            }),
        }));

    static IEnumerable<object> StatusRows(List<HostStatus.Row> rows) => rows.Select(r => new { label = r.Label, value = r.Value, level = r.Level, sub = r.Sub });

    string? _detailWanted; // 滑鼠停在狀態列的哪一項上，等著查（cpu、mem、disk）
    bool _detailBusy;

    /// <summary>
    /// 滑鼠停在狀態列的 CPU、記憶體或磁碟上時，另外查一次程式排行或其他磁碟，送回頁面接在細節下面。
    /// 一次只查一個；查的途中又停到別項，查完接著查最後那一項。查不到就送空的結果，頁面顯示「查不到」。
    /// </summary>
    async Task StatusDetailAsync(string? kind)
    {
        if (kind is not ("cpu" or "mem" or "disk")) return;
        _detailWanted = kind;
        if (_detailBusy) return;
        _detailBusy = true;
        try
        {
            while (_detailWanted is { } want && !_closing && ShowsStatus && _remote is { IsConnected: true } remote)
            {
                _detailWanted = null;
                List<HostStatus.Row>? rows = null;
                try
                {
                    string Run(string text) => remote.Run(text, 6).Output;
                    rows = await Task.Run(async () =>
                    {
                        if (want == "mem") return HostStatus.TopMem(Run(HostStatus.TopMemCommand));
                        if (want == "disk") return HostStatus.Disks(Run(HostStatus.DisksCommand));
                        string before = Run(HostStatus.TopCpuCommand);
                        await Task.Delay(HostStatusSampleGap);
                        return HostStatus.TopCpu(before, Run(HostStatus.TopCpuCommand));
                    });
                }
                catch (Exception ex) when (ex is SshException or IOException or ObjectDisposedException or InvalidOperationException or TimeoutException) { }
                if (_closing) return;
                Web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new
                {
                    type = "statusDetail", kind = want, rows = rows == null ? null : StatusRows(rows),
                    note = rows == null ? L.T("這台主機查不到") : rows.Count > 0 ? "" : want == "disk" ? L.T("沒有其他磁碟") : L.T("目前沒有明顯佔用的程式"),
                }));
            }
        }
        finally { _detailBusy = false; }
    }

    readonly List<string> _forwards = []; // 已開始的 Port 轉送（顯示用）

    /// <summary>
    /// 開始這台伺服器設定的 Port 轉送。本機轉送與 SOCKS 代理只聽這台電腦的 127.0.0.1，遠端轉送只聽遠端的 127.0.0.1。
    /// Port 被占用、伺服器不允許等失敗的列在提示裡。轉送跟著 SSH 連線，分頁關閉或斷線就停止。
    /// 查主機名稱、等伺服器答覆都可能要一會兒，所以在背景開始。
    /// </summary>
    async Task StartForwardsAsync(SshClient ssh)
    {
        _forwards.Clear();
        var failed = new List<string>();
        foreach (var f in ServerProfile.ParseForwards(Profile.Forwards) ?? [])
        {
            string label = f.Kind switch
            {
                ServerProfile.ForwardKind.Socks => L.F($"SOCKS 代理 localhost:{f.Port}"),
                ServerProfile.ForwardKind.Remote => L.F($"遠端的 localhost:{f.Port} → {f.Host}:{f.TargetPort}"),
                _ => $"localhost:{f.Port} → {f.Host}:{f.TargetPort}",
            };
            try
            {
                await Task.Run(() =>
                {
                    ForwardedPort port = f.Kind switch
                    {
                        ServerProfile.ForwardKind.Socks => new ForwardedPortDynamic("127.0.0.1", (uint)f.Port),
                        ServerProfile.ForwardKind.Remote => new ForwardedPortRemote("127.0.0.1", (uint)f.Port, LocalTarget(f.Host, f.TargetPort), (uint)f.TargetPort),
                        _ => new ForwardedPortLocal("127.0.0.1", (uint)f.Port, f.Host, (uint)f.TargetPort),
                    };
                    ssh.AddForwardedPort(port);
                    port.Start();
                });
                if (_closing || _ssh != ssh) return;
                _forwards.Add(label);
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or SshException or InvalidOperationException or IOException)
            {
                if (_closing || _ssh != ssh) return;
                failed.Add(ex is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.AddressAlreadyInUse }
                    ? L.F($"本機 Port {f.Port} 已被其他程式（或另一個分頁）使用")
                    : f.Kind == ServerProfile.ForwardKind.Remote && ex is SshException ? L.F($"{label}：伺服器拒絕（Port 已被使用，或伺服器不允許遠端轉送）")
                    : L.F($"{label}：{ex.Message}"));
            }
        }
        if (_forwards.Count == 0 && failed.Count == 0) return;
        UpdateDetail();
        Toast((_forwards.Count > 0 ? L.T("Port 轉送：") + string.Join(L.T("、"), _forwards) : "") +
              (failed.Count > 0 ? (_forwards.Count > 0 ? "\n" : "") + L.T("無法轉送：") + string.Join(L.T("、"), failed) : ""));
    }

    /// <summary>
    /// 遠端轉送的目的地是 localhost 時要選 IPv4 還是 IPv6：服務只聽 ::1 時（常見於網頁開發伺服器）用 ::1，其他用 127.0.0.1。
    /// </summary>
    static string LocalTarget(string host, int port)
    {
        if (!host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return host;
        var on = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(e => e.Port == port).Select(e => e.Address).ToList();
        bool v4 = on.Any(a => a.Equals(System.Net.IPAddress.Any) || a.Equals(System.Net.IPAddress.Loopback));
        return !v4 && on.Any(a => a.Equals(System.Net.IPAddress.IPv6Any) || a.Equals(System.Net.IPAddress.IPv6Loopback)) ? "::1" : "127.0.0.1";
    }

    string _host = "";
    string? _password;
    int _port;
    bool _uploading;

    /// <summary>字型大小在終端機裡調整後觸發，主程式存檔。</summary>
    public event Action? ProfileChanged;

    /// <summary>終端機底色（分頁標題等跟終端機同色的地方用）。</summary>
    public System.Windows.Media.Color TerminalColor => FollowsApp ? Appearance.TerminalBack :
        ServerProfile.TerminalThemes.FirstOrDefault(t => t.Key == Profile.TerminalTheme, ServerProfile.TerminalThemes[0]).Back;

    /// <summary>終端機配色選「跟隨程式」。</summary>
    public bool FollowsApp => Profile.TerminalTheme == ServerProfile.FollowApp;

    /// <summary>終端機以外的部分（連線中與結束畫面、網頁載入前的底色、AI 面板）跟終端機同色。</summary>
    void PaintFrame()
    {
        var back = TerminalColor;
        Web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(back.R, back.G, back.B);
        _ai?.SetTerminalColor(back);
        Root.Background = Overlay.Background = new System.Windows.Media.SolidColorBrush(FollowsApp ? back : System.Windows.Media.Color.FromRgb(0x0C, 0x0C, 0x0C));
        Overlay.Resources.Clear();
        if (!FollowsApp) return;
        foreach (var (key, from) in new[]
        {
            ("OverlayText", "TextFillColorPrimaryBrush"), ("OverlayBody", "TextFillColorSecondaryBrush"), ("OverlayGlyph", "TextFillColorSecondaryBrush"),
            ("OverlayButtonBack", "ControlFillColorDefaultBrush"), ("OverlayButtonBorder", "ControlStrokeColorSecondaryBrush"),
            ("OverlayButtonHover", "SubtleFillColorSecondaryBrush"), ("OverlayButtonPressed", "SubtleFillColorSecondaryBrush"),
            ("OverlayPrimaryText", "TextOnAccentFillColorPrimaryBrush"), ("OverlayPrimaryBack", "AccentFillColorDefaultBrush"),
            ("OverlayPrimaryHover", "AccentFillColorSecondaryBrush"), ("OverlayPrimaryPressed", "AccentFillColorTertiaryBrush"),
        }) Overlay.Resources[key] = Application.Current.FindResource(from);
    }

    /// <summary>把這台伺服器的字型、大小與配色套到終端機（連線時、編輯伺服器後）。</summary>
    public void ApplyAppearance()
    {
        Web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "appearance", fontSize = Profile.TerminalFontSize > 0 ? Profile.TerminalFontSize : Appearance.TerminalSize, defaultSize = Appearance.TerminalSize, theme = Profile.TerminalTheme, colors = FollowsApp ? Appearance.TerminalColors : null,
            font = Profile.TerminalFont.Length > 0 ? Profile.TerminalFont : Appearance.Current.CodeFont,
            highlight = Profile.TerminalHighlight, scrollback = Profile.TerminalScrollback }));
        PaintFrame();
    }

    void Toast(string text, bool sticky = false) =>
        Web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "toast", text, sticky }));

    /// <summary>
    /// 拖進終端機的檔案：另開一條 SFTP 連線（同樣的帳密與主機金鑰確認），上傳到 shell 目前的資料夾。
    /// 資料夾不支援（請用檔案分頁）。
    /// </summary>
    async Task UploadAsync(List<string> paths)
    {
        if (State == SessionState.Connected && Profile.UsesJumpShell) { Toast(NoFiles); return; }
        if (State != SessionState.Connected || _remote == null || _uploading) return;
        var files = paths.Where(File.Exists).ToList();
        if (files.Count == 0)
        {
            Toast(paths.Count > 0 ? L.T("不能拖曳資料夾，請改用「檔案」分頁上傳") : L.T("沒有可上傳的檔案"));
            return;
        }
        _uploading = true;
        try
        {
            string dir = await Task.Run(() => CurrentDirectory(_remote));
            using var sftp = new SftpClient(SshLogin.Info(Profile, _host, _port, _password, AskPassphrase));
            await SshLogin.ConnectAsync(sftp, Profile, Tunnel, VerifyHostKey);
            int done = 0;
            foreach (var file in files)
            {
                string name = Path.GetFileName(file);
                string target = dir.TrimEnd('/') + "/" + name;
                if (await Task.Run(() => sftp.Exists(target)) &&
                    ConfirmDialog.Ask(Window.GetWindow(this), L.T("上傳檔案"), L.F($"「{dir}」裡已經有「{name}」，要覆寫嗎？"),
                                      L.T("覆寫"), cancel: L.T("略過")) != MessageBoxResult.Yes) continue;
                long size = new FileInfo(file).Length;
                int shown = -1;
                await using var stream = File.OpenRead(file);
                await Task.Run(() => sftp.UploadFile(stream, target, true, uploaded =>
                {
                    int pct = size == 0 ? 100 : (int)(uploaded * 100 / (ulong)size);
                    if (pct == shown) return;
                    shown = pct;
                    Dispatcher.BeginInvoke(() => Toast(L.F($"上傳 {name}（{pct}%）{(files.Count > 1 ? $"　{done + 1}/{files.Count}" : "")}"), sticky: true));
                }));
                await SftpView.KeepTimeAsync(sftp, target, File.GetLastWriteTimeUtc(file));
                done++;
            }
            Toast(done == 0 ? L.T("沒有上傳任何檔案") : L.F($"已上傳 {done} 個檔案到 {dir}"));
        }
        catch (Exception ex)
        {
            Toast(L.T("上傳失敗：") + (ex is OperationCanceledException ? L.T("已取消") : OverlayLook.Friendly(ex)));
        }
        finally { _uploading = false; FocusScreen(); }
    }

    internal static string NoFiles => L.T("從跳板主機執行 ssh 登入的伺服器不能用檔案（SFTP）");

    /// <summary>
    /// shell 目前的資料夾：在同一條 SSH 連線開個指令，找同一個 sshd 底下的另一個子程序（就是這個分頁的 shell），
    /// 讀它的 /proc/&lt;pid&gt;/cwd。查不到（不是 Linux 等）就用家目錄。
    /// </summary>
    static string ShellDirectory(RemoteCommands remote)
    {
        try
        {
            string found = remote.Run("for c in $(pgrep -P $PPID 2>/dev/null); do [ \"$c\" != \"$$\" ] && readlink /proc/$c/cwd 2>/dev/null; done; echo; pwd", 8).Output;
            var lines = found.Split('\n', StringSplitOptions.TrimEntries);
            // 第一段是 shell 的資料夾（可能沒有），空行之後是家目錄
            int blank = Array.IndexOf(lines, "");
            string? cwd = blank > 0 ? lines[0] : null;
            string home = lines.Skip(blank + 1).FirstOrDefault(l => l.StartsWith('/')) ?? ".";
            return cwd is { Length: > 0 } && cwd.StartsWith('/') ? cwd : home;
        }
        catch (Exception ex) when (ex is SshException or InvalidOperationException or IOException or TimeoutException) { return "."; }
    }

    /// <summary>送出一行指令並執行（指令片段）。</summary>
    /// <summary>使用者在這個終端機打的字（含貼上），同步輸入時主程式轉送到其他分頁。</summary>
    public event Action<string>? Typed;

    /// <summary>同步輸入：其他分頁轉送過來的按鍵。</summary>
    public void SendInput(string data) => Send(data);

    /// <summary>在終端機右上角顯示提示（sticky = 不自動消失）。</summary>
    public void ShowNotice(string text, bool sticky) => Toast(text, sticky);

    /// <summary>同步輸入開著時一直顯示的提示（null = 收起來）。和一般訊息分開，才不會被蓋掉。</summary>
    public void ShowBroadcast(string? text) =>
        Web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "broadcast", text = text ?? "" }));

    /// <summary>同步輸入開著時，這個分頁打的字還會送到幾個其他分頁（主視窗提供）。</summary>
    public Func<int>? OtherTargets;

    public void SendCommand(string command)
    {
        Send(command + "\r");
        FocusScreen();
    }

    DateTime _lastInput = DateTime.Now; // 最後一次送出輸入的時間
    readonly StringBuilder _tail = new(); // 最後的一小段輸出，結束時用來看原因（和 _pending 共用鎖）

    string Tail() { lock (_pending) return LogText(_tail.ToString()); }

    void Send(string? text)
    {
        if (string.IsNullOrEmpty(text) || _shell == null) return;
        _lastInput = DateTime.Now;
        if (text.Contains('\r')) _runningSince ??= DateTime.Now;
        try { _shell.Write(Encoding.UTF8.GetBytes(text)); _shell.Flush(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SshException) { _ended?.TrySetResult(OverlayLook.Friendly(ex)); }
    }

    /// <summary>背景執行緒收到遠端輸出：解成文字累積起來，排程一次送進頁面。</summary>
    // ── 指令執行完的通知 ─────────────

    /// <summary>執行超過 10 秒的指令完成了（花了多久）。</summary>
    public event Action<TimeSpan>? CommandFinished;
    static readonly TimeSpan LongCommand = TimeSpan.FromSeconds(10);
    DateTime? _runningSince; // 按下 Enter 之後，還沒等到提示字元
    DateTime _lastOutput;
    string _enteredLine = ""; // 按 Enter 那時的整行（提示字元＋指令）
    System.Windows.Threading.DispatcherTimer? _quiet;

    /// <summary>輸出停下來一秒後，問頁面游標停在哪一行。</summary>
    void WatchCommand()
    {
        if (_runningSince == null) return;
        _lastOutput = DateTime.Now;
        if (_quiet == null)
        {
            _quiet = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _quiet.Tick += (_, _) => { _quiet.Stop(); if (State == SessionState.Connected && !_closing) Web.CoreWebView2?.PostWebMessageAsJson("""{"type":"cursor"}"""); };
        }
        _quiet.Stop();
        _quiet.Start();
    }

    void CheckFinished(string line)
    {
        if (_runningSince is not { } since || State != SessionState.Connected || !IsPrompt(line, _enteredLine)) return;
        _runningSince = null;
        if (_lastOutput - since >= LongCommand) CommandFinished?.Invoke(_lastOutput - since);
    }

    /// <summary>游標停在提示字元後面：和按 Enter 那時的開頭相同，或結尾是常見的提示符號（進度條的 50%、=====> 不算）。</summary>
    internal static bool IsPrompt(string line, string entered)
    {
        string text = line.TrimEnd();
        return text.Length is > 0 and < 300 && (text.Length > 1 && entered.Length > line.Length && entered.StartsWith(line, StringComparison.Ordinal) || PromptEnd().IsMatch(line));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(?:(?<!\d\s?)%|(?<![#=>-]{2})[$#>❯➜»λ])\s{0,2}$")]
    private static partial System.Text.RegularExpressions.Regex PromptEnd();

    void OnOutput(byte[] data)
    {
        lock (_pending)
        {
            var chars = new char[_utf8.GetCharCount(data, 0, data.Length)];
            _utf8.GetChars(data, 0, data.Length, chars, 0);
            _pending.Append(chars);
            _tail.Append(chars);
            if (_tail.Length > 4000) _tail.Remove(0, _tail.Length - 2000);
            if (_flushScheduled) return;
            _flushScheduled = true;
        }
        Dispatcher.BeginInvoke(FlushOutput);
    }

    /// <summary>還沒送進頁面的太多時先不讀；在讀取輸出的執行緒呼叫。</summary>
    void WaitForRoom()
    {
        lock (_pending)
            while (_pending.Length > MaxPending && !_closing && !_pageGone) Monitor.Wait(_pending, 500);
    }

    void FlushOutput()
    {
        if (_closing || _pageGone) return; // 排隊時分頁已經關閉，終端機也釋放了
        string text;
        bool more;
        lock (_pending)
        {
            int n = _drawing >= MaxDrawing ? 0 : Math.Min(_pending.Length, MaxPiece); // 頁面還在忙：等它回報畫好了再送
            if (n > 0 && n < _pending.Length && char.IsHighSurrogate(_pending[n - 1])) n--; // 不要把一個字切成兩半
            text = _pending.ToString(0, n);
            _pending.Remove(0, n);
            _drawing += n;
            _flushScheduled = more = n > 0 && _pending.Length > 0;
            Monitor.PulseAll(_pending);
        }
        if (more) Dispatcher.BeginInvoke(FlushOutput);
        if (text.Length > 0 && Web.CoreWebView2 != null)
            Web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "output", data = text }));
        if (text.Length > 0) WatchCommand();
        if (text.Length > 0 && _log != null)
        {
            try { _log.Write(LogText(text)); }
            catch (IOException) { StopLog(); Toast(L.T("記錄檔寫入失敗，已停止記錄")); }
        }
    }

    /// <summary>終端機目前的內容（畫面加上往上捲得到的部分），Markdown 格式；看起來像密碼或金鑰的部分會遮住。</summary>
    internal async Task<string> ExportTextAsync()
    {
        string text = JsonSerializer.Deserialize<string>(await Web.CoreWebView2.ExecuteScriptAsync("allText()")) ?? "";
        return L.F($"# 終端機：{Profile.DisplayName}") + $"\n\n- {DateTime.Now:yyyy/MM/dd HH:mm}\n- {Profile.Address}\n\n" + AiPanel.Fence(AiClient.Mask(text)).TrimEnd() + "\n";
    }

    // ── 工作階段記錄：把終端機輸出存成文字檔 ─────────────

    StreamWriter? _log;
    /// <summary>正在記錄時的檔案路徑（null = 沒有記錄）。</summary>
    public string? LogPath { get; private set; }

    /// <summary>記錄檔的資料夾：「文件\OmniHost 記錄」。</summary>
    public static string LogFolder
    {
        get
        {
            // 資料夾名稱跟著語言；但已經有另一個語言的資料夾時沿用它，換語言後記錄才不會分散在兩個資料夾
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), now = Path.Combine(docs, L.T("OmniHost 記錄"));
            if (Directory.Exists(now)) return now;
            return new[] { "OmniHost 記錄", "OmniHost Logs" }.Select(n => Path.Combine(docs, n)).FirstOrDefault(Directory.Exists) ?? now;
        }
    }

    /// <summary>開始記錄到「文件\OmniHost 記錄\名稱_日期時間.txt」，回傳檔案路徑；失敗回傳 null。</summary>
    public string? StartLog()
    {
        if (_log != null) return LogPath;
        try
        {
            string dir = LogFolder;
            Directory.CreateDirectory(dir);
            string name = string.Concat(Profile.DisplayName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            string stem = Path.Combine(dir, $"{name}_{DateTime.Now:yyyyMMdd_HHmmss}"), path = stem + ".txt";
            for (int i = 2; File.Exists(path); i++) path = $"{stem}_{i}.txt"; // 同一秒連同一台兩次（例如一起重開上次的分頁）
            _log = new StreamWriter(path, append: false, new UTF8Encoding(true)) { AutoFlush = true };
            _log.WriteLine(L.F($"# {Profile.Address}  {DateTime.Now:yyyy/MM/dd HH:mm:ss} 開始記錄"));
            LogPath = path;
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public void StopLog()
    {
        if (_log == null) return;
        try { _log.WriteLine(); _log.WriteLine(L.F($"# {DateTime.Now:yyyy/MM/dd HH:mm:ss} 停止記錄")); _log.Dispose(); }
        catch (IOException) { }
        _log = null;
        LogPath = null;
    }

    /// <summary>去掉顏色、游標移動等控制碼；單獨的 \r（進度列覆寫）只留最後一次的內容，記事本打開才好讀。</summary>
    static string LogText(string s)
    {
        s = AnsiPattern().Replace(s, "");
        return LoneCrPattern().Replace(s, "");
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)|\x1B[()][0-9A-Za-z]|\x1B[=>78DEHMNOZc]|[\x00-\x08\x0B\x0C\x0E-\x1A\x1C-\x1F\x7F]")]
    private static partial System.Text.RegularExpressions.Regex AnsiPattern();
    [System.Text.RegularExpressions.GeneratedRegex(@"[^\r\n]*\r(?!\n)")]
    private static partial System.Text.RegularExpressions.Regex LoneCrPattern();

    void UpdateDetail()
    {
        if (State != SessionState.Connected) return;
        Detail = Profile.Address + (Tunnel != null ? L.F($"（經由 {Tunnel.DisplayName}）") : "") + $" · SSH · {_cols}×{_rows}" +
                 (_forwards.Count > 0 ? L.T("\nPort 轉送：") + string.Join(L.T("、"), _forwards) : "");
        ShortDetail = $"SSH · {_cols}×{_rows}" + (Tunnel != null ? L.F($" · 經由 {Tunnel.DisplayName}") : "");
        Changed?.Invoke();
    }

    /// <summary>顯示終端機的瀏覽器程式；還沒開始或已經結束時是 null。</summary>
    internal System.Diagnostics.Process? Browser()
    {
        try { return Web.CoreWebView2 is { } core ? System.Diagnostics.Process.GetProcessById((int)core.BrowserProcessId) : null; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException) { return null; }
    }

    public void Close()
    {
        _closing = true;
        _ai?.Stop();
        _ready?.TrySetCanceled();
        _ended?.TrySetResult(null);
        Cleanup();
        ((System.Windows.Interop.IKeyboardInputSink)Web).KeyboardInputSite?.Unregister(); // WebView2 自己不會取消登記，視窗會一直留著關掉的分頁
        Web.Dispose(); // 關閉分頁時釋放瀏覽器程序
    }

    void Cleanup()
    {
        lock (_pending) // 還沒畫出來的也要留在記錄檔
            if (_log != null && _pending.Length > 0) try { _log.Write(LogText(_pending.ToString())); } catch (IOException) { }
        StopLog();
        _stop.Cancel();
        _remote?.Dispose();
        _remote = null;
        try { _shell?.Dispose(); } catch (Exception) { }
        _shell = null;
        try { _ssh?.Dispose(); } catch (Exception) { }
        _ssh = null;
        _lease?.Dispose();
        _lease = null;
    }

    void ShowOverlay(string title, string text)
    {
        Web.Visibility = Visibility.Collapsed; // Win32 視窗會蓋住 WPF，先藏起來
        OverlayLook.Apply(OverlayIcon, title);
        OverlayTitle.Text = title;
        OverlayText.Text = text;
        Overlay.Visibility = Visibility.Visible;
    }

    public bool EndedWithError { get; private set; }
    public string? EndError { get; private set; }
    /// <summary>帳號、密碼或金鑰不對而登入失敗。</summary>
    public bool LogonFailed { get; private set; }
    string _endText = "";
    public void ShowRetry(string text) => OverlayText.Text = _endText + "\n" + text;

    void Reconnect_Click(object sender, RoutedEventArgs e) => ReconnectRequested?.Invoke();
    void CloseTab_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    public void FocusScreen()
    {
        Web.Focus();
        Web.CoreWebView2?.PostWebMessageAsJson("{\"type\":\"focus\"}");
    }

    /// <summary>終端機大小由頁面依分頁大小自動調整，這裡不需處理。</summary>
    public void ScheduleResize() { }
}
