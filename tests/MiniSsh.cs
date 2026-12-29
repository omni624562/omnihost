using System.Buffers.Binary; using System.IO; using System.Net; using System.Net.Sockets; using System.Security.Cryptography; using System.Text; using OmniHost;
// 測試用：只聽 127.0.0.1、任何帳密都接受的最小 SSH 伺服器；shell 只會回應，不執行任何指令。
// 收到的輸入記在 Typed，讓測試確認終端機實際送出了什麼。
// 另外執行的指令（exec，例如查主機狀態）不會真的執行：回應由測試用 Exec 指定，沒指定就當作找不到指令。
sealed class MiniSsh(TcpClient tcp, ECDsa hostKey)
{
    readonly NetworkStream _s = tcp.GetStream(); Ctr? _in, _out; byte[] _macIn = [], _macOut = []; uint _seqIn, _seqOut; uint _peer, _next; readonly Dictionary<uint, uint> _channels = []; string _line = "";
    public static Func<string, string?>? Exec; public static int ExecCount, ShellCount, PtyRows, WindowChanges;
    // Port 轉送：本機轉送與 SOCKS 開的通道稍後（像真的服務，不和「通道已開」同時到）回「主機:Port」，再照樣回傳收到的資料；遠端轉送由測試呼叫 OpenRemote 假裝有人連進來
    /// <summary>持續回報的指令（HostStatus.Watch）：每隔 WatchPace 問一次 Exec，看得懂才接著回報，像真的 sh 迴圈；通道關閉就停。WatchStarts 是開始了幾次，Watching 是還在跑幾個。</summary>
    public static int WatchStarts, Watching; public static TimeSpan WatchPace = TimeSpan.FromMilliseconds(300); readonly HashSet<uint> _closed = [];
    void Watch(uint own, uint chan, string command) => _ = Task.Run(async () =>
    {
        Interlocked.Increment(ref WatchStarts); Interlocked.Increment(ref Watching);
        try
        {
            while (true)
            {
                lock (_closed) if (_closed.Contains(own)) return;
                Interlocked.Increment(ref ExecCount); var result = Exec?.Invoke(command);
                if (result?.Contains("cpu ") != true) { if (result != null) Put(chan, result); End(chan, 127); return; }
                Put(chan, result + HostStatus.End + "\n"); await Task.Delay(WatchPace);
            }
        }
        catch (IOException) { } catch (ObjectDisposedException) { } finally { Interlocked.Decrement(ref Watching); }
    });
    public static uint RefusePort; public static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, (MiniSsh Server, string Address)> RemoteForwards = []; public static volatile string RemoteGot = "";
    readonly HashSet<uint> _echo = [], _remote = []; readonly Dictionary<uint, MiniSftp> _sftp = [];
    /// <summary>當跳板主機用：對要連的「主機:Port」回應拒絕的代碼與說明（代碼 0 = 完全不回應）；Relay 指定時真的轉接到 127.0.0.1 的那個 Port。</summary>
    public static Func<string, (uint Code, string Text)?>? Refuse; public static bool Relay; readonly Dictionary<uint, NetworkStream> _relay = [];
    /// <summary>當跳板主機用：在上面執行 ssh 時連到的假目標（主機 → 目標）。像真的 ssh 一樣詢問主機金鑰與密碼，登入後在目標執行指令。</summary>
    public sealed class Target
    {
        public string Password = "x", Fingerprint = "SHA256:TargetKeyAAAA"; public bool Known; public string? Fail; public int Logins, Prompts;
        public Func<string, string?>? Exec; public readonly System.Collections.Concurrent.ConcurrentQueue<string> Commands = [];
    }
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Target> Targets = [];
    sealed class Nested { public required Target To; public required string Host, Mark; public bool Shell; public int Step; public string Got = ""; }
    readonly Dictionary<uint, Nested> _nested = []; bool _nestedShell;
    void End(uint chan, uint code) { Send(new W().B(98).U(chan).S("exit-status").B(0).U(code).A); Send(new W().B(96).U(chan).A); Send(new W().B(97).U(chan).A); }
    void Put(uint chan, string text) { foreach (var part in Encoding.UTF8.GetBytes(text).Chunk(7)) Send(new W().B(94).U(chan).S(part).A); } // 切碎：收的那一端不能假設一次收完
    void StartSsh(uint own, uint chan, string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text, "^exec ssh (-tt|-T) .*echo (OMNIHOST-[0-9A-F]+)' -- '([^']+)'"); var host = m.Groups[3].Value;
        var n = _nested[own] = new Nested { To = Targets[host], Host = host, Mark = m.Groups[2].Value, Shell = m.Groups[1].Value == "-tt" };
        if (n.To.Fail is { } why) { Put(chan, why + "\r\n"); End(chan, 255); return; }
        if (n.To.Known) { n.Step = 1; AskPassword(n, chan); }
        else Put(chan, $"The authenticity of host '{host} ({host})' can't be established.\r\nED25519 key fingerprint is {n.To.Fingerprint}.\r\nThis key is not known by any other names.\r\nAre you sure you want to continue connecting (yes/no/[fingerprint])? ");
    }
    void AskPassword(Nested n, uint chan) { Interlocked.Increment(ref n.To.Prompts); Put(chan, $"Authorized use only. password: see admin\r\nu@{n.Host}'s password: "); }
    /// <summary>收到給假目標的輸入；true = 已經處理。</summary>
    bool FeedSsh(uint own, uint chan, string text)
    {
        if (!_nested.TryGetValue(own, out var n) || n.Step == 3) return false;
        n.Got += text;
        if (n.Step < 2)
        {
            if (n.Got.IndexOf('\n') is < 0 and var _) return true;
            var line = n.Got[..n.Got.IndexOf('\n')]; n.Got = "";
            if (n.Step == 0) { if (line == "yes") { n.To.Known = true; n.Step = 1; AskPassword(n, chan); } else { Put(chan, "Host key verification failed.\r\n"); End(chan, 255); } return true; }
            if (line != n.To.Password) { Put(chan, $"\r\nu@{n.Host}: Permission denied (publickey,password).\r\n"); End(chan, 255); return true; }
            Interlocked.Increment(ref n.To.Logins); Put(chan, "\r\n" + n.Mark + "\r\n"); n.Step = n.Shell ? 3 : 2;
            if (n.Shell) { Interlocked.Increment(ref ShellCount); _peer = chan; _nestedShell = true; Data("Target-MOTD\r\nu@target:~$ "); }
            return true;
        }
        var m = System.Text.RegularExpressions.Regex.Match(n.Got, @"'out-([^']+)'\n.* -c '(.*)' </dev/null .*'end-\1' ""\$r""\n$", System.Text.RegularExpressions.RegexOptions.Singleline);
        if (!m.Success) return true;
        n.Got = ""; var (id, command) = (m.Groups[1].Value, m.Groups[2].Value.Replace("'\\''", "'")); n.To.Commands.Enqueue(command);
        _ = Task.Run(() => { try { var result = n.To.Exec?.Invoke(command); Put(chan, $"omniout-{id}\n{result}\nomnierr-{id}\n{(result == null ? "not found" : "")}\nomniend-{id} {(result == null ? 127 : 0)}\n"); } catch (IOException) { } catch (ObjectDisposedException) { } });
        return true;
    }
    public static void OpenRemote(uint port) { var (s, address) = RemoteForwards[port]; uint local = s._next++; lock (s._remote) s._remote.Add(local); s.Send(new W().B(90).S("forwarded-tcpip").U(local).U(1 << 20).U(32768).S(address).U(port).S("127.0.0.1").U(1).A); }
    /// <summary>（帳號, 密碼）→ 能不能登入；沒指定就全部接受。</summary>
    public static Func<string, string, bool>? Accept;
    /// <summary>最後一次登入用的方式（password、publickey）。</summary>
    public static volatile string LastMethod = "";
    public static readonly StringBuilder Typed = new();
    public static string TypedText { get { lock (Typed) return Typed.ToString(); } }
    /// <summary>在 127.0.0.1 找一個空的 Port 開始聽，回傳 Port。</summary>
    public static int Start(Action<string> log)
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256); var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); int port = ((IPEndPoint)l.LocalEndpoint).Port;
        _ = Task.Run(async () => { while (true) { var c = await l.AcceptTcpClientAsync(); _ = Task.Run(() => { try { new MiniSsh(c, key).Serve(); } catch (Exception e) { if (e is not (IOException or ObjectDisposedException or EndOfStreamException)) log("SSHD " + e); } c.Close(); }); } });
        return port;
    }
    sealed class Ctr(byte[] key, byte[] iv)
    {
        readonly Aes _a = New(key); readonly byte[] _c = iv, _k = new byte[16]; int _p = 16;
        static Aes New(byte[] k) { var a = Aes.Create(); a.Key = k; return a; }
        public void Do(Span<byte> d) { for (int i = 0; i < d.Length; i++) { if (_p == 16) { _a.EncryptEcb(_c, _k, PaddingMode.None); for (int j = 15; j >= 0 && ++_c[j] == 0; j--) { } _p = 0; } d[i] ^= _k[_p++]; } }
    }
    internal sealed class W { public readonly MemoryStream M = new(); public W B(byte b) { M.WriteByte(b); return this; } public W U(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); M.Write(b); return this; }
        public W Raw(byte[] b) { M.Write(b); return this; } public W S(byte[] b) => U((uint)b.Length).Raw(b); public W S(string s) => S(Encoding.UTF8.GetBytes(s));
        public W Mp(byte[] b) { b = b.SkipWhile(x => x == 0).ToArray(); if (b.Length > 0 && b[0] >= 0x80) b = [0, .. b]; return S(b); } public byte[] A => M.ToArray(); }
    internal sealed class R(byte[] d) { int _p; public byte B() => d[_p++]; public uint U() { var v = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(_p)); _p += 4; return v; } public byte[] S() { int n = (int)U(); var r = d[_p..(_p + n)]; _p += n; return r; } public string T() => Encoding.UTF8.GetString(S()); }
    void Send(byte[] p)
    {
        lock (_s) { int bs = _out == null ? 8 : 16, pad = bs - (5 + p.Length) % bs; if (pad < 4) pad += bs;
            var k = new W().U((uint)(1 + p.Length + pad)).B((byte)pad).Raw(p).Raw(new byte[pad]).A; byte[] mac = [];
            if (_out != null) { mac = HMACSHA256.HashData(_macOut, new W().U(_seqOut).Raw(k).A); _out.Do(k); } _seqOut++; _s.Write([.. k, .. mac]); }
    }
    byte[] Read()
    {
        int bs = _in == null ? 8 : 16; var h = new byte[bs]; _s.ReadExactly(h); _in?.Do(h); int len = (int)BinaryPrimitives.ReadUInt32BigEndian(h);
        var rest = new byte[len + 4 - bs]; _s.ReadExactly(rest); _in?.Do(rest); if (_in != null) { var m = new byte[32]; _s.ReadExactly(m); if (!m.SequenceEqual(HMACSHA256.HashData(_macIn, new W().U(_seqIn).Raw(h).Raw(rest).A))) throw new Exception("bad mac"); }
        _seqIn++; byte[] all = [.. h, .. rest]; return all[5..(4 + len - all[4])];
    }
    void Serve()
    {
        const string vs = "SSH-2.0-MiniTest"; _s.Write(Encoding.ASCII.GetBytes(vs + "\r\n")); var sb = new StringBuilder(); int ch; while ((ch = _s.ReadByte()) != '\n') { if (ch < 0) return; sb.Append((char)ch); } string vc = sb.ToString().TrimEnd('\r');
        var ks = new W().B(20).Raw(RandomNumberGenerator.GetBytes(16)); foreach (var n in new[] { "ecdh-sha2-nistp256", "ecdsa-sha2-nistp256", "aes128-ctr", "aes128-ctr", "hmac-sha2-256", "hmac-sha2-256", "none", "none", "", "" }) ks.S(n); byte[] iS = ks.B(0).U(0).A; Send(iS);
        byte[] iC = Read(); while (iC[0] != 20) iC = Read(); byte[] m; do m = Read(); while (m[0] != 30); var qc = new R(m[1..]).S();
        using var ec = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256); var pub = ec.ExportParameters(false).Q; byte[] qs = [4, .. pub.X!, .. pub.Y!];
        using var peer = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = qc[1..33], Y = qc[33..65] } }); var k = ec.DeriveRawSecretAgreement(peer.PublicKey);
        var hp = hostKey.ExportParameters(false).Q; byte[] hk = new W().S("ecdsa-sha2-nistp256").S("nistp256").S([4, .. hp.X!, .. hp.Y!]).A;
        var H = SHA256.HashData(new W().S(vc).S(vs).S(iC).S(iS).S(hk).S(qc).S(qs).Mp(k).A); var sg = hostKey.SignData(H, HashAlgorithmName.SHA256);
        Send(new W().B(31).S(hk).S(qs).S(new W().S("ecdsa-sha2-nistp256").S(new W().Mp(sg[..32]).Mp(sg[32..]).A).A).A); Send([21]); do m = Read(); while (m[0] != 21);
        byte[] K(char c) => SHA256.HashData(new W().Mp(k).Raw(H).B((byte)c).Raw(H).A);
        _out = new Ctr(K('D')[..16], K('B')[..16]); _macOut = K('F'); _in = new Ctr(K('C')[..16], K('A')[..16]); _macIn = K('E');
        while (true)
        {
            m = Read(); var r = new R(m[1..]);
            switch (m[0])
            {
                case 1: return;
                case 5: Send(new W().B(6).S(r.S()).A); break;
                case 50: { var user = r.T(); r.S(); var method = r.T(); if (method != "none") LastMethod = method; if (method == "password" && Accept != null) { r.B(); var ok = Accept(user, r.T()); Send(ok ? [52] : new W().B(51).S("password").B(0).A); break; }  if (method == "none") Send(new W().B(51).S("password,publickey").B(0).A); else if (Accept != null) Send(new W().B(51).S("password").B(0).A); else Send([52]); break; }
                case 80: { var name = r.T(); bool want = r.B() != 0; bool ok = false; if (name == "tcpip-forward") { var address = r.T(); uint port = r.U(); if (ok = port != RefusePort) RemoteForwards[port] = (this, address); } if (want) Send([(byte)(ok ? 81 : 82)]); break; }
                case 90: { var type = r.T(); uint chan = r.U(), local = _next++; _channels[local] = chan; r.U(); r.U(); bool direct = type == "direct-tcpip"; string to = direct ? r.T() : ""; uint toPort = direct ? r.U() : 0;
                    if (direct && Refuse?.Invoke($"{to}:{toPort}") is { } no) { if (no.Code != 0) Send(new W().B(92).U(chan).U(no.Code).S(no.Text).S("").A); break; }
                    if (direct && Relay)
                    {
                        var far = new TcpClient("127.0.0.1", (int)toPort).GetStream(); _relay[local] = far; Send(new W().B(91).U(chan).U(local).U(1 << 20).U(32768).A);
                        _ = Task.Run(() => { var b = new byte[16384]; try { while (far.Read(b) is > 0 and int n) Send(new W().B(94).U(chan).S(b[..n]).A); Send(new W().B(97).U(chan).A); } catch (IOException) { } catch (ObjectDisposedException) { } }); break;
                    }
                    Send(new W().B(91).U(chan).U(local).U(1 << 20).U(32768).A);
                    if (direct) { _echo.Add(local); var target = $"{to}:{toPort}\n"; _ = Task.Delay(100).ContinueWith(_ => Send(new W().B(94).U(chan).S(target).A)); } break; }
                case 91: { uint local = r.U(), chan = r.U(); _channels[local] = chan; Send(new W().B(94).U(chan).S("PING\n").A); break; }
                case 92: r.U(); RemoteGot = "拒絕"; break;
                case 96: case 97: { uint local = r.U(); if (m[0] == 97) lock (_closed) _closed.Add(local); if (m[0] == 97 && _relay.Remove(local, out var end)) { end.Close(); break; } bool mine; lock (_remote) mine = _echo.Contains(local) || _remote.Contains(local); if (mine && m[0] == 97) Send(new W().B(97).U(_channels[local]).A); break; }
                case 98: { uint own = r.U(), chan = _channels[own]; var kind = r.T(); if (r.B() != 0) Send(new W().B(99).U(chan).A);
                    if (kind == "shell") { Interlocked.Increment(ref ShellCount); _peer = chan; Data("Welcome-MOTD\r\n\x1b[32mt@mini\x1b[0m:~$ "); }
                    else if (kind == "pty-req") { r.S(); r.U(); PtyRows = (int)r.U(); WindowChanges = 0; } // 終端機一開始的列數；之後改大小的次數從這裡算起
                    else if (kind == "window-change") Interlocked.Increment(ref WindowChanges);
                    else if (kind == "subsystem") _sftp[own] = new MiniSftp(d => { foreach (var part in d.Chunk(32000)) Send(new W().B(94).U(chan).S(part).A); });
                    else if (kind == "exec" && new R(m[1..]) is var peek && Peek(peek) is var run && run.StartsWith("exec ssh ")) StartSsh(own, chan, run);
                    else if (kind == "exec" && Peek(new R(m[1..])) == HostStatus.Watch) Watch(own, chan, HostStatus.Watch);
                    else if (kind == "exec") { Interlocked.Increment(ref ExecCount); string? result = Exec?.Invoke(r.T()); if (result != null) Send(new W().B(94).U(chan).S(result).A);
                        Send(new W().B(98).U(chan).S("exit-status").B(0).U(result != null ? 0u : 127u).A); Send(new W().B(96).U(chan).A); Send(new W().B(97).U(chan).A); }
                    break; }
                case 94: uint on = r.U(); if (_relay.TryGetValue(on, out var relay)) { var d = r.S(); relay.Write(d); Send(new W().B(93).U(_channels[on]).U((uint)d.Length).A); break; } if (_sftp.TryGetValue(on, out var sftp)) { var d = r.S(); Send(new W().B(93).U(_channels[on]).U((uint)d.Length).A); sftp.Feed(d); break; } if (_echo.Contains(on)) { Send(new W().B(94).U(_channels[on]).S(r.S()).A); break; } bool back; lock (_remote) back = _remote.Contains(on); if (back) { RemoteGot += r.T(); break; }
                    var typed = r.T(); if (FeedSsh(on, _channels[on], typed)) break; lock (Typed) Typed.Append(typed); foreach (char c in typed) { if (c != '\r') { _line += c; Data(c.ToString()); continue; } var line = _line; _line = "";
                        if (line.StartsWith("flood ")) { int kb = int.Parse(line[6..]); _ = Task.Run(() => { try { for (int i = 0; i < kb / 32; i++) Data(Flood); Data("flood-end\r\nt@mini:~$ "); } catch (IOException) { } catch (ObjectDisposedException) { } }); } else if (line == "exit") { Data("\r\nlogout\r\n"); if (_nestedShell) { End(_peer, 0); continue; } Send(new W().B(96).U(_peer).A); Send(new W().B(97).U(_peer).A); } else Data($"\r\n\x1b[1mreply:{line}\x1b[0m\r\nt@mini:~$ "); } break;
            }
        }
    }
    /// <summary>flood N：送出 N KB 的輸出，每段 32 KB、320 行。</summary>
    static readonly string Flood = string.Concat(Enumerable.Repeat(new string('x', 100) + "\r\n", 320));
    static string Peek(R r) { r.U(); r.S(); r.B(); return r.T(); }
    void Data(string s) => Send(new W().B(94).U(_peer).S(s).A);
}
