using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace OmniHost;

/// <summary>在主機上另外執行指令（不會出現在終端機裡）。直接連線和「從跳板主機執行 ssh」都走這裡，才不會有功能弄錯主機。</summary>
abstract class RemoteCommands : IDisposable
{
    public readonly record struct Result(string Output, string Error, int? Exit);

    public abstract bool IsConnected { get; }
    public abstract Task<Result> RunAsync(string command, CancellationToken ct);

    /// <summary>執行並等結果（不要在 UI 執行緒呼叫）；太久沒完成丟出 TimeoutException。</summary>
    public virtual Result Run(string command, int seconds)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try { return RunAsync(command, limit.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { throw new TimeoutException(); }
    }

    /// <summary>開始執行會持續輸出的指令（不要在 UI 執行緒呼叫）；不支援時傳回 null，改成每次重新執行。</summary>
    public virtual RemoteFeed? Feed(string command) => null;

    public virtual void Dispose() { }
}

/// <summary>執行中、持續輸出的指令；Dispose 就關掉通道。</summary>
sealed class RemoteFeed : IDisposable
{
    readonly SshCommand _command;
    readonly Task _run;
    readonly StreamReader _reader;

    public RemoteFeed(SshClient ssh, string text)
    {
        _command = ssh.CreateCommand(text);
        _run = _command.ExecuteAsync();
        _ = _run.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // 斷線時的錯誤由讀的那一端發現
        _reader = new(_command.OutputStream, Encoding.UTF8);
    }

    /// <summary>等到下一個 end 那一行，傳回它前面的內容；指令結束或太久沒有等到就丟出例外，之後不能再用。</summary>
    public string Next(string end, int seconds)
    {
        if (_run.IsFaulted) _run.GetAwaiter().GetResult();
        using var limit = new Timer(_ => Dispose(), null, seconds * 1000, Timeout.Infinite);
        var text = new StringBuilder();
        while (text.Length < 100_000 && _reader.ReadLine() is { } line)
        {
            if (line == end) return text.ToString();
            text.Append(line).Append('\n');
        }
        throw new IOException();
    }

    public void Dispose() => _ = Task.Run(() => { try { _command.Dispose(); } catch (Exception) { } }); // 會等伺服器回應，不要卡住畫面
}

/// <summary>直接用 SSH 連線的指令通道（連線由呼叫端關閉）。</summary>
sealed class DirectCommands(SshClient ssh) : RemoteCommands
{
    public override bool IsConnected => ssh.IsConnected;
    public override RemoteFeed? Feed(string command) => new(ssh, command);

    public override async Task<Result> RunAsync(string text, CancellationToken ct)
    {
        using var command = ssh.CreateCommand(text);
        await command.ExecuteAsync(ct);
        return new(command.Result, command.Error, command.ExitStatus);
    }

    public override Result Run(string text, int seconds)
    {
        using var command = ssh.CreateCommand(text);
        command.CommandTimeout = TimeSpan.FromSeconds(seconds);
        return new(command.Execute(), command.Error, command.ExitStatus);
    }
}

/// <summary>
/// 登入跳板主機後執行 ssh 再登入目標，和使用者自己輸入 ssh 一樣，用在跳板主機不允許轉接的時候。
/// 收到登入成功的記號才算連上：在那之前的輸出都不當成目標的輸出，也不送出密碼以外的東西，不會變成在跳板主機上執行。
/// SSH.NET 沒有公開「開終端機並執行指令」，所以用反射開通道。
/// </summary>
sealed partial class JumpSsh : Stream
{
    const int Seconds = 30; // 每一步最多等多久
    static readonly Assembly Library = typeof(SshClient).Assembly;
    static readonly Type Channel = Library.GetType("Renci.SshNet.Channels.IChannel")!, Shell = Library.GetType("Renci.SshNet.Channels.IChannelSession")!;

    readonly object _channel;
    readonly BlockingCollection<byte[]> _received = [];
    readonly SshClient _jump;
    readonly Session _session;
    byte[] _rest = [];
    int _disposed;

    /// <summary>ssh 的結束代碼；255 是 ssh 自己的錯誤（連不上、中斷），null 是還沒結束或跳板主機斷線。</summary>
    public int? ExitCode { get; private set; }
    public bool IsOpen => !_received.IsAddingCompleted && _jump.IsConnected;

    /// <param name="command">在目標執行的指令；null = 開互動的終端機。</param>
    public static async Task<JumpSsh> OpenAsync(TunnelLease lease, TunnelProfile tunnel, ServerProfile p, string? password, Func<string, string, string, bool>? verifyHostKey,
                                                string? command, int cols, int rows, CancellationToken ct) => await Task.Run(() =>
    {
        string mark = "OMNIHOST-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        JumpSsh? shell = null;
        using var stop = ct.Register(() => shell?.Dispose());
        try
        {
            shell = new JumpSsh(lease.Ssh, Command(p, command, mark), cols, rows, interactive: command == null);
            ct.ThrowIfCancellationRequested();
            shell.Login(tunnel, p, password ?? "", verifyHostKey, mark, ct);
            return shell;
        }
        catch (Exception)
        {
            shell?.Dispose();
            ct.ThrowIfCancellationRequested();
            throw;
        }
    }, ct);

    static string Quote(string text) => "'" + text.Replace("'", "'\\''") + "'";

    /// <summary>
    /// 在跳板主機上執行的指令。登入成功後由 LocalCommand 印出記號；密碼只試一次，錯了由 OmniHost 重問。
    /// 不共用已開的連線（ControlPath），也不沿用設定檔裡的轉送。
    /// </summary>
    internal static string Command(ServerProfile p, string? command, string mark) =>
        $"exec ssh {(command == null ? "-tt -e none" : "-T")} -p {p.Port} -l {Quote(p.User)} -o NumberOfPasswordPrompts=1 -o StrictHostKeyChecking=ask -o ConnectTimeout=15 -o ServerAliveInterval=30" +
        $" -o ControlMaster=no -o ControlPath=none -o ClearAllForwardings=yes -o PermitLocalCommand=yes -o {Quote("LocalCommand=echo " + mark)} -- {Quote(p.Host)}" +
        (command == null ? "" : " " + Quote(command));

    JumpSsh(SshClient jump, string command, int cols, int rows, bool interactive)
    {
        _jump = jump;
        _session = (Session)typeof(BaseClient).GetProperty("Session", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(jump)!;
        _channel = Invoke(Library.GetType("Renci.SshNet.ISession")!, _session, "CreateChannelSession")!;
        On("DataReceived", e => Add((ArraySegment<byte>)Get(e, "Data")!));
        On("RequestReceived", e =>
        {
            if (Get(e, "Info") is { } info && info.GetType().Name == "ExitStatusRequestInfo") ExitCode = (int)(uint)Get(info, "ExitStatus")!;
        });
        On("Closed", _ => _received.CompleteAdding());
        _session.Disconnected += Lost;
        _session.ErrorOccured += Failed;
        // 執行指令用的通道不要讓跳板主機的終端機改動內容：不回顯、不解讀控制字元、不轉換換行
        var modes = new Dictionary<TerminalModes, uint>();
        if (!interactive)
            foreach (var mode in new[] { TerminalModes.ECHO, TerminalModes.ICANON, TerminalModes.ISIG, TerminalModes.IEXTEN, TerminalModes.OPOST, TerminalModes.ICRNL, TerminalModes.IXON }) modes[mode] = 0;
        try
        {
            Invoke(Shell, _channel, "Open");
            if (!(bool)Invoke(Shell, _channel, "SendPseudoTerminalRequest", "xterm-256color", (uint)cols, (uint)rows, 0u, 0u, modes)! ||
                !(bool)Invoke(Shell, _channel, "SendExecRequest", command)!)
                throw new SshException(L.T("跳板主機不允許執行 ssh"));
        }
        catch (Exception) { Dispose(); throw; }
    }

    static object? Invoke(Type type, object target, string method, params object[] args) =>
        type.GetMethods().First(m => m.Name == method && m.GetParameters().Length == args.Length).Invoke(target, BindingFlags.DoNotWrapExceptions, null, args, null);
    static object? Get(object from, string property) => from.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(from);

    void On(string name, Action<EventArgs> handler)
    {
        var e = Channel.GetEvent(name)!; // 事件的資料型別沒有公開，用基底型別接
        Action<object?, EventArgs> call = (_, args) => handler(args);
        e.AddEventHandler(_channel, Delegate.CreateDelegate(e.EventHandlerType!, call.Target, call.Method));
    }

    void Lost(object? sender, EventArgs e) => _received.CompleteAdding();
    void Failed(object? sender, ExceptionEventArgs e) => _received.CompleteAdding();
    void Add(ArraySegment<byte> data)
    {
        try { _received.Add(data.ToArray()); }
        catch (InvalidOperationException) { } // 剛好關掉了
    }

    // ── 登入 ─────────────

    /// <summary>回答 ssh 的問題（主機金鑰、密碼），直到收到登入成功的記號。</summary>
    void Login(TunnelProfile tunnel, ServerProfile p, string password, Func<string, string, string, bool>? verifyHostKey, string mark, CancellationToken ct)
    {
        var got = new MemoryStream();
        int answered = 0; // 已經回答過的位置，同一個問題不回答兩次
        bool sent = false;
        void Answer(string text, int upTo) { Write(Encoding.UTF8.GetBytes(text + "\n")); answered = upTo; }
        while (true)
        {
            if (!_received.TryTake(out var data, Seconds * 1000, ct))
            {
                string shown = Lines(got);
                if (_received.IsCompleted && shown.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)) throw new LoginFailedException(L.T("SSH 登入失敗，請確認帳號密碼或金鑰"));
                throw new IOException((_received.IsCompleted ? L.F($"從跳板主機「{tunnel.DisplayName}」執行 ssh，連不到 {p.Host}:{p.Port}：")
                                                             : L.F($"從跳板主機「{tunnel.DisplayName}」執行 ssh，等了 {Seconds} 秒還沒登入 {p.Host}:{p.Port}：")) +
                                      "\n" + (shown.Length > 0 ? shown : L.T("（沒有輸出）")));
            }
            got.Write(data);
            byte[] all = got.ToArray();
            int at = all.AsSpan().IndexOf(Encoding.ASCII.GetBytes(mark)), end = at < 0 ? -1 : Array.IndexOf(all, (byte)'\n', at);
            if (end >= 0) { _rest = all[(end + 1)..]; return; }

            string text = Encoding.UTF8.GetString(all, answered, all.Length - answered);
            string last = text[(text.LastIndexOf('\n') + 1)..].TrimEnd();
            if (last.Contains("(yes/no", StringComparison.Ordinal) && last.EndsWith('?'))
            {
                string finger = Fingerprint().Matches(text).LastOrDefault()?.Value.TrimEnd('.') ?? "";
                if (finger.Length == 0 || verifyHostKey?.Invoke(p.HostKeyName, SshLogin.Label(p, tunnel), finger) != true)
                {
                    Answer("no", all.Length);
                    throw new HostKeyRejectedException(L.T("未信任 SSH 主機金鑰，已中止連線（尚未送出帳密）"));
                }
                Answer("yes", all.Length);
            }
            else if (last.Contains("passphrase for key", StringComparison.OrdinalIgnoreCase) && last.EndsWith(':')) Answer("", all.Length); // 跳板主機上的金鑰有密語：跳過，改用密碼
            else if (Password().IsMatch(last))
            {
                if (sent) throw new LoginFailedException(L.T("SSH 登入失敗，請確認帳號密碼或金鑰")); // 又問一次：剛才那組不對，不重複嘗試以免帳號被鎖
                sent = true;
                Answer(password, all.Length);
            }
        }
    }

    [GeneratedRegex(@"SHA256:[A-Za-z0-9+/=.]+")] private static partial Regex Fingerprint();
    [GeneratedRegex(@"(password|密碼)[^:：]*[:：]$", RegexOptions.IgnoreCase)] private static partial Regex Password();

    /// <summary>ssh 顯示的最後幾行，說明失敗原因用。</summary>
    static string Lines(MemoryStream got) =>
        string.Join("\n", AiQuery.Clean(Encoding.UTF8.GetString(got.ToArray()).Replace('\r', '\n')).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(6));

    // ── 登入之後的收送 ─────────────

    /// <summary>等到有資料；結束時傳回 0。</summary>
    public override int Read(byte[] buffer, int offset, int count)
    {
        while (_rest.Length == 0)
        {
            try { _rest = _received.Take(); }
            catch (InvalidOperationException) { return 0; }
        }
        int n = Math.Min(count, _rest.Length);
        Array.Copy(_rest, 0, buffer, offset, n);
        _rest = _rest[n..];
        return n;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (!IsOpen) throw new IOException(L.T("連線已經中斷"));
        Invoke(Channel, _channel, "SendData", buffer[offset..(offset + count)]);
    }

    public void Resize(int cols, int rows) => Invoke(Shell, _channel, "SendWindowChangeRequest", (uint)cols, (uint)rows, 0u, 0u);

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _session.Disconnected -= Lost;
            _session.ErrorOccured -= Failed;
            _received.CompleteAdding();
            _ = Task.Run(() => { try { ((IDisposable)_channel).Dispose(); } catch (Exception) { } }); // 會等伺服器回應，不要卡住畫面
        }
        base.Dispose(disposing);
    }

    public override void Flush() { }
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>
/// 經由跳板主機的 ssh 在目標執行指令。第一次用到時才登入目標，之後都用同一個登入，一次執行一個；
/// 逾時或停止就關掉，下次再重新登入。登入被拒絕過就不再試，免得帳號被鎖。
/// </summary>
sealed class JumpCommands(SshClient jump, Func<string, CancellationToken, Task<JumpSsh>> open) : RemoteCommands
{
    readonly SemaphoreSlim _one = new(1, 1);
    readonly string _nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
    JumpSsh? _shell;
    Exception? _refused;
    int _count;
    volatile bool _disposed;

    public override bool IsConnected => !_disposed && jump.IsConnected;

    public override async Task<Result> RunAsync(string command, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_refused != null) throw _refused;
            if (_shell is not { IsOpen: true })
            {
                _shell?.Dispose();
                _shell = null;
                try { _shell = await open("exec /bin/sh", ct); }
                catch (Exception e) when (e is LoginFailedException or HostKeyRejectedException) { _refused = e; throw; }
            }
            var shell = _shell;
            if (_disposed) { shell.Dispose(); throw new ObjectDisposedException(nameof(JumpCommands)); }
            string id = $"{++_count}-{_nonce}";
            try { return await Task.Run(() => Exchange(shell, command, id, ct), ct); }
            catch (Exception)
            {
                shell.Dispose(); // 結果可能還在路上：這個登入不能再用
                _shell = null;
                ct.ThrowIfCancellationRequested();
                throw;
            }
        }
        finally { _one.Release(); }
    }

    /// <summary>還沒登入目標時，多給登入的時間。</summary>
    public override Result Run(string command, int seconds) => base.Run(command, _shell is { IsOpen: true } ? seconds : seconds + 15);

    /// <summary>
    /// 送給目標 /bin/sh 的內容：用使用者的 shell 執行指令，輸出、錯誤輸出與結束代碼之間放記號。
    /// 記號拆成兩段寫，就算終端機把送出的內容顯示回來也不會看錯。
    /// </summary>
    internal static string Script(string command, string id) =>
        $"printf 'omni%s\\n' 'out-{id}'\n" +
        $"{{ e=$(\"${{SHELL:-/bin/sh}}\" -c '{command.Replace("'", "'\\''")}' </dev/null 2>&1 >&3 3>&-); r=$?; }} 3>&1\n" +
        $"printf '\\nomni%s\\n%s\\nomni%s %s\\n' 'err-{id}' \"$e\" 'end-{id}' \"$r\"\n";

    static Result Exchange(JumpSsh shell, string command, string id, CancellationToken ct)
    {
        using var stop = ct.Register(shell.Dispose);
        shell.Write(Encoding.UTF8.GetBytes(Script(command, id)));
        byte[] start = Encoding.ASCII.GetBytes($"omniout-{id}\n"), middle = Encoding.ASCII.GetBytes($"\nomnierr-{id}\n"), end = Encoding.ASCII.GetBytes($"\nomniend-{id} ");
        var got = new MemoryStream();
        var buffer = new byte[32768];
        while (true)
        {
            int n = shell.Read(buffer, 0, buffer.Length);
            if (n == 0)
            {
                ct.ThrowIfCancellationRequested();
                throw new IOException(L.T("與伺服器的連線中斷了"));
            }
            got.Write(buffer, 0, n);
            var all = got.GetBuffer().AsSpan(0, (int)got.Length);
            if (all[^1] != '\n') continue;
            int c = all.LastIndexOf(end), a = c < 0 ? -1 : all.IndexOf(start), b = a < 0 ? -1 : all[..(c + 1)].LastIndexOf(middle);
            if (b < 0) continue;
            a += start.Length;
            int from = b + middle.Length;
            // 沒有輸出時，中間記號前面的換行就是開始記號後面那個
            return new(Encoding.UTF8.GetString(all[a..Math.Max(a, b)]), Encoding.UTF8.GetString(all[from..Math.Max(from, c)]),
                       int.TryParse(Encoding.ASCII.GetString(all[(c + end.Length)..]).Trim(), out int exit) ? exit : null);
        }
    }

    public override void Dispose()
    {
        _disposed = true;
        _shell?.Dispose();
    }
}
