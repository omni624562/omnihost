using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OmniHost;

/// <summary>
/// 最精簡的 RFB 3.8 client：VeNCrypt X509Plain（TLS + 帳密）登入、Raw 編碼、滑鼠鍵盤輸入。
/// </summary>
public sealed class RfbClient : IDisposable
{
    const byte SecVeNCrypt = 19;
    const uint SubX509Plain = 262;
    const byte EncZrle = 16;
    const int EncTight = 7;
    const int EncJpegQuality = -24; // JPEG 品質等級 8（-32 = 0 … -23 = 9）

    // Tight 有 4 條各自獨立、跨整條連線延續的 zlib 串流
    readonly FeedStream?[] _tightFeed = new FeedStream?[4];
    readonly Stream?[] _tightZlib = new Stream?[4];

    /// <summary>true：優先 Tight（含 JPEG）；false：優先 ZRLE。</summary>
    public bool PreferTight { get; init; }
    const int EncDesktopSize = -223;
    const int EncExtendedDesktopSize = -308;
    const int EncExtendedClipboard = unchecked((int)0xC0A1E5CE);

    // Extended Clipboard 旗標：低位元是格式，高位元是動作
    const uint ClipText = 1;
    const uint ClipCaps = 1u << 24, ClipRequest = 1u << 25, ClipPeek = 1u << 26, ClipNotify = 1u << 27, ClipProvide = 1u << 28;

    bool _extClipboard;          // 伺服器支援 Extended Clipboard（UTF-8）
    uint _serverClipActions;     // 伺服器宣告支援的動作
    volatile string? _localClipboard;

    // 大小都是伺服器說了算，超過合理的範圍就不收，免得被塞爆記憶體
    const int MaxPixels = 64 * 1024 * 1024, MaxClipboard = 10 * 1024 * 1024, MaxText = 64 * 1024; // 8K 螢幕約 33M 像素
    static IOException TooBig() => new(L.T("伺服器傳來的資料大小不合理，已中斷連線"));
    static void CheckSize(int w, int h) { if ((long)w * h > MaxPixels) throw TooBig(); }

    TcpClient? _tcp;
    SslStream? _ssl;
    readonly object _writeLock = new();

    // ZRLE 整條連線共用同一個 zlib 串流
    readonly FeedStream _zFeed = new();
    Stream? _zrle;
    int _lastEncoding = -1;

    /// <summary>伺服器改用不同編碼時觸發（"ZRLE" 或 "Raw"）。在背景執行緒觸發。</summary>
    public event Action<string>? EncodingChanged;

    /// <summary>伺服器桌面解析度改變時觸發（新寬、新高）。在背景執行緒觸發，之後的畫面以新尺寸傳送。</summary>
    public event Action<int, int>? DesktopResized;
    public event Action<int>? ResizeRejected; // 參數為伺服器回報的狀態碼
    public event Action? ResizeSupported;
    public bool CanResize { get; private set; }
    uint _screenId, _screenFlags;

    /// <summary>收到伺服器剪貼簿文字（已轉成 CRLF 換行）。在背景執行緒觸發。</summary>
    public event Action<string>? ClipboardReceived;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public string DesktopName { get; private set; } = "";

    /// <summary>收到一塊畫面：x, y, 寬, 高, BGRX 像素資料。在背景執行緒觸發。</summary>
    /// <summary>一次 FramebufferUpdate 的所有區塊（BGRX 像素），依伺服器送出的順序。</summary>
    public event Action<IReadOnlyList<RectUpdate>>? UpdateReceived;
    public readonly record struct RectUpdate(int X, int Y, int W, int H, byte[] Pixels);

    /// <summary>傳入伺服器憑證的 SHA-256 指紋，回傳 true 表示信任。</summary>
    public Func<string, bool>? VerifyCertificate { get; init; }

    public async Task ConnectAsync(string host, int port, string user, string password, CancellationToken ct)
    {
        _tcp = new TcpClient { NoDelay = true };
        await _tcp.ConnectAsync(host, port, ct);
        Stream s = _tcp.GetStream();

        // 1. 協定版本
        var ver = await ReadAsync(s, 12, ct);
        if (!Encoding.ASCII.GetString(ver).StartsWith("RFB "))
            throw new IOException(L.T("對方不是 VNC 伺服器"));
        await s.WriteAsync(Encoding.ASCII.GetBytes("RFB 003.008\n"), ct);

        // 2. 安全類型
        int count = (await ReadAsync(s, 1, ct))[0];
        if (count == 0)
            throw new IOException(L.T("伺服器拒絕連線：") + await ReadReasonAsync(s, ct));
        var types = await ReadAsync(s, count, ct);
        if (Array.IndexOf(types, SecVeNCrypt) < 0)
            throw new IOException(L.F($"OmniHost 不支援這台 VNC 伺服器的登入方式（只支援 Raspberry Pi 內建或 RealVNC 這類用系統帳號登入的 VNC）。伺服器提供的類型：{string.Join(", ", types)}"));
        await s.WriteAsync(new[] { SecVeNCrypt }, ct);

        // 3. VeNCrypt 0.2 協商，選 X509Plain
        await ReadAsync(s, 2, ct);
        await s.WriteAsync(new byte[] { 0, 2 }, ct);
        if ((await ReadAsync(s, 1, ct))[0] != 0)
            throw new IOException(L.T("OmniHost 不支援這台 VNC 伺服器的登入方式（VeNCrypt 版本不相容）"));
        int subCount = (await ReadAsync(s, 1, ct))[0];
        var subs = await ReadAsync(s, subCount * 4, ct);
        bool hasX509Plain = false;
        for (int i = 0; i < subCount; i++)
            if (BinaryPrimitives.ReadUInt32BigEndian(subs.AsSpan(i * 4)) == SubX509Plain) hasX509Plain = true;
        if (!hasX509Plain)
            throw new IOException(L.T("OmniHost 不支援這台 VNC 伺服器的登入方式（需要 VeNCrypt X509Plain，也就是用系統帳號登入）"));
        var sel = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(sel, SubX509Plain);
        await s.WriteAsync(sel, ct);
        if ((await ReadAsync(s, 1, ct))[0] != 1)
            throw new IOException(L.T("伺服器拒絕 X509Plain"));

        // 4. TLS 握手，以指紋比對（pinning）決定是否信任憑證
        _ssl = new SslStream(new ActivityStream(s, this), false, (_, cert, _, _) =>
            cert != null && VerifyCertificate?.Invoke(Fingerprint(cert)) == true);
        try
        {
            await _ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, ct);
        }
        catch (AuthenticationException)
        {
            throw new IOException(L.T("未信任伺服器憑證，已中止連線（尚未送出帳密）"));
        }

        // 5. Plain 驗證：帳號長度、密碼長度、帳號、密碼
        var u = Encoding.UTF8.GetBytes(user);
        var p = Encoding.UTF8.GetBytes(password);
        var auth = new byte[8 + u.Length + p.Length];
        BinaryPrimitives.WriteUInt32BigEndian(auth, (uint)u.Length);
        BinaryPrimitives.WriteUInt32BigEndian(auth.AsSpan(4), (uint)p.Length);
        u.CopyTo(auth, 8);
        p.CopyTo(auth, 8 + u.Length);
        await _ssl.WriteAsync(auth, ct);
        Array.Clear(auth);

        var result = await ReadAsync(_ssl, 4, ct);
        if (BinaryPrimitives.ReadUInt32BigEndian(result) != 0)
        {
            string reason;
            try { reason = await ReadReasonAsync(_ssl, ct); } catch { reason = L.T("帳號或密碼錯誤"); }
            throw new LoginFailedException(L.T("登入失敗：") + reason);
        }

        // 6. ClientInit（shared = 1）與 ServerInit
        await _ssl.WriteAsync(new byte[] { 1 }, ct);
        var init = await ReadAsync(_ssl, 24, ct);
        Width = BinaryPrimitives.ReadUInt16BigEndian(init);
        Height = BinaryPrimitives.ReadUInt16BigEndian(init.AsSpan(2));
        CheckSize(Width, Height);
        DesktopName = Encoding.UTF8.GetString(await ReadAsync(_ssl, (int)BinaryPrimitives.ReadUInt32BigEndian(init.AsSpan(20)), ct, MaxText));

        // 7. SetPixelFormat：32 bpp、little-endian、R/G/B shift 16/8/0，即 WPF 的 Bgr32
        var pf = new byte[20];
        pf[4] = 32; pf[5] = 24; pf[6] = 0; pf[7] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(pf.AsSpan(8), 255);
        BinaryPrimitives.WriteUInt16BigEndian(pf.AsSpan(10), 255);
        BinaryPrimitives.WriteUInt16BigEndian(pf.AsSpan(12), 255);
        pf[14] = 16; pf[15] = 8; pf[16] = 0;
        Send(pf);

        // 8. SetEncodings：優先 ZRLE，備援 Raw，加上兩種解析度變更通知
        int[] encodings = PreferTight
            ? [EncTight, EncZrle, 0, EncJpegQuality, EncDesktopSize, EncExtendedDesktopSize, EncExtendedClipboard]
            : [EncZrle, 0, EncDesktopSize, EncExtendedDesktopSize, EncExtendedClipboard];
        var se = new byte[4 + encodings.Length * 4];
        se[0] = 2;
        BinaryPrimitives.WriteUInt16BigEndian(se.AsSpan(2), (ushort)encodings.Length);
        for (int i = 0; i < encodings.Length; i++)
            BinaryPrimitives.WriteInt32BigEndian(se.AsSpan(4 + i * 4), encodings[i]);
        Send(se);

        RequestUpdate(incremental: false);
    }

    // 斷線偵測：VNC 沒有心跳，桌面不動時伺服器本來就不送資料。
    // 閒置 ProbeAfterMs 就要 1×1 的一小塊畫面當作探測，TimeoutMs 都沒收到任何資料就視為斷線。
    const int ProbeAfterMs = 10_000, TimeoutMs = 30_000;
    long _lastReceived = Environment.TickCount64;

    /// <summary>接收迴圈，連線中斷（含超過 30 秒沒有回應）時拋出例外。</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool timedOut = false;
        var dog = Task.Run(async () =>
        {
            long probed = 0;
            while (!watch.IsCancellationRequested)
            {
                try { await Task.Delay(2000, watch.Token); } catch (OperationCanceledException) { return; }
                long last = Interlocked.Read(ref _lastReceived);
                long idle = Environment.TickCount64 - last;
                if (idle >= TimeoutMs) { timedOut = true; watch.Cancel(); return; }
                if (idle >= ProbeAfterMs && probed != last) { probed = last; RequestProbe(); }
            }
        });
        try
        {
            await ReceiveAsync(watch.Token);
        }
        catch (OperationCanceledException) when (timedOut)
        {
            throw new IOException(L.T("超過 30 秒沒有收到伺服器的回應，連線可能已中斷"));
        }
        finally
        {
            watch.Cancel();
            await dog;
        }
    }

    async Task ReceiveAsync(CancellationToken ct)
    {
        var s = _ssl ?? throw new InvalidOperationException(L.T("尚未連線"));
        while (true)
        {
            int type = (await ReadAsync(s, 1, ct))[0];
            switch (type)
            {
                case 0: // FramebufferUpdate
                    var hdr = await ReadAsync(s, 3, ct);
                    int rects = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(1));
                    bool resized = false;
                    long pending = 0; // 還沒畫的像素
                    var batch = new List<(int x, int y, int w, int h, Task<byte[]> px)>(rects);
                    // 一收到就先要求下一張，讓 Pi 在這邊解碼的同時準備下一張畫面
                    RequestUpdate(incremental: true);
                    for (int i = 0; i < rects; i++)
                    {
                        var r = await ReadAsync(s, 12, ct);
                        int x = BinaryPrimitives.ReadUInt16BigEndian(r);
                        int y = BinaryPrimitives.ReadUInt16BigEndian(r.AsSpan(2));
                        int w = BinaryPrimitives.ReadUInt16BigEndian(r.AsSpan(4));
                        int h = BinaryPrimitives.ReadUInt16BigEndian(r.AsSpan(6));
                        int enc = BinaryPrimitives.ReadInt32BigEndian(r.AsSpan(8));

                        CheckSize(w, h);
                        if (enc is EncDesktopSize or EncExtendedDesktopSize)
                        {
                            if (enc == EncExtendedDesktopSize)
                            {
                                // 螢幕清單：數量 (1) + padding (3) + 每個螢幕 16 bytes（id、x、y、寬、高、flags）
                                int screens = (await ReadAsync(s, 4, ct))[0];
                                var list = await ReadAsync(s, screens * 16, ct);
                                if (screens > 0)
                                {
                                    _screenId = BinaryPrimitives.ReadUInt32BigEndian(list);
                                    _screenFlags = BinaryPrimitives.ReadUInt32BigEndian(list.AsSpan(12));
                                }
                                if (!CanResize) // 伺服器支援 ExtendedDesktopSize，才能送 SetDesktopSize
                                {
                                    CanResize = true;
                                    ResizeSupported?.Invoke();
                                }
                                if (y != 0) // y = 狀態碼，非 0 表示是失敗回報，尺寸無效
                                {
                                    if (x == 1) ResizeRejected?.Invoke(y); // x = 1 表示是回應本程式的要求
                                    continue;
                                }
                            }
                            if (w != Width || h != Height)
                            {
                                await FlushAsync(batch); // 先把舊尺寸的區塊畫完，再換新畫布
                                Width = w;
                                Height = h;
                                resized = true;
                                DesktopResized?.Invoke(w, h);
                            }
                            continue;
                        }

                        if ((pending += w * h) > MaxPixels) // 先畫完手上的，不一次堆太多
                        {
                            await FlushAsync(batch);
                            pending = w * h;
                        }
                        Task<byte[]> px;
                        if (enc == 0)
                            px = Task.FromResult(await ReadAsync(s, w * h * 4, ct));
                        else if (enc == EncZrle)
                        {
                            int len = (int)BinaryPrimitives.ReadUInt32BigEndian(await ReadAsync(s, 4, ct));
                            px = Task.FromResult(DecodeZrle(await ReadAsync(s, len, ct), w, h));
                        }
                        else if (enc == EncTight)
                            px = await DecodeTightAsync(s, w, h, ct);
                        else
                            throw new IOException(L.F($"不支援的編碼：{enc}"));
                        if (enc != _lastEncoding)
                        {
                            _lastEncoding = enc;
                            EncodingChanged?.Invoke(enc switch { EncTight => "Tight", EncZrle => "ZRLE", _ => "Raw" });
                        }
                        batch.Add((x, y, w, h, px));
                    }
                    await FlushAsync(batch);
                    // 解析度變了就要整張重抓
                    if (resized) RequestUpdate(incremental: false);
                    break;
                case 1: // SetColourMapEntries（true color 模式不會用到，讀掉即可）
                    var cm = await ReadAsync(s, 5, ct);
                    await ReadAsync(s, BinaryPrimitives.ReadUInt16BigEndian(cm.AsSpan(3)) * 6, ct);
                    break;
                case 2: // Bell
                    break;
                case 3: // ServerCutText：長度為負代表 Extended Clipboard 訊息
                    var ctHdr = await ReadAsync(s, 7, ct);
                    int ctLen = BinaryPrimitives.ReadInt32BigEndian(ctHdr.AsSpan(3));
                    if (Math.Abs((long)ctLen) > MaxClipboard) // 太大的剪貼簿：讀掉不用，連線照常
                        for (long left = Math.Abs((long)ctLen); left > 0; left -= 65536) await ReadAsync(s, (int)Math.Min(left, 65536), ct);
                    else if (ctLen >= 0)
                        ClipboardReceived?.Invoke(ToCrLf(Encoding.Latin1.GetString(await ReadAsync(s, ctLen, ct))));
                    else
                        HandleExtClipboard(await ReadAsync(s, -ctLen, ct));
                    break;
                default:
                    throw new IOException(L.F($"未知的伺服器訊息：{type}"));
            }
        }
    }

    /// <summary>
    /// 解 ZRLE：zlib 解壓後是 64×64 的 tile，每個 tile 依子編碼為 raw／單色／調色盤／RLE。
    /// CPIXEL 為 3 bytes（B, G, R），輸出為 BGRX。
    /// </summary>
    byte[] DecodeZrle(byte[] data, int w, int h)
    {
        _zFeed.Append(data);
        _zrle ??= new BufferedStream(new ZLibStream(_zFeed, CompressionMode.Decompress), 65536);
        var z = _zrle;
        var px = new byte[w * h * 4];
        var palette = new uint[128];
        var cpix = new byte[3];

        uint ReadCPixel()
        {
            z.ReadExactly(cpix);
            return (uint)(cpix[0] | cpix[1] << 8 | cpix[2] << 16);
        }

        int ReadByte()
        {
            int b = z.ReadByte();
            return b < 0 ? throw new IOException(L.T("ZRLE 資料不完整")) : b;
        }

        int ReadRunLength()
        {
            int len = 1, b;
            do { b = ReadByte(); len += b; } while (b == 255);
            return len;
        }

        for (int ty = 0; ty < h; ty += 64)
        for (int tx = 0; tx < w; tx += 64)
        {
            int tw = Math.Min(64, w - tx), th = Math.Min(64, h - ty), total = tw * th;

            void Set(int i, uint c) =>
                BinaryPrimitives.WriteUInt32LittleEndian(px.AsSpan(((ty + i / tw) * w + tx + i % tw) * 4), c);

            void Fill(int start, int count, uint c)
            {
                if (start + count > total) throw new IOException(L.T("ZRLE run 超出 tile 範圍"));
                for (int i = start; i < start + count; i++) Set(i, c);
            }

            int sub = ReadByte();
            if (sub == 0) // raw
            {
                var raw = new byte[total * 3];
                z.ReadExactly(raw);
                for (int i = 0; i < total; i++)
                    Set(i, (uint)(raw[i * 3] | raw[i * 3 + 1] << 8 | raw[i * 3 + 2] << 16));
            }
            else if (sub == 1) // 單色
            {
                Fill(0, total, ReadCPixel());
            }
            else if (sub <= 16) // packed palette
            {
                for (int i = 0; i < sub; i++) palette[i] = ReadCPixel();
                int bits = sub == 2 ? 1 : sub <= 4 ? 2 : 4;
                var row = new byte[(tw * bits + 7) / 8];
                for (int yy = 0; yy < th; yy++)
                {
                    z.ReadExactly(row);
                    for (int xx = 0; xx < tw; xx++)
                    {
                        int bitPos = xx * bits;
                        int idx = (row[bitPos >> 3] >> (8 - bits - (bitPos & 7))) & ((1 << bits) - 1);
                        Set(yy * tw + xx, palette[idx]);
                    }
                }
            }
            else if (sub == 128) // plain RLE
            {
                for (int i = 0; i < total;)
                {
                    uint c = ReadCPixel();
                    int len = ReadRunLength();
                    Fill(i, len, c);
                    i += len;
                }
            }
            else if (sub >= 130) // palette RLE
            {
                int n = sub - 128;
                for (int i = 0; i < n; i++) palette[i] = ReadCPixel();
                for (int i = 0; i < total;)
                {
                    int idx = ReadByte();
                    int len = 1;
                    if ((idx & 0x80) != 0) { idx &= 0x7F; len = ReadRunLength(); }
                    Fill(i, len, palette[idx]);
                    i += len;
                }
            }
            else
                throw new IOException(L.F($"未知的 ZRLE 子編碼：{sub}"));
        }
        return px;
    }

    /// <summary>
    /// 解 Tight：控制位元組決定是單色填滿、JPEG，或 Basic（copy／palette／gradient 濾波＋zlib）。
    /// TPIXEL 為 3 bytes（R, G, B），輸出為 BGRX。
    /// 外層 await 只負責把這個 rect 的資料從串流讀完；回傳的內層 Task 才是像素。
    /// JPEG 交給背景平行解碼（wayvnc 每 64×64 一塊，整張可達 500 塊），其他類型直接完成。
    /// </summary>
    async Task<Task<byte[]>> DecodeTightAsync(Stream s, int w, int h, CancellationToken ct)
    {
        var px = new byte[w * h * 4];
        int ctl = (await ReadAsync(s, 1, ct))[0];
        for (int i = 0; i < 4; i++)
            if ((ctl & (1 << i)) != 0) // 重設第 i 條 zlib 串流
            {
                _tightZlib[i]?.Dispose();
                _tightZlib[i] = null;
            }

        int type = ctl >> 4;
        if (type == 8) // 單色填滿
        {
            uint c = Rgb(await ReadAsync(s, 3, ct), 0);
            for (int i = 0; i < w * h; i++) BinaryPrimitives.WriteUInt32LittleEndian(px.AsSpan(i * 4), c);
            return Task.FromResult(px);
        }
        if (type == 9) // JPEG
        {
            var jpg = await ReadAsync(s, await ReadCompactLengthAsync(s, ct), ct);
            return Task.Run(() => DecodeJpeg(jpg, w, h));
        }
        if (type > 9) throw new IOException(L.F($"不支援的 Tight 壓縮類型：{type}"));

        // Basic：bit 4-5 = 串流編號，bit 6 = 後面接濾波器編號
        int streamId = type & 3;
        int filter = (type & 4) != 0 ? (await ReadAsync(s, 1, ct))[0] : 0;
        uint[]? palette = null;
        if (filter == 1)
        {
            int n = (await ReadAsync(s, 1, ct))[0] + 1;
            var pb = await ReadAsync(s, n * 3, ct);
            palette = new uint[n];
            for (int i = 0; i < n; i++) palette[i] = Rgb(pb, i * 3);
        }
        else if (filter != 0 && filter != 2)
            throw new IOException(L.F($"不支援的 Tight 濾波器：{filter}"));

        int rowBytes = palette == null ? w * 3 : palette.Length == 2 ? (w + 7) / 8 : w;
        var data = new byte[rowBytes * h];
        if (data.Length < 12) // 太小時不壓縮
            await s.ReadExactlyAsync(data, ct);
        else
        {
            var comp = await ReadAsync(s, await ReadCompactLengthAsync(s, ct), ct);
            if (_tightZlib[streamId] == null)
            {
                _tightFeed[streamId] = new FeedStream();
                _tightZlib[streamId] = new ZLibStream(_tightFeed[streamId]!, CompressionMode.Decompress);
            }
            _tightFeed[streamId]!.Append(comp);
            _tightZlib[streamId]!.ReadExactly(data);
        }

        if (palette != null)
        {
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int idx = palette.Length == 2
                    ? (data[y * rowBytes + (x >> 3)] >> (7 - (x & 7))) & 1
                    : data[y * w + x];
                if (idx >= palette.Length) throw new IOException(L.T("Tight 調色盤索引超出範圍"));
                BinaryPrimitives.WriteUInt32LittleEndian(px.AsSpan((y * w + x) * 4), palette[idx]);
            }
        }
        else if (filter == 2) // gradient：每個分量 = clamp(左 + 上 - 左上) + 差值
        {
            var prev = new int[w * 3];
            var cur = new int[w * 3];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                for (int c = 0; c < 3; c++)
                {
                    int i = x * 3 + c;
                    int est = x == 0 ? prev[i] : Math.Clamp(cur[i - 3] + prev[i] - prev[i - 3], 0, 255);
                    cur[i] = (est + data[y * w * 3 + i]) & 0xFF;
                }
                for (int x = 0; x < w; x++)
                {
                    int o = (y * w + x) * 4;
                    px[o] = (byte)cur[x * 3 + 2];
                    px[o + 1] = (byte)cur[x * 3 + 1];
                    px[o + 2] = (byte)cur[x * 3];
                }
                (prev, cur) = (cur, prev);
            }
        }
        else // copy
        {
            for (int i = 0; i < w * h; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(px.AsSpan(i * 4), Rgb(data, i * 3));
        }
        return Task.FromResult(px);
    }

    /// <summary>JPEG 解成 BGRX。WIC 解出來通常已是 Bgr32，直接複製，省掉格式轉換。</summary>
    static byte[] DecodeJpeg(byte[] jpg, int w, int h)
    {
        var frame = new JpegBitmapDecoder(new MemoryStream(jpg), BitmapCreateOptions.None, BitmapCacheOption.Default).Frames[0];
        if (frame.PixelWidth != w || frame.PixelHeight != h) throw new IOException(L.T("Tight JPEG 尺寸不符"));
        var px = new byte[w * h * 4];
        BitmapSource src = frame.Format == PixelFormats.Bgr32 ? frame : new FormatConvertedBitmap(frame, PixelFormats.Bgr32, null, 0);
        src.CopyPixels(px, w * 4, 0);
        return px;
    }

    /// <summary>Tight 的長度欄位：1–3 bytes，每 byte 7 位元，最高位元表示還有下一個 byte。</summary>
    static async Task<int> ReadCompactLengthAsync(Stream s, CancellationToken ct)
    {
        int b = (await ReadAsync(s, 1, ct))[0];
        int len = b & 0x7F;
        if ((b & 0x80) == 0) return len;
        b = (await ReadAsync(s, 1, ct))[0];
        len |= (b & 0x7F) << 7;
        if ((b & 0x80) == 0) return len;
        b = (await ReadAsync(s, 1, ct))[0];
        return len | b << 14;
    }

    /// <summary>R, G, B 三個位元組轉成 BGRX 的 uint（little-endian）。</summary>
    static uint Rgb(byte[] b, int o) => (uint)(b[o + 2] | b[o + 1] << 8 | b[o] << 16);

    /// <summary>把本機剪貼簿文字送給伺服器。支援 Extended Clipboard 時用 UTF-8，否則用 Latin-1。</summary>
    public void SendClipboard(string text)
    {
        _localClipboard = text;
        if (!_extClipboard)
        {
            var data = Encoding.Latin1.GetBytes(text.Replace("\r\n", "\n")); // 非 Latin-1 字元會變成 '?'
            var msg = new byte[8 + data.Length];
            msg[0] = 6;
            BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(4), data.Length);
            data.CopyTo(msg, 8);
            Send(msg);
        }
        else if ((_serverClipActions & ClipNotify) != 0)
            SendExtClipboard(ClipNotify | ClipText, []);
        else if ((_serverClipActions & ClipProvide) != 0)
            SendProvide();
    }

    void HandleExtClipboard(byte[] payload)
    {
        if (payload.Length < 4) return;
        uint flags = BinaryPrimitives.ReadUInt32BigEndian(payload);

        if ((flags & ClipCaps) != 0)
        {
            _extClipboard = true;
            _serverClipActions = flags & 0xFF000000;
            // 回報自己的能力：支援文字，上限 10 MB
            var sizes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(sizes, MaxClipboard);
            SendExtClipboard(ClipCaps | ClipRequest | ClipPeek | ClipNotify | ClipProvide | ClipText, sizes);
        }
        else if ((flags & ClipRequest) != 0)
        {
            if ((flags & ClipText) != 0 && _localClipboard != null) SendProvide();
        }
        else if ((flags & ClipPeek) != 0)
        {
            SendExtClipboard(ClipNotify | (_localClipboard != null ? ClipText : 0), []);
        }
        else if ((flags & ClipNotify) != 0)
        {
            if ((flags & ClipText) != 0) SendExtClipboard(ClipRequest | ClipText, []);
        }
        else if ((flags & ClipProvide) != 0 && (flags & ClipText) != 0)
        {
            // zlib 內容：依格式位元順序，每個格式為 U32 長度 + 資料；文字是 UTF-8、以 \0 結尾
            using var z = new ZLibStream(new MemoryStream(payload, 4, payload.Length - 4), CompressionMode.Decompress);
            var size = new byte[4];
            z.ReadExactly(size);
            if (BinaryPrimitives.ReadUInt32BigEndian(size) > MaxClipboard) return; // 解壓縮後太大
            var text = new byte[BinaryPrimitives.ReadUInt32BigEndian(size)];
            z.ReadExactly(text);
            ClipboardReceived?.Invoke(ToCrLf(Encoding.UTF8.GetString(text).TrimEnd('\0')));
        }
    }

    void SendProvide()
    {
        var text = Encoding.UTF8.GetBytes(ToCrLf(_localClipboard ?? "") + "\0");
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            var size = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(size, (uint)text.Length);
            z.Write(size);
            z.Write(text);
        }
        SendExtClipboard(ClipProvide | ClipText, ms.ToArray());
    }

    void SendExtClipboard(uint flags, byte[] data)
    {
        var msg = new byte[12 + data.Length];
        msg[0] = 6;
        BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(4), -(4 + data.Length));
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(8), flags);
        data.CopyTo(msg, 12);
        Send(msg);
    }

    static string ToCrLf(string s) => s.Replace("\r\n", "\n").Replace("\n", "\r\n");

    public void SendPointer(int x, int y, byte buttonMask)
    {
        var b = new byte[6];
        b[0] = 5; b[1] = buttonMask;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), (ushort)x);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(4), (ushort)y);
        Send(b);
    }

    public void SendKey(uint keysym, bool down)
    {
        var b = new byte[8];
        b[0] = 4; b[1] = (byte)(down ? 1 : 0);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4), keysym);
        Send(b);
    }

    /// <summary>
    /// 等這批 rect 的像素都好了（含背景 JPEG），依原本順序一次交給畫面，
    /// 避免每個 64×64 小區塊都回 UI 執行緒一次。
    /// </summary>
    async Task FlushAsync(List<(int x, int y, int w, int h, Task<byte[]> px)> batch)
    {
        if (batch.Count == 0) return;
        await Task.WhenAll(batch.Select(b => b.px));
        UpdateReceived?.Invoke(batch.Select(b => new RectUpdate(b.x, b.y, b.w, b.h, b.px.Result)).ToList());
        batch.Clear();
    }

    /// <summary>要求 Pi 把桌面改成指定尺寸（SetDesktopSize，單一螢幕）。</summary>
    public void RequestDesktopSize(int w, int h)
    {
        if (!CanResize || w <= 0 || h <= 0 || (w == Width && h == Height)) return;
        var b = new byte[8 + 16];
        b[0] = 251;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), (ushort)w);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(4), (ushort)h);
        b[6] = 1; // 螢幕數量
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), _screenId);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(16), (ushort)w);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(18), (ushort)h);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(20), _screenFlags);
        Send(b);
    }

    void RequestUpdate(bool incremental)
    {
        var b = new byte[10];
        b[0] = 3; b[1] = (byte)(incremental ? 1 : 0);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(6), (ushort)Width);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(8), (ushort)Height);
        Send(b);
    }

    /// <summary>斷線探測：要求左上角 1×1（非增量，伺服器一定會回）。</summary>
    void RequestProbe()
    {
        var b = new byte[10];
        b[0] = 3;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(8), 1);
        Send(b);
    }

    void Send(byte[] data)
    {
        try
        {
            lock (_writeLock) _ssl?.Write(data);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // 連線已中斷，交由接收迴圈回報
        }
    }

    static async Task<byte[]> ReadAsync(Stream s, int n, CancellationToken ct, int max = MaxPixels * 4)
    {
        if (n < 0 || n > max) throw TooBig();
        var buf = new byte[n];
        await s.ReadExactlyAsync(buf, ct);
        return buf;
    }

    static async Task<string> ReadReasonAsync(Stream s, CancellationToken ct)
    {
        var len = await ReadAsync(s, 4, ct);
        return Encoding.UTF8.GetString(await ReadAsync(s, (int)BinaryPrimitives.ReadUInt32BigEndian(len), ct, MaxText));
    }

    public static string Fingerprint(X509Certificate cert) =>
        Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()))
            .Chunk(2).Select(c => new string(c)).Aggregate((a, b) => a + ":" + b);

    public void Dispose()
    {
        _ssl?.Dispose();
        _tcp?.Dispose();
    }

    /// <summary>夾在網路串流與 TLS 之間，每次收到資料就記下時間（給斷線偵測用）。</summary>
    sealed class ActivityStream(Stream inner, RfbClient owner) : Stream
    {
        int Seen(int n)
        {
            if (n > 0) Interlocked.Exchange(ref owner._lastReceived, Environment.TickCount64);
            return n;
        }
        public override int Read(byte[] buffer, int offset, int count) => Seen(inner.Read(buffer, offset, count));
        public override int Read(Span<byte> buffer) => Seen(inner.Read(buffer));
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            Seen(await inner.ReadAsync(buffer.AsMemory(offset, count), ct));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Seen(await inner.ReadAsync(buffer, ct));
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            inner.WriteAsync(buffer, offset, count, ct);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => inner.WriteAsync(buffer, ct);
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>把每個 ZRLE rect 的壓縮資料依序餵給同一個 zlib 解壓器；資料用完時回傳 0。</summary>
    sealed class FeedStream : Stream
    {
        byte[] _buf = [];
        int _pos;

        public void Append(byte[] data)
        {
            int left = _buf.Length - _pos;
            if (left == 0) { _buf = data; _pos = 0; return; }
            if (left > MaxPixels) throw TooBig(); // 正常每次都會用完，只剩幾個位元組
            var merged = new byte[left + data.Length];
            Array.Copy(_buf, _pos, merged, 0, left);
            data.CopyTo(merged, left);
            _buf = merged;
            _pos = 0;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = Math.Min(count, _buf.Length - _pos);
            Array.Copy(_buf, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
