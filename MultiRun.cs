using System.IO;
using System.Windows;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace OmniHost;

/// <summary>對多台 SSH 主機各開一條背景連線執行同一個指令。只用已儲存的密碼或金鑰、已信任的主機金鑰，執行途中不詢問。</summary>
static class MultiRun
{
    public const int Seconds = 60, AtOnce = 8;

    /// <summary>一台的結果。ExitCode 是 null 代表沒有執行完，原因在 Problem。</summary>
    public sealed record Result(string Output, int? ExitCode, string Problem, double Seconds);

    /// <summary>不能選的原因；可以執行就是空字串。</summary>
    /// <param name="known">已信任的主機金鑰（鍵 → 指紋）。</param>
    public static string Blocked(ServerProfile p, IReadOnlyDictionary<string, string> known) =>
        !known.ContainsKey(HostKey(p)) ? L.T("還沒信任主機金鑰，請先連線一次")
        : !p.UsesKeyFile && CredentialStore.Load(p.KeyHost, p.Port) == null ? L.T("沒有記住密碼") : "";

    static string HostKey(ServerProfile p) => $"ssh:{p.KeyHost}:{p.Port}";

    /// <summary>
    /// 看起來不會更改主機的指令：在 AI 查詢的清單上，而且沒有 shell 的特殊符號
    /// （AI 的查詢會把參數逐一包起來，這裡是原樣交給 shell）。
    /// </summary>
    public static bool IsQuery(string command) => command.IndexOfAny([';', '|', '&', '$', '`', '<', '>', '(', ')', '{', '}', '\\', '\n', '\r']) < 0 && AiQuery.Parse(command) != null;

    public static async Task<Result> RunAsync(ServerProfile p, TunnelProfile? tunnel, TunnelManager tunnels, IReadOnlyDictionary<string, string> known, string command, CancellationToken ct)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(Seconds));
        Result Failed(string why) => new("", null, why, clock.Elapsed.TotalSeconds);
        bool needsPhrase = false, keyChanged = false;
        SshClient? client = null;
        TunnelLease? lease = null;
        try
        {
            string host = p.Host;
            int port = p.Port;
            if (tunnel != null)
            {
                lease = await tunnels.ForwardAsync(tunnel, host, port, limit.Token);
                (host, port) = ("127.0.0.1", lease.LocalPort);
            }
            string? password = p.UsesKeyFile ? null : CredentialStore.Load(p.KeyHost, p.Port);
            var ssh = client = new SshClient(SshLogin.Info(p, host, port, password, () => { needsPhrase = true; return null; }));
            // 停止或逾時的時候直接關掉連線，卡在登入也停得下來
            await using var stop = limit.Token.Register(() => Task.Run(() => { try { ssh.Dispose(); } catch (Exception) { } }));
            await SshLogin.ConnectAsync(ssh, p, tunnel, (key, _, fp) =>
            {
                bool same = known.TryGetValue(key, out var was) && was == fp;
                keyChanged = !same;
                return same;
            });
            using var run = ssh.CreateCommand(command);
            await run.ExecuteAsync(limit.Token);
            string output = AiQuery.Clean(run.Result), error = AiQuery.Clean(run.Error);
            return new(output + (output.Length > 0 && error.Length > 0 ? "\n" : "") + error, run.ExitStatus ?? -1, "", clock.Elapsed.TotalSeconds);
        }
        catch (Exception ex)
        {
            return Failed(ct.IsCancellationRequested ? L.T("已停止，主機上的指令可能還在執行")
                : limit.IsCancellationRequested ? L.F($"超過 {Seconds} 秒沒有完成，已停止等待")
                : needsPhrase ? L.T("金鑰檔需要密碼（passphrase），無法在背景登入")
                : keyChanged ? L.T("主機金鑰和上次記錄的不同，沒有登入")
                : OverlayLook.Friendly(ex));
        }
        finally
        {
            try { client?.Dispose(); } catch (Exception) { }
            lease?.Dispose();
        }
    }

    public static Dictionary<string, string> KnownHosts(string path)
    {
        var known = new Dictionary<string, string>();
        try
        {
            if (File.Exists(path))
                foreach (string line in File.ReadAllLines(path))
                    if (line.Split(' ', 2) is [var key, var fp]) known.TryAdd(key, fp);
        }
        catch (IOException) { }
        return known;
    }
}
