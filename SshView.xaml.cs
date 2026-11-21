using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace VncPiViewer;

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
    ShellStream? _shell;
    TunnelLease? _lease;
    bool _closing;
    TaskCompletionSource<string?>? _ended;              // 結果：null = 正常結束，否則為錯誤說明
    TaskCompletionSource<(int cols, int rows)>? _ready; // 終端機頁面載入完成
    int _cols = 80, _rows = 24;

    // 遠端輸出先累積，再一次送進頁面，避免大量輸出時訊息過多
    readonly StringBuilder _pending = new();
    readonly Decoder _utf8 = new UTF8Encoding(false).GetDecoder();
    bool _flushScheduled;

    // 所有 SSH 分頁共用一個 WebView2 環境，資料放在設定資料夾
    static Task<CoreWebView2Environment>? _environment;

    public SshView(ServerProfile profile, TunnelProfile? tunnel)
    {
        InitializeComponent();
        Profile = profile;
        Tunnel = tunnel;
        ShortDetail = tunnel == null ? "連線中…" : $"經由 {tunnel.DisplayName} 連線中…";
    }

    public async Task RunAsync(string? password, TunnelManager tunnels)
    {
        string? error = null;
        _ended = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            (_cols, _rows) = await InitTerminalAsync();
            if (_closing) return;

            string host = Profile.Host;
            int port = Profile.Port;
            if (Tunnel != null)
            {
                _lease = await tunnels.ForwardAsync(Tunnel, host, port, CancellationToken.None);
                (host, port) = ("127.0.0.1", _lease.LocalPort);
            }
            if (_closing) return;

            var ssh = new SshClient(new ConnectionInfo(host, port, Profile.User, Authentication(password))
            {
                Timeout = TimeSpan.FromSeconds(15),
            }) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
            _ssh = ssh;

            // 主機金鑰：先確認才送帳密；經由 tunnel 時用邏輯位址當鍵
            string key = $"ssh:{Profile.KeyHost}:{Profile.Port}";
            string label = Tunnel == null ? $"{Profile.Host}:{Profile.Port}" : $"{Profile.DisplayName}（{Profile.Host}:{Profile.Port}，經由 {Tunnel.DisplayName}）";
            bool rejected = false;
            ssh.HostKeyReceived += (_, e) =>
            {
                e.CanTrust = VerifyHostKey?.Invoke(key, label, "SHA256:" + e.FingerPrintSHA256) ?? false;
                rejected = !e.CanTrust;
            };
            try { await ssh.ConnectAsync(CancellationToken.None); }
            catch (Exception) when (rejected) { throw new IOException("未信任 SSH 主機金鑰，已中止連線（尚未送出帳密）"); }
            catch (SshAuthenticationException) { throw new IOException("SSH 登入失敗，請確認帳號密碼或金鑰"); }
            if (_closing) return;

            _shell = ssh.CreateShellStream("xterm-256color", (uint)_cols, (uint)_rows, 0, 0, 65536);
            _shell.DataReceived += (_, e) => OnOutput(e.Data);
            _shell.Closed += (_, _) => _ended.TrySetResult(null);
            _shell.ErrorOccurred += (_, e) => _ended.TrySetResult(e.Exception.Message);

            State = SessionState.Connected;
            LoggedIn?.Invoke();
            UpdateDetail();
            FocusScreen();
            error = await _ended.Task;
        }
        catch (Exception ex)
        {
            error = ex is OperationCanceledException ? null : ex.Message;
        }
        finally
        {
            Cleanup();
            if (!_closing)
            {
                State = SessionState.Ended;
                ShowOverlay(error == null ? "連線已結束" : "連線中斷", error ?? Profile.Address);
                Changed?.Invoke();
            }
        }
    }

    /// <summary>密碼登入（含 keyboard-interactive），或金鑰檔登入（需要時詢問密語）。</summary>
    AuthenticationMethod[] Authentication(string? password)
    {
        if (Profile.UsesKeyFile)
        {
            PrivateKeyFile file;
            try { file = new PrivateKeyFile(Profile.SshKeyFile); }
            catch (SshPassPhraseNullOrEmptyException)
            {
                string phrase = AskPassphrase?.Invoke() ?? throw new OperationCanceledException();
                file = new PrivateKeyFile(Profile.SshKeyFile, phrase);
            }
            return [new PrivateKeyAuthenticationMethod(Profile.User, file)];
        }
        string pw = password ?? "";
        var kbd = new KeyboardInteractiveAuthenticationMethod(Profile.User);
        kbd.AuthenticationPrompt += (_, e) => { foreach (var p in e.Prompts) p.Response = pw; };
        return [new PasswordAuthenticationMethod(Profile.User, pw), kbd];
    }

    /// <summary>建立 WebView2、載入終端機頁面，等頁面回報欄列數。</summary>
    async Task<(int, int)> InitTerminalAsync()
    {
        _ready = new TaskCompletionSource<(int, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _environment ??= CoreWebView2Environment.CreateAsync(null, AppPaths.File("WebView2"));
        await Web.EnsureCoreWebView2Async(await _environment);
        var core = Web.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = false;   // 右鍵交給終端機（複製／貼上）
        core.Settings.AreBrowserAcceleratorKeysEnabled = false; // Ctrl+F、F5 等送進終端機
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.SetVirtualHostNameToFolderMapping("vncpiviewer.terminal",
            Path.Combine(AppContext.BaseDirectory, "Assets", "terminal"), CoreWebView2HostResourceAccessKind.Deny);
        core.WebMessageReceived += OnWebMessage;
        core.Navigate("https://vncpiviewer.terminal/terminal.html");
        return await _ready.Task;
    }

    void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        using var doc = JsonDocument.Parse(e.WebMessageAsJson);
        var m = doc.RootElement;
        switch (m.GetProperty("type").GetString())
        {
            case "ready":
                _ready?.TrySetResult((m.GetProperty("cols").GetInt32(), m.GetProperty("rows").GetInt32()));
                break;
            case "input":
                Send(m.GetProperty("data").GetString());
                break;
            case "resize":
                _cols = m.GetProperty("cols").GetInt32();
                _rows = m.GetProperty("rows").GetInt32();
                try { _shell?.ChangeWindowSize((uint)_cols, (uint)_rows, 0, 0); } catch (Exception) { }
                UpdateDetail();
                break;
            case "copy":
                try { Clipboard.SetText(m.GetProperty("data").GetString() ?? ""); } catch (ExternalException) { }
                break;
            case "paste":
                string? text = null;
                try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); } catch (ExternalException) { }
                Send(text?.Replace("\r\n", "\r").Replace('\n', '\r')); // 終端機的換行是 CR
                break;
        }
    }

    void Send(string? text)
    {
        if (string.IsNullOrEmpty(text) || _shell == null) return;
        try { _shell.Write(text); _shell.Flush(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SshException) { _ended?.TrySetResult(ex.Message); }
    }

    /// <summary>背景執行緒收到遠端輸出：解成文字累積起來，排程一次送進頁面。</summary>
    void OnOutput(byte[] data)
    {
        lock (_pending)
        {
            var chars = new char[_utf8.GetCharCount(data, 0, data.Length)];
            _utf8.GetChars(data, 0, data.Length, chars, 0);
            _pending.Append(chars);
            if (_flushScheduled) return;
            _flushScheduled = true;
        }
        Dispatcher.BeginInvoke(FlushOutput);
    }

    void FlushOutput()
    {
        string text;
        lock (_pending)
        {
            text = _pending.ToString();
            _pending.Clear();
            _flushScheduled = false;
        }
        if (text.Length > 0 && Web.CoreWebView2 != null)
            Web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "output", data = text }));
    }

    void UpdateDetail()
    {
        if (State != SessionState.Connected) return;
        Detail = Profile.Address + (Tunnel != null ? $"（經由 {Tunnel.DisplayName}）" : "") + $" · SSH · {_cols}×{_rows}";
        ShortDetail = $"SSH · {_cols}×{_rows}" + (Tunnel != null ? $" · 經由 {Tunnel.DisplayName}" : "");
        Changed?.Invoke();
    }

    public void Close()
    {
        _closing = true;
        _ready?.TrySetCanceled();
        _ended?.TrySetResult(null);
        Cleanup();
        Web.Dispose(); // 關閉分頁時釋放瀏覽器程序
    }

    void Cleanup()
    {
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
        OverlayTitle.Text = title;
        OverlayText.Text = text;
        Overlay.Visibility = Visibility.Visible;
    }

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
