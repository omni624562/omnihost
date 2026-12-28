using System.IO;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace OmniHost;

/// <summary>使用者沒有信任目標的主機金鑰。</summary>
sealed class HostKeyRejectedException(string message) : IOException(message);

/// <summary>SSH 終端機與 SFTP 共用的登入：驗證方式、主機金鑰確認、錯誤訊息。</summary>
static class SshLogin
{
    /// <summary>密碼登入（含 keyboard-interactive），或金鑰檔登入（需要時詢問密語）。</summary>
    public static ConnectionInfo Info(ServerProfile p, string host, int port, string? password, Func<string?>? askPassphrase)
    {
        AuthenticationMethod[] methods;
        if (p.UsesKeyFile)
        {
            PrivateKeyFile file;
            try { file = new PrivateKeyFile(p.SshKeyFile); }
            catch (SshPassPhraseNullOrEmptyException)
            {
                string phrase = askPassphrase?.Invoke() ?? throw new OperationCanceledException();
                file = new PrivateKeyFile(p.SshKeyFile, phrase);
            }
            methods = [new PrivateKeyAuthenticationMethod(p.User, file)];
        }
        else
        {
            string pw = password ?? "";
            var kbd = new KeyboardInteractiveAuthenticationMethod(p.User);
            kbd.AuthenticationPrompt += (_, e) => { foreach (var q in e.Prompts) q.Response = pw; };
            methods = [new PasswordAuthenticationMethod(p.User, pw), kbd];
        }
        var info = new ConnectionInfo(host, port, p.User, methods) { Timeout = TimeSpan.FromSeconds(15) };
        PreferFastCiphers(info);
        return info;
    }

    /// <summary>
    /// 加密演算法改為 chacha20-poly1305、aes-gcm 優先（與 OpenSSH 用戶端預設相同）。
    /// SSH.NET 預設 aes-ctr＋hmac 要加密、驗證各算一次；Raspberry Pi 4 沒有 AES 硬體加速，
    /// 這兩種一次完成的演算法在 Pi 上快很多。協商以清單順序為準。
    /// </summary>
    public static void PreferFastCiphers(ConnectionInfo info)
    {
        string[] first = ["chacha20-poly1305@openssh.com", "aes128-gcm@openssh.com", "aes256-gcm@openssh.com"];
        var all = info.Encryptions.ToList();
        info.Encryptions.Clear();
        foreach (var name in first)
            if (all.FirstOrDefault(e => e.Key == name) is { Key: not null } e) info.Encryptions.Add(e.Key, e.Value);
        foreach (var e in all.Where(e => !first.Contains(e.Key))) info.Encryptions.Add(e.Key, e.Value);
    }

    /// <summary>確認主機金鑰時顯示的名稱。</summary>
    public static string Label(ServerProfile p, TunnelProfile? tunnel) =>
        tunnel == null ? (p.Name.Length > 0 ? L.F($"「{p.Name}」（{p.Host}:{p.Port}）") : $"{p.Host}:{p.Port}") : L.F($"{p.DisplayName}（{p.Host}:{p.Port}，經由 {tunnel.DisplayName}）");

    /// <summary>
    /// 連線並確認主機金鑰（先確認才送帳密）。經由 tunnel 時以邏輯位址當 known_hosts 的鍵。
    /// verifyHostKey：(known_hosts 鍵, 顯示名稱, SHA-256 指紋) → 是否信任。
    /// </summary>
    public static async Task ConnectAsync(BaseClient client, ServerProfile p, TunnelProfile? tunnel,
                                          Func<string, string, string, bool>? verifyHostKey)
    {
        string key = p.HostKeyName, label = Label(p, tunnel);
        bool rejected = false;
        client.HostKeyReceived += (_, e) =>
        {
            e.CanTrust = verifyHostKey?.Invoke(key, label, "SHA256:" + e.FingerPrintSHA256) ?? false;
            rejected = !e.CanTrust;
        };
        // 要在背景執行：SSH.NET 會在呼叫端執行緒等金鑰交換完成，而確認主機金鑰的視窗需要 UI 執行緒，直接呼叫會互等卡死
        try { await Task.Run(() => client.ConnectAsync(CancellationToken.None)); }
        catch (Exception) when (rejected) { throw new HostKeyRejectedException(L.T("未信任 SSH 主機金鑰，已中止連線（尚未送出帳密）")); }
        catch (SshAuthenticationException) { throw new LoginFailedException(L.T("SSH 登入失敗，請確認帳號密碼或金鑰")); }
    }
}
