using System.IO;
using System.Windows;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace OmniHost;

/// <summary>對多台 SSH 主機各開一條背景連線執行同一個指令，或上傳同一批檔案。只用已儲存的密碼或金鑰、已信任的主機金鑰，執行途中不詢問。</summary>
static class MultiRun
{
    public const int Seconds = 60, AtOnce = 8;

    /// <summary>一台的結果。ExitCode 是 null 代表沒有執行完，原因在 Problem。</summary>
    public sealed record Result(string Output, int? ExitCode, string Problem, double Seconds)
    {
        /// <summary>登入被拒絕（密碼、金鑰、主機金鑰或跳板主機）：自動重試只會一直失敗，還可能讓帳號被鎖。</summary>
        public bool Refused { get; init; }
    }

    /// <summary>不能選的原因；可以執行就是空字串。</summary>
    /// <param name="known">已信任的主機金鑰（鍵 → 指紋）。</param>
    public static string Blocked(ServerProfile p, IReadOnlyDictionary<string, string> known) =>
        !known.ContainsKey(HostKey(p)) ? L.T("還沒信任主機金鑰，請先連線一次")
        : !p.UsesKeyFile && p.LoadPassword() == null ? L.T("沒有記住密碼") : "";

    static string HostKey(ServerProfile p) => $"ssh:{p.KeyHost}:{p.Port}";

    /// <summary>
    /// 看起來不會更改主機的指令：在 AI 查詢的清單上，而且沒有 shell 的特殊符號
    /// （AI 的查詢會把參數逐一包起來，這裡是原樣交給 shell）。
    /// </summary>
    public static bool IsQuery(string command) => command.IndexOfAny([';', '|', '&', '$', '`', '<', '>', '(', ')', '{', '}', '\\', '\n', '\r']) < 0 && AiQuery.Parse(command) != null;

    public static Task<Result> RunAsync(ServerProfile p, TunnelProfile? tunnel, TunnelManager tunnels, IReadOnlyDictionary<string, string> known, string command, CancellationToken ct) =>
        WithAsync(p, tunnel, tunnels, known, info => new SshClient(info), async (ssh, stop) =>
        {
            using var run = ssh.CreateCommand(command);
            await run.ExecuteAsync(stop);
            string output = AiQuery.Clean(run.Result), error = AiQuery.Clean(run.Error);
            return (output + (output.Length > 0 && error.Length > 0 ? "\n" : "") + error, run.ExitStatus ?? -1);
        }, loginOnly: false, () => L.T("已停止，主機上的指令可能還在執行"), ct);

    /// <summary>上傳前看目標資料夾在不在、哪些名稱已經有了（加進 existing）。</summary>
    public static Task<Result> CheckAsync(ServerProfile p, TunnelProfile? tunnel, TunnelManager tunnels, IReadOnlyDictionary<string, string> known,
                                          IReadOnlyList<string> paths, string target, List<string> existing, CancellationToken ct) =>
        WithAsync(p, tunnel, tunnels, known, info => new SftpClient(info), async (sftp, stop) =>
        {
            if (!await sftp.ExistsAsync(target, stop) || !(await sftp.GetAttributesAsync(target, stop)).IsDirectory)
                throw new IOException(L.F($"沒有「{target}」這個資料夾"));
            foreach (string path in paths)
                if (await sftp.ExistsAsync(Join(target, Path.GetFileName(path)), stop)) existing.Add(Path.GetFileName(path));
            return ("", 0);
        }, loginOnly: false, () => L.T("已停止，沒有上傳"), ct);

    /// <summary>把檔案和資料夾（連同內容）傳到目標資料夾，同名的檔案直接覆寫。</summary>
    public static Task<Result> UploadAsync(ServerProfile p, TunnelProfile? tunnel, TunnelManager tunnels, IReadOnlyDictionary<string, string> known,
                                           IReadOnlyList<string> paths, string target, IProgress<long> progress, CancellationToken ct)
    {
        int files = 0;
        long sent = 0;
        string current = "";
        string Partial() => current.Length > 0 ? L.F($"；遠端的「{current}」可能只傳了一部分") : "";
        return WithAsync(p, tunnel, tunnels, known, info => new SftpClient(info), async (sftp, stop) =>
        {
            async Task Put(string local, string remote)
            {
                if (Directory.Exists(local))
                {
                    if (!await sftp.ExistsAsync(remote, stop)) await sftp.CreateDirectoryAsync(remote, stop);
                    foreach (string child in Directory.EnumerateFileSystemEntries(local)) await Put(child, Join(remote, Path.GetFileName(child)));
                    return;
                }
                await using var input = File.OpenRead(local);
                current = remote;
                long before = sent;
                await sftp.UploadFileAsync(input, remote, true, new Progress<UploadFileProgressReport>(r => progress.Report(before + (long)r.TotalBytesUploaded)), stop);
                sent += input.Length;
                files++;
                current = "";
            }
            try { foreach (string path in paths) await Put(path, Join(target, Path.GetFileName(path))); }
            catch (Exception ex) when (ex is not OperationCanceledException && !stop.IsCancellationRequested) { throw new IOException(OverlayLook.Friendly(ex).TrimEnd('。') + Partial(), ex); }
            return (L.F($"已上傳 {files} 個檔案（{FileItem.FormatSize(sent)}）到 {target}"), 0);
        }, loginOnly: true, () => L.T("已停止") + Partial(), ct);
    }

    static string Join(string dir, string name) => dir.TrimEnd('/') + "/" + name;

    /// <summary>登入一台、做一件事、關掉連線；任何失敗都變成那一台的結果。</summary>
    /// <param name="loginOnly">時間限制只管登入（上傳大檔案會很久），不然整件事都要在時間內做完。</param>
    /// <param name="stopped">使用者按停止時的說明。</param>
    static async Task<Result> WithAsync<TClient>(ServerProfile p, TunnelProfile? tunnel, TunnelManager tunnels, IReadOnlyDictionary<string, string> known, Func<ConnectionInfo, TClient> create,
                                                 Func<TClient, CancellationToken, Task<(string Output, int ExitCode)>> work, bool loginOnly, Func<string> stopped, CancellationToken ct) where TClient : BaseClient
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(Seconds));
        bool needsPhrase = false, keyChanged = false;
        TClient? client = null;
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
            string? password = p.UsesKeyFile ? null : p.LoadPassword();
            var ssh = client = create(SshLogin.Info(p, host, port, password, () => { needsPhrase = true; return null; }));
            ssh.KeepAliveInterval = TimeSpan.FromSeconds(30);
            // 停止或逾時的時候直接關掉連線，卡在登入也停得下來
            await using var stop = limit.Token.Register(() => Task.Run(() => { try { ssh.Dispose(); } catch (Exception) { } }));
            await SshLogin.ConnectAsync(ssh, p, tunnel, (key, _, fp) =>
            {
                bool same = known.TryGetValue(key, out var was) && was == fp;
                keyChanged = !same;
                return same;
            });
            if (loginOnly) limit.CancelAfter(Timeout.InfiniteTimeSpan);
            var (output, code) = await work(ssh, limit.Token);
            return new(output, code, "", clock.Elapsed.TotalSeconds);
        }
        catch (Exception ex)
        {
            string why = OverlayLook.Friendly(ex);
            if (lease != null && client is not { IsConnected: true } && !needsPhrase && !keyChanged && ex is not LoginFailedException && !limit.IsCancellationRequested)
                why = await lease.ExplainAsync(why, limit.Token);
            return new("", null, ct.IsCancellationRequested ? stopped()
                : limit.IsCancellationRequested ? L.F($"超過 {Seconds} 秒沒有完成，已停止等待")
                : needsPhrase ? L.T("金鑰檔需要密碼（passphrase），無法在背景登入")
                : keyChanged ? L.T("主機金鑰和上次記錄的不同，沒有登入")
                : why, clock.Elapsed.TotalSeconds)
                { Refused = !limit.IsCancellationRequested && (needsPhrase || keyChanged || ex is LoginFailedException or TunnelRefusedException) };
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
