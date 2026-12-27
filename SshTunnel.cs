using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Renci.SshNet;
using Renci.SshNet.Common;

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
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(tunnels, Options));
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
        public int Users;
    }

    readonly Dictionary<Guid, Open> _open = [];
    readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>需要密碼時呼叫（tunnel、是否為金鑰密語）；回傳 null 代表使用者取消。</summary>
    public Func<TunnelProfile, bool, (string secret, bool remember)?>? AskSecret { get; init; }
    /// <summary>驗證主機金鑰（tunnel、known_hosts 鍵、SHA-256 指紋）。</summary>
    public Func<TunnelProfile, string, string, bool>? VerifyHostKey { get; init; }

    /// <summary>目前有幾個連線正在使用這條 tunnel（顯示用）。</summary>
    public int UsersOf(Guid id) => _open.TryGetValue(id, out var o) && o.Ssh.IsConnected ? o.Users : 0;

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
    public async Task<TunnelLease> ForwardAsync(TunnelProfile tunnel, string targetHost, int targetPort, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!_open.TryGetValue(tunnel.Id, out var open) || !open.Ssh.IsConnected)
            {
                open?.Ssh.Dispose();
                open = new Open { Ssh = await ConnectAsync(tunnel, ct) };
                _open[tunnel.Id] = open;
            }
            var fwd = new ForwardedPortLocal("127.0.0.1", 0, targetHost, (uint)targetPort);
            open.Ssh.AddForwardedPort(fwd);
            fwd.Start();
            open.Users++;
            return new TunnelLease(this, tunnel.Id, open.Ssh, fwd);
        }
        finally { _lock.Release(); }
    }

    internal void Release(Guid id, SshClient ssh, ForwardedPortLocal fwd)
    {
        _lock.Wait();
        try
        {
            try { fwd.Stop(); ssh.RemoveForwardedPort(fwd); } catch (Exception) { /* 連線已斷 */ }
            fwd.Dispose();
            if (_open.TryGetValue(id, out var open) && open.Ssh == ssh && --open.Users <= 0)
            {
                _open.Remove(id);
                ssh.Dispose();
            }
        }
        finally { _lock.Release(); }
    }

    async Task<SshClient> ConnectAsync(TunnelProfile t, CancellationToken ct)
    {
        string? secret = null;
        bool fromStore = false, remember = t.RememberPassword;

        AuthenticationMethod auth;
        if (t.UseKeyFile)
        {
            PrivateKeyFile key;
            try { key = new PrivateKeyFile(t.KeyFile); }
            catch (SshPassPhraseNullOrEmptyException)
            {
                var ans = AskSecret?.Invoke(t, true) ?? throw new OperationCanceledException();
                key = new PrivateKeyFile(t.KeyFile, ans.secret);
            }
            auth = new PrivateKeyAuthenticationMethod(t.User, key);
        }
        else
        {
            if (t.RememberPassword) { secret = CredentialStore.Load(t.Host, t.Port); fromStore = secret != null; }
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
            return await ConnectWithAsync(info0, t, ct, onSuccess: () =>
            {
                t.RememberPassword = remember;
                if (remember && !fromStore) CredentialStore.Save(t.Host, t.Port, t.User, pw);
                if (!remember) CredentialStore.Delete(t.Host, t.Port);
            });
        }
        var info = new ConnectionInfo(t.Host, t.Port, t.User, auth) { Timeout = TimeSpan.FromSeconds(15) };
        return await ConnectWithAsync(info, t, ct, onSuccess: null);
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
        catch (SshAuthenticationException)
        {
            ssh.Dispose();
            if (!t.UseKeyFile) CredentialStore.Delete(t.Host, t.Port); // 記住的密碼不對了：清掉，下次連線會重新詢問
            throw new TunnelRefusedException(L.F($"跳板主機「{t.DisplayName}」登入失敗，請確認帳號密碼"));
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
    readonly Guid _id;
    readonly SshClient _ssh;
    readonly ForwardedPortLocal _fwd;
    int _disposed;

    internal TunnelLease(TunnelManager owner, Guid id, SshClient ssh, ForwardedPortLocal fwd)
    {
        _owner = owner; _id = id; _ssh = ssh; _fwd = fwd;
    }

    /// <summary>本機轉送 Port，連 127.0.0.1:LocalPort 即可。</summary>
    public int LocalPort => (int)_fwd.BoundPort;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _owner.Release(_id, _ssh, _fwd);
    }
}
