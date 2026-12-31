using System.IO;

/// <summary>測試用的 SFTP（第 3 版）：檔案都在記憶體裡，不碰磁碟。DropAfter 可以讓連線在傳到一半時斷掉。</summary>
sealed class MiniSftp(Action<byte[]> send)
{
    public sealed class Node { public bool Dir; public byte[] Data = []; public int Mode = 0b110_100_100; public uint Time = 1_700_000_000; /* 連結指到哪裡 */ public string? Link; }
    public static readonly SortedDictionary<string, Node> Files = new(StringComparer.Ordinal) { ["/"] = new() { Dir = true }, ["/home"] = new() { Dir = true, Mode = 0b111_101_101 } };
    /// <summary>再讀寫這麼多位元組就斷線（負數 = 不斷）。</summary>
    public static long DropAfter = -1;
    public static long Written, ReadBytes;
    /// <summary>寫到 6 MB 就停住，讓測試在傳到一半時取消。</summary>
    public static volatile bool Hold;
    /// <summary>這個路徑不能刪除（沒有權限）。</summary>
    public static volatile string Locked = "";
    /// <summary>這個路徑寫不進去（磁碟滿了）：開檔時已經清空，寫入才失敗。</summary>
    public static volatile string Full = "";
    /// <summary>這個資料夾不能列出內容（沒有權限）。</summary>
    public static volatile string Denied = "";

    /// <summary>不讓人改修改時間（不是檔案的擁有者）。</summary>
    public static volatile bool FixedTime;

    readonly Dictionary<string, string> _handles = [];
    readonly HashSet<string> _listed = [];
    byte[] _buffer = [];
    int _next;

    public void Feed(byte[] data)
    {
        _buffer = [.. _buffer, .. data];
        while (_buffer.Length >= 4)
        {
            int len = (int)new MiniSsh.R(_buffer).U();
            if (_buffer.Length < 4 + len) return;
            var packet = _buffer[4..(4 + len)];
            _buffer = _buffer[(4 + len)..];
            lock (Files) Handle(packet);
        }
    }

    void Reply(MiniSsh.W w) => send(new MiniSsh.W().S(w.A).A);
    void Status(uint id, uint code) => Reply(new MiniSsh.W().B(101).U(id).U(code).S(code == 0 ? "OK" : "error").S(""));
    static MiniSsh.W Attrs(MiniSsh.W w, Node n) => w.U(1 | 2 | 4 | 8).U(0).U((uint)n.Data.Length).U(0).U(0).U((uint)(n.Mode | (n.Link != null ? 0xA000 : n.Dir ? 0x4000 : 0x8000))).U(n.Time).U(n.Time);
    static MiniSsh.W Name(MiniSsh.W w, string name, Node n) => Attrs(w.S(name).S(name), n);

    static void Count(long bytes)
    {
        if (DropAfter < 0) return;
        if ((DropAfter -= bytes) < 0) { DropAfter = -1; throw new IOException("測試斷線"); }
    }

    static void Apply(Node n, MiniSsh.R r)
    {
        uint flags = r.U();
        if ((flags & 1) != 0) { r.U(); r.U(); }
        if ((flags & 2) != 0) { r.U(); r.U(); }
        if ((flags & 4) != 0) n.Mode = (int)(r.U() & 0xFFF);
        if ((flags & 8) != 0) { r.U(); n.Time = r.U(); }
    }

    void Handle(byte[] packet)
    {
        var r = new MiniSsh.R(packet[1..]);
        if (packet[0] == 1) { Reply(new MiniSsh.W().B(2).U(3)); return; }
        uint id = r.U();
        string arg = r.T();
        string path = packet[0] is 4 or 5 or 6 or 8 or 10 or 12 ? _handles.GetValueOrDefault(arg, "") : arg == "." ? "/home" : arg;
        if (packet[0] is 3 or 16 or 17 && Files.GetValueOrDefault(path)?.Link is { } target) path = target; // 和真的伺服器一樣，realpath、stat 和開檔會跟著連結走
        Files.TryGetValue(path, out var node);
        switch (packet[0])
        {
            case 16: Reply(Name(new MiniSsh.W().B(104).U(id).U(1), path, node ?? new Node())); return;
            case 14: Files[path] = new Node { Dir = true, Mode = 0b111_101_101 }; Status(id, 0); return;
            case 3:
                uint flags = r.U();
                if (node == null && (flags & 8) != 0) node = Files[path] = new Node();
                if (node == null) break;
                if ((flags & 16) != 0) node.Data = [];
                Open(id, path);
                return;
            case 4: _handles.Remove(arg); _listed.Remove(arg); Status(id, 0); return;
        }
        if (node == null) { Status(id, 2); return; }
        switch (packet[0])
        {
            case 7 or 8 or 17: Reply(Attrs(new MiniSsh.W().B(105).U(id), node)); break;
            case 9 or 10 when FixedTime: Status(id, 3); break;
            case 9 or 10: Apply(node, r); Status(id, 0); break;
            case 11 when path == Denied: Status(id, 3); break;
            case 11: Open(id, path); break;
            case 12:
                if (!_listed.Add(arg)) { Status(id, 1); break; }
                string prefix = path == "/" ? "/" : path + "/";
                var list = Files.Where(f => f.Key.Length > prefix.Length && f.Key.StartsWith(prefix, StringComparison.Ordinal) && !f.Key[prefix.Length..].Contains('/')).ToList();
                var w = new MiniSsh.W().B(104).U(id).U((uint)list.Count);
                foreach (var (key, value) in list) Name(w, key[prefix.Length..], value);
                Reply(w);
                break;
            case 5:
                r.U(); int from = (int)r.U(), count = (int)r.U();
                if (from >= node.Data.Length) { Status(id, 1); break; }
                count = Math.Min(Math.Min(count, 32000), node.Data.Length - from);
                Count(count); ReadBytes += count;
                Reply(new MiniSsh.W().B(103).U(id).S(node.Data[from..(from + count)]));
                break;
            case 6 when path == Full: Status(id, 4); break;
            case 6:
                r.U(); int at = (int)r.U(); var data = r.S();
                Count(data.Length); Written += data.Length;
                while (Hold && at > 6 << 20) Monitor.Wait(Files, 10); // 停住時把 Files 的鎖讓出來，不然畫面執行緒看檔案時會互相等
                if (node.Data.Length < at + data.Length) Array.Resize(ref node.Data, at + data.Length);
                data.CopyTo(node.Data, at);
                node.Time = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                Status(id, 0);
                break;
            case 13 or 15 when path == Locked: Status(id, 3); break;
            case 15 when Files.Keys.Any(k => k.StartsWith(path + "/", StringComparison.Ordinal)): Status(id, 4); break; // 裡面還有東西的資料夾不能刪
            case 13 or 15: Files.Remove(path); Status(id, 0); break;
            default: Status(id, 8); break;
        }
    }

    void Open(uint id, string path)
    {
        string handle = "h" + ++_next;
        _handles[handle] = path;
        Reply(new MiniSsh.W().B(102).U(id).S(handle));
    }
}
