using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OmniHost;

/// <summary>VNC 唯讀與終端機字型。</summary>
static class VncTests
{
    /// <summary>假的 VNC 伺服器（只聽 127.0.0.1）：完成登入，之後只記下收到的訊息類型。</summary>
    sealed class MiniVnc
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly List<byte> _got = [];
        public int Port { get; }
        public int Count(byte type) { lock (_got) return _got.Count(t => t == type); }
        public string? Error;

        readonly byte[] _extra;
        readonly uint _nameLength;

        /// <param name="extra">登入後多送的資料。</param>
        /// <param name="nameLength">宣稱的桌面名稱長度（實際只送 4 個位元組）。</param>
        public MiniVnc(byte[]? extra = null, uint nameLength = 4)
        {
            (_extra, _nameLength) = (extra ?? [], nameLength);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(async () => { try { await Serve(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { } catch (Exception e) { Error = e.ToString(); } });
        }

        async Task Serve()
        {
            using var key = RSA.Create(2048);
            using var self = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
            using var cert = X509CertificateLoader.LoadPkcs12(self.Export(X509ContentType.Pfx), null);
            using var tcp = await _listener.AcceptTcpClientAsync();
            Stream s = tcp.GetStream();
            async Task<byte[]> Read(int n) { var b = new byte[n]; await s.ReadExactlyAsync(b); return b; }
            await s.WriteAsync(Encoding.ASCII.GetBytes("RFB 003.008\n")); await Read(12);
            await s.WriteAsync(new byte[] { 1, 19 }); await Read(1);              // VeNCrypt
            await s.WriteAsync(new byte[] { 0, 2 }); await Read(2);
            await s.WriteAsync(new byte[] { 0, 1, 0, 0, 1, 6 }); await Read(4);   // X509Plain（262）
            await s.WriteAsync(new byte[] { 1 });
            var ssl = new SslStream(s); await ssl.AuthenticateAsServerAsync(cert); s = ssl;
            var len = await Read(8);
            await Read((int)(BinaryPrimitives.ReadUInt32BigEndian(len) + BinaryPrimitives.ReadUInt32BigEndian(len.AsSpan(4))));
            await s.WriteAsync(new byte[4]); await Read(1);
            var init = new byte[28];
            BinaryPrimitives.WriteUInt16BigEndian(init, 640); BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(2), 480);
            BinaryPrimitives.WriteUInt32BigEndian(init.AsSpan(20), _nameLength); "test"u8.CopyTo(init.AsSpan(24));
            await s.WriteAsync(init);
            await s.WriteAsync(_extra);
            while (true)
            {
                byte type = (await Read(1))[0];
                switch (type)
                {
                    case 0: await Read(19); break;                                 // SetPixelFormat
                    case 2: var n = await Read(3); await Read(4 * BinaryPrimitives.ReadUInt16BigEndian(n.AsSpan(1))); break;
                    case 3: await Read(9); break;                                  // 要求畫面
                    case 4: await Read(7); break;                                  // 鍵盤
                    case 5: await Read(5); break;                                  // 滑鼠
                    case 6: var c = await Read(7); await Read(Math.Abs(BinaryPrimitives.ReadInt32BigEndian(c.AsSpan(3)))); break; // 剪貼簿
                    default: throw new InvalidDataException("沒預期的訊息 " + type);
                }
                lock (_got) _got.Add(type);
            }
        }
    }

    /// <summary>伺服器亂報大小時要中斷，不能照著配置記憶體。</summary>
    static async Task Sizes()
    {
        T.Section("VNC 伺服器亂報大小");
        static byte[] Be(params uint[] values) => [.. values.SelectMany(v => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v })];
        static byte[] Rect(uint size, int encoding, params byte[] more) => [0, 0, 0, 1, .. Be(0, size, (uint)encoding), .. more];
        async Task<(Exception? Error, List<string> Clips)> Try(byte[] extra, uint name = 4, int clips = 0)
        {
            var server = new MiniVnc(extra, name);
            using var client = new RfbClient { VerifyCertificate = _ => true };
            var got = new List<string>();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            client.ClipboardReceived += t => { got.Add(t); if (got.Count == clips) stop.Cancel(); };
            try
            {
                await Task.Run(() => client.ConnectAsync("127.0.0.1", server.Port, "u", "test", stop.Token));
                await Task.Run(() => client.RunAsync(stop.Token));
            }
            catch (Exception e) { return (e, got); }
            return (null, got);
        }
        string expected = T.Tr("伺服器傳來的資料大小不合理，已中斷連線");
        foreach (var (what, extra, name) in new (string, byte[], uint)[]
        {
            ("桌面名稱 2 GB", [], 0x7FFFFFC7), ("桌面名稱長度是負的", [], 0xFFFFFFFF),
            ("一塊 65535×65535 的畫面", Rect(0xFFFFFFFF, 0), 4), ("32768×32768（乘起來剛好溢位成 0）", Rect(0x80008000, 16), 4),
            ("桌面改成 65535×65535", Rect(0xFFFFFFFF, -223), 4), ("ZRLE 資料 2 GB", Rect(0x00100010, 16, Be(0x7FFFFFC7)), 4),
        })
        {
            var (error, _) = await Try(extra, name);
            T.Ok(error is IOException && error.Message == expected, $"{what}：{error?.GetType().Name} {T.OneLine(error?.Message ?? "")}");
        }

        static byte[] Cut(int length, byte[] data) => [3, 0, 0, 0, .. Be((uint)length), .. data];
        var bomb = new MemoryStream();
        bomb.Write(Be(1 | 1u << 28));
        using (var z = new System.IO.Compression.ZLibStream(bomb, System.IO.Compression.CompressionLevel.Fastest, true)) z.Write(Be(0x7FFFFFC7));
        byte[] big = new byte[11 * 1024 * 1024];
        var (_, texts) = await Try([.. Cut(big.Length, big), .. Cut(-(int)bomb.Length, bomb.ToArray()), .. Cut(2, "ok"u8.ToArray())], clips: 1);
        T.Ok(texts.SequenceEqual(["ok"]), "太大的剪貼簿不收，後面的照常：" + string.Join("、", texts.Select(t => t.Length)));
    }

    public static async Task Run(MainWindow w)
    {
        await Sizes();
        T.Section("VNC 唯讀");
        var server = new MiniVnc();
        var p = new ServerProfile { Kind = ServerKind.Vnc, Name = "Pi", Host = "127.0.0.1", Port = server.Port, User = "u" };
        T.Eq((string)T.Static("MainWindow", "TabTitle", p, false, 1)!, "Pi", "平常的分頁名稱");
        var view = new VncView(p, null) { FollowWindowSize = () => false };
        var window = new Window { Content = view, Width = 700, Height = 540, ShowActivated = false, Owner = w, IsHitTestVisible = false }; // 真的滑鼠剛好經過時不算進去
        window.Show();
        _ = view.RunAsync("test", null!, _ => true);
        if (!await T.Until(() => view.State != SessionState.Connecting) || view.State != SessionState.Connected)
        {
            T.Ok(false, "連上測試用的 VNC 伺服器：" + ((TextBlock)T.Fld(view, "OverlayText")!).Text + " " + server.Error);
            window.Close();
            return;
        }
        window.UpdateLayout();
        void Operate()
        {
            T.Inv(view, "SendPointer", new MouseEventArgs(Mouse.PrimaryDevice, 0), (byte)0); // 只送訊息給假伺服器，不會移動滑鼠
            view.SendCtrlAltDel();
            view.SendClipboard("hello");
        }
        Operate();
        bool arrived = await T.Until(() => server.Count(6) > 0, 5);
        T.Ok(arrived && server.Count(5) == 1 && server.Count(4) == 6, $"平常：滑鼠、鍵盤、剪貼簿都送得出去（{server.Count(5)}、{server.Count(4)}、{server.Count(6)}）");
        (int Keys, int Mouse, int Clip) before = (server.Count(4), server.Count(5), server.Count(6));

        p.ViewOnly = true;
        view.ApplyViewOnly();
        Operate();
        await Task.Delay(500);
        T.Eq((server.Count(4), server.Count(5), server.Count(6)), before, "唯讀：滑鼠、鍵盤、剪貼簿都沒有送出");
        T.Eq(view.State, SessionState.Connected, "唯讀時連線照常");
        T.Has((string)T.Static("MainWindow", "TabTitle", p, false, 1)!, T.Lang == "en" ? "view only" : "唯讀", "分頁名稱標出唯讀");
        var held = (System.Collections.IDictionary)T.Fld(view, "_pressed")!;
        held[Key.A] = 0x61u;
        view.ApplyViewOnly();
        T.Ok(await T.Until(() => server.Count(4) == before.Keys + 1, 5) && held.Count == 0, "切成唯讀時，還按著的鍵會先放開");

        p.ViewOnly = false;
        view.ApplyViewOnly();
        Operate();
        T.Ok(await T.Until(() => server.Count(6) > before.Clip, 5) && server.Count(5) > before.Mouse, "關掉唯讀後又可以操作");
        view.Close();
        window.Close();

        T.Section("編輯伺服器：唯讀、終端機字型");
        var fonts = await ServerProfile.MonospaceFonts;
        T.Ok(fonts.Contains("Consolas") && fonts.Contains("Courier New") && !fonts.Contains("Arial") && !fonts.Contains("Segoe UI") && !fonts.Contains("Wingdings"), "只列出等寬字型：" + string.Join("、", fonts));
        ServerProfile Edit(ServerProfile s, string shot, Action<ServerDialog> change)
        {
            var dialog = new ServerDialog(s, [], []) { Owner = w, ShowActivated = false };
            dialog.Loaded += async (_, _) =>
            {
                ((ListBox)T.Fld(dialog, "Sections")!).SelectedIndex = 1; // 「畫面」或「終端機」
                await Task.Delay(400);
                change(dialog);
                T.Shot(dialog, shot);
                T.Inv(dialog, "Save_Click", dialog, new RoutedEventArgs());
            };
            dialog.ShowDialog();
            return dialog.Profile;
        }
        CheckBox Box(ServerDialog d) => (CheckBox)T.Fld(d, "ViewOnlyBox")!;
        ComboBox Font(ServerDialog d) => (ComboBox)T.Fld(d, "FontBox")!;
        Edit(p, "server-vnc", d =>
        {
            T.Ok(Box(d).IsVisible && !Font(d).IsVisible, "VNC：有唯讀，沒有終端機字型");
            Box(d).IsChecked = true;
        });
        T.Ok(p.ViewOnly, "勾選唯讀後存下來");
        Edit(new ServerProfile { Kind = ServerKind.Rdp, Host = "127.0.0.1", Port = 3389, User = "u" }, "server-rdp",
             d => T.Ok(((StackPanel)T.Fld(d, "RdpOptions")!).IsVisible && !Box(d).IsVisible, "RDP：「畫面」是剪貼簿、音效等選項"));
        var ssh = new ServerProfile { Kind = ServerKind.Ssh, Name = "s", Host = "127.0.0.1", Port = 22, User = "u" };
        Edit(ssh, "server-ssh", d =>
        {
            T.Ok(!Box(d).IsVisible && Font(d).IsVisible && Font(d).SelectedIndex == 0, "SSH：有終端機字型，一開始是預設");
            Font(d).SelectedItem = "Consolas";
        });
        T.Eq(ssh.TerminalFont, "Consolas", "選的字型存下來");
        ssh.TerminalFont = "Not Installed Mono";
        Edit(ssh, "server-ssh-missing", _ => { });
        T.Eq(ssh.TerminalFont, "Not Installed Mono", "這台電腦沒有的字型，存檔時不會弄丟");
    }
}
