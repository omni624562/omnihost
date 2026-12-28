using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages;
using Renci.SshNet.Messages.Connection;

namespace OmniHost;

/// <summary>一條 SSH tunnel（跳板主機）。密碼存在 Windows 認證管理員（以主機:Port 為鍵）。</summary>
public sealed class TunnelProfile : CardItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string User { get; set; } = "";
    public bool UseKeyFile { get; set; }
    public string KeyFile { get; set; } = "";
    public bool RememberPassword { get; set; }

    [JsonIgnore] public string DisplayName => Name.Length > 0 ? Name : Host;
    [JsonIgnore] public string Address => (User.Length > 0 ? User + "@" : "") + Host + (Port == 22 ? "" : ":" + Port);
    /// <summary>卡片上顯示的驗證方式與使用狀態，由主視窗填入。</summary>
    [JsonIgnore] public string StatusText { get; set; } = "";
}

/// <summary>跳板主機拒絕登入，或主機金鑰沒有被信任（不是網路問題，重試也一樣）。</summary>
sealed class TunnelRefusedException(string message) : IOException(message);

/// <summary>tunnel 卡片清單最後的「新增 tunnel」項目。</summary>
public sealed class AddTunnelItem
{
    public static readonly AddTunnelItem Instance = new();
}

/// <summary>tunnel 清單存在 %APPDATA%\OmniHost\tunnels.json。</summary>
static class TunnelStore
{
    static readonly string FilePath = AppPaths.File("tunnels.json");
    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static List<TunnelProfile> Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<List<TunnelProfile>>(File.ReadAllText(FilePath)) ?? [];
        }
        catch (Exception e) when (e is IOException or JsonException) { }
        return [];
    }

    public static void Save(List<TunnelProfile> tunnels)
    {
        try
        {
            AppPaths.Write(FilePath, JsonSerializer.Serialize(tunnels, Options));
        }
        catch (IOException) { }
    }
}

/// <summary>
/// 管理已開啟的 SSH tunnel：同一條 tunnel 由多個連線共用，最後一個使用者結束時才斷線。
/// 每個使用者拿到一個本機轉送 Port（127.0.0.1:隨機），連過去就等於從跳板連到目標。
/// </summary>
public sealed class TunnelManager
{
    sealed class Open
    {
        public required SshClient Ssh;
        public string? Secret; // 要再開一條時不必重新詢問
        public int Users, Shells;
    }

    /// <summary>一條連線最多給幾個人執行 ssh：伺服器通常限制一條連線 10 個工作階段，每個人最多用兩個。</summary>
    const int MaxShells = 4;
    readonly Dictionary<Guid, List<Open>> _open = [];
    readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>需要密碼時呼叫（tunnel、是否為金鑰密語）；回傳 null 代表使用者取消。</summary>
    public Func<TunnelProfile, bool, (string secret, bool remember)?>? AskSecret { get; init; }
    /// <summary>驗證主機金鑰（tunnel、known_hosts 鍵、SHA-256 指紋）。</summary>
    public Func<TunnelProfile, string, string, bool>? VerifyHostKey { get; init; }

    /// <summary>目前有幾個連線正在使用這條 tunnel（顯示用）。</summary>
    public int UsersOf(Guid id) => _open.TryGetValue(id, out var all) ? all.Where(o => o.Ssh.IsConnected).Sum(o => o.Users) : 0;

    /// <summary>不必詢問使用者就能用：已經開著，或記住了密碼、金鑰檔不用密語，而且信任過主機金鑰。在背景自動查詢前先看。</summary>
    public bool IsQuiet(TunnelProfile t, IReadOnlyDictionary<string, string> known)
    {
        if (UsersOf(t.Id) > 0) return true;
        if (!known.ContainsKey($"ssh:{t.Host}:{t.Port}")) return false;
        if (!t.UseKeyFile) return t.RememberPassword && CredentialStore.Load(t.Host, t.Port) != null;
        try { using var key = new PrivateKeyFile(t.KeyFile); return true; }
        catch (Exception e) when (e is SshException or IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// <summary>經由 tunnel 轉送到目標（從跳板的角度看的位址）。用完要 Dispose。</summary>
    public Task<TunnelLease> ForwardAsync(TunnelProfile tunnel, string targetHost, int targetPort, CancellationToken ct) => LeaseAsync(tunnel, targetHost, targetPort, ct);

    /// <summary>登入跳板主機，不轉送：在上面執行 ssh 用。用完要 Dispose。</summary>
    public Task<TunnelLease> ShellAsync(TunnelProfile tunnel, CancellationToken ct) => LeaseAsync(tunnel, null, 0, ct);

    async Task<TunnelLease> LeaseAsync(TunnelProfile tunnel, string? targetHost, int targetPort, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!_open.TryGetValue(tunnel.Id, out var all)) all = _open[tunnel.Id] = [];
            foreach (var dead in all.Where(o => !o.Ssh.IsConnected).ToList()) { all.Remove(dead); dead.Ssh.Dispose(); }
            var open = all.Find(o => targetHost != null || o.Shells < MaxShells);
            if (open == null)
            {
                try
                {
                    var (ssh, secret) = await ConnectAsync(tunnel, all.FirstOrDefault()?.Secret, ct);
                    open = new Open { Ssh = ssh, Secret = secret };
                }
                catch (Exception e) when (e is not (OperationCanceledException or TunnelRefusedException))
                {
                    // 說清楚是跳板主機這一段出錯，不是後面的目標
                    throw new IOException(L.F($"連不到跳板主機「{tunnel.DisplayName}」（{tunnel.Host}:{tunnel.Port}）：") + OverlayLook.Friendly(e)); // 不附原本的錯誤：Friendly 會改用裡面那個的說明
                }
                all.Add(open);
            }
            if (targetHost == null)
            {
                open.Users++;
                open.Shells++;
                return new TunnelLease(this, tunnel, open.Ssh, null);
            }
            var fwd = new ForwardedPortLocal("127.0.0.1", 0, targetHost, (uint)targetPort);
            open.Ssh.AddForwardedPort(fwd);
            fwd.Start();
            open.Users++;
            return new TunnelLease(this, tunnel, open.Ssh, fwd);
        }
        finally { _lock.Release(); }
    }

    internal void Release(Guid id, SshClient ssh, ForwardedPortLocal? fwd)
    {
        _lock.Wait();
        try
        {
            if (fwd != null)
            {
                try { fwd.Stop(); ssh.RemoveForwardedPort(fwd); } catch (Exception) { /* 連線已斷 */ }
                fwd.Dispose();
            }
            if (!_open.TryGetValue(id, out var all) || all.Find(o => o.Ssh == ssh) is not { } open) return;
            if (fwd == null) open.Shells--;
            if (--open.Users <= 0)
            {
                all.Remove(open);
                ssh.Dispose();
            }
        }
        finally { _lock.Release(); }
    }

    /// <param name="secret">這條 tunnel 已經開著時的密碼或密語，不必再問。</param>
    async Task<(SshClient Ssh, string? Secret)> ConnectAsync(TunnelProfile t, string? secret, CancellationToken ct)
    {
        bool fromStore = false, remember = t.RememberPassword;

        AuthenticationMethod auth;
        if (t.UseKeyFile)
        {
            PrivateKeyFile key;
            try { key = new PrivateKeyFile(t.KeyFile); }
            catch (SshPassPhraseNullOrEmptyException)
            {
                secret ??= (AskSecret?.Invoke(t, true) ?? throw new OperationCanceledException()).secret;
                key = new PrivateKeyFile(t.KeyFile, secret);
            }
            auth = new PrivateKeyAuthenticationMethod(t.User, key);
        }
        else
        {
            if (secret != null) fromStore = true; // 登入成功過的，存不存已經決定了
            else if (t.RememberPassword) { secret = CredentialStore.Load(t.Host, t.Port); fromStore = secret != null; }
            if (secret == null)
            {
                var ans = AskSecret?.Invoke(t, false) ?? throw new OperationCanceledException();
                (secret, remember) = ans;
            }
            string pw = secret;
            var kbd = new KeyboardInteractiveAuthenticationMethod(t.User);
            kbd.AuthenticationPrompt += (_, e) => { foreach (var p in e.Prompts) p.Response = pw; };
            auth = new PasswordAuthenticationMethod(t.User, pw);
            var info0 = new ConnectionInfo(t.Host, t.Port, t.User, auth, kbd) { Timeout = TimeSpan.FromSeconds(15) };
            return (await ConnectWithAsync(info0, t, ct, onSuccess: () =>
            {
                t.RememberPassword = remember;
                if (remember && !fromStore) CredentialStore.Save(t.Host, t.Port, t.User, pw);
                if (!remember) CredentialStore.Delete(t.Host, t.Port);
            }), pw);
        }
        var info = new ConnectionInfo(t.Host, t.Port, t.User, auth) { Timeout = TimeSpan.FromSeconds(15) };
        return (await ConnectWithAsync(info, t, ct, onSuccess: null), secret);
    }

    async Task<SshClient> ConnectWithAsync(ConnectionInfo info, TunnelProfile t, CancellationToken ct, Action? onSuccess)
    {
        SshLogin.PreferFastCiphers(info); // tunnel 也用較快的加密（經由 tunnel 的資料都要經過它）
        var ssh = new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
        string key = $"ssh:{t.Host}:{t.Port}";
        bool rejected = false;
        ssh.HostKeyReceived += (_, e) =>
        {
            e.CanTrust = VerifyHostKey?.Invoke(t, key, "SHA256:" + e.FingerPrintSHA256) ?? false;
            rejected = !e.CanTrust;
        };
        try
        {
            await Task.Run(() => ssh.ConnectAsync(ct), ct); // 在背景執行，原因見 SshLogin.ConnectAsync
        }
        catch (Exception) when (rejected)
        {
            ssh.Dispose();
            throw new TunnelRefusedException(L.T("未信任 SSH 主機金鑰，已中止連線（尚未送出帳密）"));
        }
        catch (SshAuthenticationException e)
        {
            ssh.Dispose();
            if (!t.UseKeyFile) CredentialStore.Delete(t.Host, t.Port); // 記住的密碼不對了：清掉，下次連線會重新詢問
            throw new TunnelRefusedException(L.F($"跳板主機「{t.DisplayName}」登入失敗，請確認帳號密碼") + "\n\n" + L.T("伺服器的回應：") + e.Message);
        }
        catch
        {
            ssh.Dispose();
            throw;
        }
        onSuccess?.Invoke();
        return ssh;
    }
}

/// <summary>一個使用者對某條 tunnel 的轉送；Dispose 時歸還。</summary>
public sealed class TunnelLease : IDisposable
{
    readonly TunnelManager _owner;
    readonly TunnelProfile _tunnel;
    readonly SshClient _ssh;
    readonly ForwardedPortLocal? _fwd; // null = 沒有轉送，在跳板主機上執行 ssh
    int _disposed;

    internal TunnelLease(TunnelManager owner, TunnelProfile tunnel, SshClient ssh, ForwardedPortLocal? fwd)
    {
        _owner = owner; _tunnel = tunnel; _ssh = ssh; _fwd = fwd;
    }

    /// <summary>本機轉送 Port，連 127.0.0.1:LocalPort 即可。</summary>
    public int LocalPort => (int)_fwd!.BoundPort;
    /// <summary>跳板主機的連線。</summary>
    internal SshClient Ssh => _ssh;
    /// <summary>跳板主機不允許轉接（ExplainAsync 問過之後才知道）。</summary>
    internal bool Prohibited { get; private set; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _owner.Release(_tunnel.Id, _ssh, _fwd);
    }

    /// <summary>
    /// 經由跳板連目標失敗時，請跳板主機再連一次目標，說明卡在哪一段。
    /// SSH.NET 的轉送會丟掉伺服器拒絕的理由，所以自己問。只試連線，不在跳板主機上執行指令，也不用特別的權限。
    /// </summary>
    /// <param name="error">原本的錯誤訊息；問不出來時照原樣傳回。</param>
    public async Task<string> ExplainAsync(string error, CancellationToken ct = default)
    {
        if (_fwd == null) return error;
        string name = _tunnel.DisplayName, target = $"{_fwd.Host}:{_fwd.Port}";
        try
        {
            if (!_ssh.IsConnected) return L.F($"與跳板主機「{name}」的連線中斷了。") + "\n\n" + error;
            string about = "\n\n" + L.F($"已登入跳板主機：{_tunnel.Address}（{_ssh.ConnectionInfo.ServerVersion}）");
            if (await TunnelProbe.AskAsync(_ssh, _fwd.Host, _fwd.Port, ct) is not { } answer)
                return L.F($"跳板主機「{name}」連不到 {target}：等了 {TunnelProbe.Seconds} 秒沒有回應。") + "\n" +
                       L.T("目標主機可能沒開機，或跳板主機到目標之間被防火牆擋住。") + about;
            if (answer.Code == 0) return L.F($"跳板主機「{name}」連得到 {target}，是連到目標之後才失敗：") + "\n" + error + about;
            about += "\n" + L.F($"跳板主機的回應：{ImportReview.Visible(answer.Text)}（代碼 {answer.Code}）");
            Prohibited = answer.Code == 1;
            return Prohibited
                ? L.F($"跳板主機「{name}」不允許轉接到 {target}。") + "\n" + L.T("請跳板主機的管理員檢查 SSH 伺服器的 AllowTcpForwarding、PermitOpen 設定，以及這個帳號的限制。") + about
                : L.F($"跳板主機「{name}」連不到 {target}。") + "\n" + TunnelProbe.Hint(answer.Text) + about;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return error; } // 分頁關掉了，或跳板主機剛好斷線
    }
}

/// <summary>請 SSH 伺服器連到某個位址，取得它的回應。SSH.NET 沒有公開這個功能，所以直接收送通道訊息。</summary>
static class TunnelProbe
{
    public const int Seconds = 10;
    static int _next = 0x40000000; // 遠離 SSH.NET 自己從 0 開始的通道編號

    /// <summary>代碼 0 = 連得到；其他是伺服器拒絕的代碼（1 = 不允許、2 = 連不到）與說明；null = 時間內沒有回應。</summary>
    public static async Task<(uint Code, string Text)?> AskAsync(SshClient ssh, string host, uint port, CancellationToken ct)
    {
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var session = (Session)typeof(BaseClient).GetProperty("Session", Hidden)!.GetValue(ssh)!;
        var send = typeof(Session).GetMethod("SendMessage", Hidden, [typeof(Message)])!;
        var info = (ChannelOpenInfo)Activator.CreateInstance(typeof(Session).Assembly.GetType("Renci.SshNet.Messages.Connection.DirectTcpipChannelInfo")!, host, port, "127.0.0.1", 0u)!;
        uint channel = (uint)Interlocked.Increment(ref _next);
        var answer = new TaskCompletionSource<(uint, string)?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Failed(object? _, MessageEventArgs<ChannelOpenFailureMessage> e)
        {
            if (e.Message.LocalChannelNumber == channel) answer.TrySetResult((e.Message.ReasonCode, e.Message.Description));
        }
        void Opened(object? _, MessageEventArgs<ChannelOpenConfirmationMessage> e)
        {
            if (e.Message.LocalChannelNumber != channel) return;
            // 連得到就夠了，馬上關掉。逾時之後才開好的也要關，所以不管有沒有人在等
            uint remote = e.Message.RemoteChannelNumber;
            _ = Task.Run(() => { try { send.Invoke(session, [new ChannelCloseMessage(remote)]); } catch (TargetInvocationException) { } });
            answer.TrySetResult((0, ""));
            session.ChannelOpenConfirmationReceived -= Opened;
        }
        session.ChannelOpenFailureReceived += Failed;
        session.ChannelOpenConfirmationReceived += Opened;
        try
        {
            await Task.Run(() => send.Invoke(session, [new ChannelOpenMessage(channel, 1 << 16, 1 << 15, info)]), ct);
            return await answer.Task.WaitAsync(TimeSpan.FromSeconds(Seconds), ct);
        }
        catch (TimeoutException) { return null; }
        finally { session.ChannelOpenFailureReceived -= Failed; }
    }

    /// <summary>從伺服器的英文說明看出常見的原因。</summary>
    internal static string Hint(string text)
    {
        bool Has(params string[] words) => words.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
        return Has("refused") ? L.T("目標主機拒絕連線：服務可能沒有執行，或 Port 不對。")
             : Has("not known", "resolve", "no address", "name resolution", "nodename") ? L.T("跳板主機找不到這個主機名稱，請改填 IP 位址，或確認名稱在跳板主機上查得到。")
             : L.T("目標主機可能沒開機，或跳板主機到目標之間被防火牆擋住。");
    }
}
