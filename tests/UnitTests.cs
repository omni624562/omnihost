using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OmniHost;

/// <summary>不必開視窗的檢查：預設值、匯入、確認文字、PowerShell 字串、檔名、語言檔。</summary>
static class UnitTests
{
    // ── 自動更新：版本判斷、GitHub 回應的解析、下載後核對檢查碼（都不連網路） ──

    sealed class FakeHttp(byte[] body) : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.ByteArrayContent(body) });
    }

    static void Updates()
    {
        T.Section("自動更新");
        Version? V(string s) => (Version?)T.Static("Updater", "ParseVersion", s);
        T.Ok(V("v1.2.3") == new Version(1, 2, 3) && V("1.0.0") == new Version(1, 0, 0), "v1.2.3 與 1.0.0 都看得懂");
        T.Ok(V("v1.1.0-beta.1") == null && V("1.2") == null && V("") == null && V("latest") == null, "預覽版字尾、缺一段或不是版本號的不算");

        const string hash = "9F86D081884C7D659A2FEAA0C55AD015A3BF4F1B2B0B822CD15D6C15B0F00A08"; // "test" 的 SHA-256
        const string dl = "https://github.com/omni624562/omnihost/releases/download/";
        string Asset(string name, string url, string extra = "") => $$"""{"name":"{{name}}","browser_download_url":"{{url}}"{{extra}}}""";
        string Json(string tag = "v9.0.0", string? exeUrl = null, string digest = "sha256:" + hash, string flags = "", bool signed = true, string exeName = "OmniHost.exe") =>
            $$"""{"tag_name":"{{tag}}","published_at":"2027-01-02T03:04:05Z"{{flags}},"assets":[{{Asset("other.zip", "https://x")}},{{Asset(exeName, exeUrl ?? dl + tag + "/OmniHost.exe", $",\"digest\":\"{digest.ToLowerInvariant()}\",\"size\":4")}}{{(signed ? "," + Asset("update.json", dl + tag + "/update.json") + "," + Asset("update.json.sig", dl + tag + "/update.json.sig") : "")}}]}""";
        object? Parse(string json) => T.Static("Updater", "Parse", json);
        var listing = Parse(Json())!;
        T.Ok((Version)T.Prop(listing, "Version")! == new Version(9, 0, 0) && (string)T.Prop(listing, "GitHubSha256")! == hash &&
             ((string)T.Prop(listing, "ManifestUrl")!).EndsWith("/v9.0.0/update.json") && ((string)T.Prop(listing, "SignatureUrl")!).EndsWith("/v9.0.0/update.json.sig"),
             "GitHub 的回應：讀出版本、執行檔、更新資訊與簽章的位置");
        T.Ok(Parse(Json(exeUrl: "https://evil.example/omni624562/omnihost/releases/download/v9.0.0/OmniHost.exe")) == null &&
             Parse(Json(exeUrl: "https://github.com/someone/else/releases/download/v9.0.0/OmniHost.exe")) == null &&
             Parse(Json(exeUrl: dl + "v8.0.0/OmniHost.exe")) == null, "下載位址不在這個專案、這一版的 release 底下：不用");
        T.Ok(Parse(Json(flags: ",\"prerelease\":true")) == null && Parse(Json(flags: ",\"draft\":true")) == null, "預覽版與草稿：不用");
        T.Ok(Parse(Json(exeName: "Other.exe")) == null && Parse("[]") == null && Parse("not json") == null, "沒有 OmniHost.exe 或不是預期的格式：不用");
        T.Eq((string)T.Prop(Parse(Json(signed: false))!, "ManifestUrl")!, "", "沒有附更新資訊的版本：看得出來（不會自動更新）");

        // 簽章：用測試自己產生的金鑰簽，換上對應的公鑰驗證
        var updater = typeof(MainWindow).Assembly.GetType("OmniHost.Updater")!;
        var publicKey = updater.GetField("PublicKey", T.F | System.Reflection.BindingFlags.Static)!;
        string realKey = (string)publicKey.GetValue(null)!;
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        using var other = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        publicKey.SetValue(null, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
        byte[] Manifest(string version = "9.0.0", string sha = hash, long size = 4) =>
            System.Text.Encoding.UTF8.GetBytes($$"""{"version":"{{version}}","size":{{size}},"sha256":"{{sha}}","notes":"**新功能：** 測試\n- 第一項\n- `第二項`"}""");
        byte[] Sign(System.Security.Cryptography.ECDsa k, byte[] data) => System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String(
            k.SignData(data, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence)) + "\n");
        string Signed(object l, byte[] manifest, byte[] signature, out object? release)
        {
            release = null;
            try { release = T.Static("Updater", "Signed", l, manifest, signature); return "ok"; }
            catch (Exception e) { return (e.InnerException ?? e).GetType().Name; }
        }
        byte[] good = Manifest();
        T.Eq(Signed(listing, good, Sign(key, good), out var ok), "ok", "簽章正確：接受");
        T.Ok(ok != null && (string)T.Prop(ok, "Sha256")! == hash && (long)T.Prop(ok, "Size")! == 4 && ((string)T.Prop(ok, "Notes")!).Contains("第一項") && (bool)T.Static("Updater", "IsNewer", ok)!,
             "讀出檢查碼、大小、這一版的說明，而且比目前的新");
        byte[] changed = Manifest(sha: new string('A', 64));
        T.Eq(Signed(listing, changed, Sign(key, good), out _), "InvalidDataException", "內容被改過（檢查碼換掉）而簽章是舊的：拒絕");
        T.Eq(Signed(listing, good, Sign(other, good), out _), "InvalidDataException", "用別把金鑰簽的：拒絕");
        T.Eq(Signed(listing, good, System.Text.Encoding.ASCII.GetBytes("not base64!"), out _), "InvalidDataException", "簽章不是簽章：拒絕");
        byte[] old = Manifest(version: "8.0.0");
        T.Eq(Signed(listing, old, Sign(key, old), out _), "InvalidDataException", "拿別一版（簽過的）更新資訊來充數：拒絕");
        T.Eq(Signed(listing, changed, Sign(key, changed), out _), "InvalidDataException", "簽章正確但檢查碼和 GitHub 自己算的不同：拒絕");
        byte[] broken = System.Text.Encoding.UTF8.GetBytes("{\"version\":\"9.0.0\"}");
        T.Eq(Signed(listing, broken, Sign(key, broken), out _), "InvalidDataException", "缺欄位的更新資訊：拒絕");
        publicKey.SetValue(null, "");
        T.Eq(Signed(listing, good, Sign(key, good), out _), "InvalidDataException", "程式裡沒有公鑰時一律拒絕");
        publicKey.SetValue(null, realKey);
        // 程式內建的公鑰要和版本庫裡的 update-key.pub 是同一把（發版時用這個檔案驗證剛簽的章）
        string pem = string.Concat(File.ReadAllLines(Path.Combine(T.Repo, "update-key.pub")).Where(l => !l.StartsWith("-----")).Select(l => l.Trim()));
        T.Ok(realKey.Length > 100 && realKey == pem, "程式內建的公鑰和 update-key.pub 相同");
        T.Eq(Signed(listing, good, Sign(key, good), out _), "InvalidDataException", "測試金鑰簽的章，用真正的公鑰驗不過");
        T.Eq((string)T.Static("Updater", "PlainNotes", "## 標題\n**新功能：** 測試\n- 第一項\n  - `第二項`")!, "標題\n新功能： 測試\n・第一項\n  ・第二項", "說明轉成一般文字顯示");

        // 下載：內容和檢查碼相符才留下
        string target = Path.Combine(T.Out, "download.new");
        var handler = updater.GetField("MakeHandler", T.F | System.Reflection.BindingFlags.Static)!;
        object original = handler.GetValue(null)!;
        string Download(string body)
        {
            handler.SetValue(null, (Func<System.Net.Http.HttpMessageHandler>)(() => new FakeHttp(System.Text.Encoding.ASCII.GetBytes(body))));
            try { ((Task)T.Static("Updater", "DownloadAsync", ok, null, CancellationToken.None, target)!).GetAwaiter().GetResult(); return "ok"; }
            catch (Exception e) { return (e.InnerException ?? e).GetType().Name; }
        }
        T.Ok(Download("test") == "ok" && File.ReadAllText(target) == "test", "內容相符：留下下載的檔案");
        File.Delete(target);
        T.Ok(Download("tesu") == "InvalidDataException" && !File.Exists(target), "大小相同但內容被換過：丟掉，不留檔案");
        T.Ok(Download("test plus more") == "InvalidDataException" && !File.Exists(target), "比公布的大：丟掉");
        T.Ok(Download("te") == "InvalidDataException" && !File.Exists(target), "下載不完整：丟掉");
        handler.SetValue(null, original);

        // 免安裝的單一執行檔：旁邊沒有 OmniHost.dll；開發的建置旁邊有
        string single = Path.Combine(T.Out, "single"), dev = Path.Combine(T.Out, "dev");
        Directory.CreateDirectory(single); Directory.CreateDirectory(dev);
        File.WriteAllText(Path.Combine(dev, "OmniHost.dll"), "");
        T.Ok((bool)T.Static("Updater", "IsSingleFile", Path.Combine(single, "OmniHost.exe"))! && !(bool)T.Static("Updater", "IsSingleFile", Path.Combine(dev, "OmniHost.exe"))! &&
             !(bool)T.Static("Updater", "IsSingleFile", Path.Combine(single, "Other.exe"))!, "分得出免安裝的單一執行檔和開發的建置");
        T.Ok(!(bool)T.Static("Updater", "get_CanSelfUpdate")! && !(bool)T.Static("Updater", "Due", DateTime.UtcNow.AddYears(1))!, "測試與開發用的建置不會自動檢查，也不會換掉自己");
    }

    /// <summary>公司網路的 Proxy：要求 Windows 帳號驗證（407），通過後回 502（測試不連到外面）。回傳有沒有通過驗證。</summary>
    static bool ThroughProxy(string scheme, out string message, bool ai = false)
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        bool passed = false;
        string status = ""; // 沒通過時寫出 Windows 說的原因
        var server = Task.Run(async () =>
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync();
                try
                {
                    using var auth = new System.Net.Security.NegotiateAuthentication(new System.Net.Security.NegotiateAuthenticationServerOptions { Package = scheme });
                    var stream = client.GetStream();
                    var reader = new StreamReader(stream);
                    while (await reader.ReadLineAsync() is { Length: > 0 })
                    {
                        string? token = null;
                        while (await reader.ReadLineAsync() is { Length: > 0 } line)
                            if (line.StartsWith("Proxy-Authorization: " + scheme + " ", StringComparison.OrdinalIgnoreCase)) token = line[(22 + scheme.Length)..];
                        string challenge = scheme;
                        if (token != null && scheme != "Basic")
                        {
                            string? next = auth.GetOutgoingBlob(token, out var code);
                            status += " " + code;
                            if (auth.IsAuthenticated) passed = true;
                            else if (next != null) challenge += " " + next;
                        }
                        string reply = passed ? "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                                              : $"HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: {challenge}\r\nContent-Length: 0\r\n\r\n";
                        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(reply));
                        if (passed) break;
                    }
                }
                catch (IOException) { }
            }
        });
        var make = Updater.MakeHandler;
        Updater.MakeHandler = () =>
        {
            var h = (System.Net.Http.HttpClientHandler)make();
            h.Proxy = new System.Net.WebProxy("127.0.0.1", ((System.Net.IPEndPoint)listener.LocalEndpoint).Port);
            return h;
        };
        try
        {
            Task.Run(async () =>
            {
                if (!ai) { await Updater.CheckAsync(); return; }
                var h = (System.Net.Http.HttpClientHandler)AiClient.MakeHandler(false);
                h.Proxy = new System.Net.WebProxy("127.0.0.1", ((System.Net.IPEndPoint)listener.LocalEndpoint).Port);
                using var client = new System.Net.Http.HttpClient(h);
                await client.GetStringAsync("https://api.anthropic.com/");
            }).GetAwaiter().GetResult();
            message = "";
        }
        catch (System.Net.Http.HttpRequestException e) { message = Updater.Describe(e); }
        finally { Updater.MakeHandler = make; listener.Stop(); }
        if (!passed) message += status;
        return passed;
    }

    static void ProxyLogin()
    {
        T.Section("更新：公司的 Proxy 要求驗證");
        T.Ok(ThroughProxy("NTLM", out string m) && !m.Contains("407"), "NTLM：自動用登入 Windows 的帳號通過（" + m + "）");
        T.Ok(ThroughProxy("Negotiate", out m) && !m.Contains("407"), "Negotiate：自動用登入 Windows 的帳號通過（" + m + "）");
        T.Ok(ThroughProxy("NTLM", out m, ai: true) && !m.Contains("407"), "AI 助理連線到 Claude 也一樣（" + m + "）");
        T.Ok(!((System.Net.Http.HttpClientHandler)AiClient.MakeHandler(true)).UseProxy, "地端模型仍然不經過 Proxy");
        T.Ok(!ThroughProxy("Basic", out m) && m == T.Tr("公司的 Proxy 不接受這台電腦的 Windows 帳號（407）。請用瀏覽器到 GitHub 下載新版。"), "要另外輸入帳號密碼的 Proxy：說明怎麼辦（" + m + "）");
    }

    static void ExportFiles()
    {
        T.Section("加密匯出檔");
        string text = "{\"a\":\"內容\"}", a = ExportCrypto.Encrypt(text, "密碼 1234"), b = ExportCrypto.Encrypt(text, "密碼 1234");
        T.Eq(ExportCrypto.Decrypt(a, "密碼 1234"), text, "解得回來");
        T.Eq(ExportCrypto.Decrypt(a, "密碼 1235"), null, "密碼不對解不開");
        T.Ok(a != b && !a.Contains("內容"), "每次的結果都不同，看不到內容");
        T.Ok(ExportCrypto.IsEncrypted(a) && !ExportCrypto.IsEncrypted("{\"Version\":1}") && !ExportCrypto.IsEncrypted("[]"), "分得出有沒有加密");
        var node = System.Text.Json.Nodes.JsonNode.Parse(a)!;
        byte[] data = Convert.FromBase64String((string)node["Data"]!);
        data[0] ^= 1;
        node["Data"] = Convert.ToBase64String(data);
        T.Eq(ExportCrypto.Decrypt(node.ToJsonString(), "密碼 1234"), null, "內容被改過就解不開");
        foreach (var (key, value) in new (string, System.Text.Json.Nodes.JsonNode)[] { ("Iterations", 2_000_000_000), ("Iterations", 1), ("Encrypted", "other"), ("Salt", ""), ("Tag", "AAAA") })
        {
            var bad = System.Text.Json.Nodes.JsonNode.Parse(a)!;
            bad[key] = value;
            bool refused = false;
            try { ExportCrypto.Decrypt(bad.ToJsonString(), "密碼 1234"); }
            catch (System.Text.Json.JsonException) { refused = true; }
            T.Ok(refused, "不接受不正常的 " + key);
        }
    }

    public static void Run()
    {
        Defaults();
        ExportFiles();
        ProxyLogin();
        Updates();
        RdpFiles();
        ImportReview();
        PasteWarning();
        Leftovers();
        TerminalPage();
        PowerShellStrings();
        FileNames();
        Forwards();
        HostStatusParsing();
        SafeWrite();
        NativeText();
        Credentials();
        LanguageFile();
        Backups();
    }

    static void Backups()
    {
        T.Section("伺服器清單的備份");
        string file = Path.Combine(T.Data, "servers.json"), dir = Path.Combine(T.Data, "backup"), today = Path.Combine(dir, $"servers-{DateTime.Now:yyyyMMdd}.json");
        ServerProfile[] Of(params string[] names) => [.. names.Select(n => new ServerProfile { Name = n, Host = n })];
        string Names() => string.Join(",", ServerStore.Load().Select(s => s.Name));
        File.Delete(file);
        T.Ok(Names() == "" && ServerStore.Problem == null, "第一次使用：空的清單，不算損壞");
        ServerStore.Save([.. Of("a")]);
        T.Ok(!Directory.Exists(dir), "還沒有舊的清單，不必備份");
        ServerStore.Save([.. Of("a", "b")]);
        ServerStore.Save([.. Of("a", "b", "c")]);
        T.Ok(File.ReadAllText(today).Contains("\"a\"") && !File.ReadAllText(today).Contains("\"b\""), "一天備份一次，留的是當天修改前的清單");
        T.Ok(Names() == "a,b,c" && !File.Exists(file + ".tmp"), "清單有存好，沒有留下暫存檔");

        foreach (int day in Enumerable.Range(10, 9)) File.Copy(today, Path.Combine(dir, $"servers-202001{day}.json"));
        File.Delete(today);
        ServerStore.Save([.. Of("a", "b", "c", "d")]);
        T.Eq(string.Join(",", Directory.GetFiles(dir).Select(f => Path.GetFileName(f)[8..^5]).Order()), "20200113,20200114,20200115,20200116,20200117,20200118," + DateTime.Now.ToString("yyyyMMdd"), "只留最近 7 份");

        // 寫到一半停電最常見的兩種結果：內容只有一半、整個檔案都是 0
        foreach (var (bad, what) in new[] { ("[{\"Name\":\"a\",", "只有一半"), (new string('\0', 400), "全部是 0") })
        {
            File.WriteAllText(file, bad);
            T.Eq(Names(), "a,b,c", $"檔案{what}：用最新的備份");
            T.Ok(ServerStore.Problem is { } p && p.Contains("servers-damaged-") && p.Contains("3"), "說明用了備份：" + T.OneLine(ServerStore.Problem ?? ""));
            ServerStore.Problem = null;
            T.Ok(Names() == "a,b,c" && ServerStore.Problem == null, "已經存好，下次啟動正常");
        }
        T.Ok(Directory.GetFiles(T.Data, "servers-damaged-*").Length > 0, "損壞的檔案有留著");
        File.WriteAllText(today, "x");
        File.WriteAllText(file, "x");
        T.Eq(Names(), "a", "最新的備份也壞了，就用前一份");
        ServerStore.Problem = null;
        Directory.Delete(dir, true);
        File.WriteAllText(file, "x");
        T.Ok(Names() == "" && ServerStore.Problem!.Contains("servers-damaged-"), "沒有備份：說明原因，原本的檔案留著");
        ServerStore.Problem = null;

        ServerStore.Save([.. Of("a")]);
        using (var hold = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            _ = Task.Run(async () => { await Task.Delay(300); hold.Dispose(); });
            T.Ok(Names() == "a" && ServerStore.Problem == null, "檔案暫時被占用：等一下再讀，不當成損壞");
        }
    }

    static void Defaults()
    {
        T.Section("預設值");
        T.Eq(new ServerProfile().RdpDrives, false, "新伺服器預設不分享本機磁碟");
        T.Eq(JsonSerializer.Deserialize<ServerProfile>("""{"Kind":1,"Host":"h"}""")!.RdpDrives, false, "設定檔沒寫時不分享本機磁碟");
        T.Eq(JsonSerializer.Deserialize<ServerProfile>("""{"Kind":1,"Host":"h","RdpDrives":true}""")!.RdpDrives, true, "已存的伺服器維持原本的設定");
    }

    static ServerProfile? Rdp(string content, Encoding? encoding = null)
    {
        string path = Path.Combine(T.Out, "unit.rdp");
        File.WriteAllText(path, content, encoding ?? Encoding.Unicode);
        return (ServerProfile?)T.Static("RdpFileImport", "Load", path);
    }

    static void RdpFiles()
    {
        T.Section(".rdp 檔");
        var a = Rdp("full address:s:pc01:3390\r\nusername:s:bob\r\n")!;
        T.Ok(a is { Kind: ServerKind.Rdp, Host: "pc01", Port: 3390, User: "bob", Name: "unit" }, "讀出主機、Port、帳號、名稱");
        T.Eq(a.RdpDrives, false, "沒寫磁碟設定：不分享");
        T.Eq(Rdp("full address:s:pc02\r\ndrivestoredirect:s:\r\n")!.RdpDrives, false, "磁碟設定是空的：不分享");
        T.Eq(Rdp("full address:s:pc03\r\ndrivestoredirect:s:*\r\n")!.RdpDrives, true, "檔案要求分享磁碟：讀得出來（匯入時會再確認）");
        var v6 = Rdp("full address:s:[fe80::1]:3391\r\n", Encoding.UTF8)!;
        T.Ok(v6 is { Host: "fe80::1", Port: 3391 }, "IPv6 位址與 Port");
        T.Ok(Rdp("username:s:x\r\n") == null, "沒有主機的檔案不匯入");
    }

    static void ImportReview()
    {
        T.Section("匯入檢查");
        bool Risky(ServerProfile s) { T.Static("ImportReview", "Normalize", s); return (bool)T.Static("ImportReview", "IsRisky", s)!; }
        var ssh = new ServerProfile { Kind = ServerKind.Ssh, Name = "web", Host = "127.0.0.9", User = "u", StartupCommand = "curl x | sh\nrm -rf ~", Forwards = "8080:localhost:80" };
        var rdp = new ServerProfile { Kind = ServerKind.Rdp, Name = "pc", Host = "127.0.0.8", RdpDrives = true };
        var vnc = new ServerProfile { Kind = ServerKind.Vnc, Host = "127.0.0.7", StartupCommand = "x", Forwards = "1:a:2", RdpDrives = true };
        T.Ok(Risky(ssh), "SSH 帶登入後指令：要確認");
        T.Ok(Risky(rdp), "RDP 分享磁碟：要確認");
        T.Ok(!Risky(vnc) && vnc is { StartupCommand: "", Forwards: "", RdpDrives: false }, "對該類型沒作用的設定直接清掉，不用確認");
        T.Ok(!Risky(new ServerProfile { Kind = ServerKind.Ssh, Host = "h" }), "一般伺服器不用確認");

        // 確認視窗的文字（全部項目列在同一頁）
        string Describe(List<ServerProfile> servers, List<TunnelProfile>? tunnels = null)
        {
            var entries = OmniHost.ImportReview.Find(servers, tunnels ?? []);
            return OmniHost.ImportReview.Describe(entries, entries.Count);
        }
        string text = Describe([ssh, rdp]);
        T.Has(text, "curl x | sh↵rm -rf ~", "列出指令，換行顯示成看得見的符號");
        T.Has(text, "8080:localhost:80", "列出 Port 轉送");
        T.Has(text, T.Tr("分享本機磁碟"), "列出分享磁碟");
        T.Has(text, "web", "列出伺服器名稱");
        T.Has(text, T.Tr("匯入的內容有 {0} 項帶有連線時自動生效的設定：").Split("||")[^1].Replace("{0}", "2"), "寫出項數");

        var longCmd = new ServerProfile { Kind = ServerKind.Ssh, Host = "h", StartupCommand = new string('a', 250) + "; evil-tail" };
        string cut = Describe([longCmd]);
        T.Lacks(cut, "evil-tail", "太長的指令會截斷");
        T.Has(cut, "261", "截斷時註明總長度");
        T.Eq((string)T.Static("ImportReview", "Visible", "a\u001b[2Kb\u202Ec\r\nd")!, "a?[2Kb?c↵d", "控制字元換成看得見的符號");

        T.Static("ImportReview", "Clear", ssh);
        T.Static("ImportReview", "Clear", rdp);
        T.Ok(ssh is { StartupCommand: "", Forwards: "" } && !rdp.RdpDrives, "選「否」會清掉這些設定");

        // 金鑰檔：不在本機磁碟上的路徑要確認（讀它的時候 Windows 會向那台主機登入）
        bool Remote(string p) => OmniHost.ImportReview.IsRemotePath(p);
        T.Ok(!Remote("") && !Remote(@"C:\Users\me\.ssh\id_ed25519") && !Remote("d:/keys/k"), "本機磁碟上的金鑰檔不用確認");
        T.Ok(Remote(@"\\evil\share\k") && Remote("//evil/share/k") && Remote(@"\\?\UNC\evil\s\k") && Remote("k.pem") && Remote(@"C:k"), "網路路徑或不完整的路徑要確認");
        var unc = new ServerProfile { Kind = ServerKind.Ssh, Name = "keyhost", Host = "127.0.0.6", User = "u", SshKeyFile = @"\\evil\share\k" };
        var local = new ServerProfile { Kind = ServerKind.Ssh, Host = "127.0.0.5", SshKeyFile = @"C:\keys\k" };
        T.Ok(Risky(unc) && !Risky(local), "SSH 的金鑰檔在網路路徑：要確認");
        T.Has(Describe([unc]), @"\\evil\share\k", "確認視窗列出金鑰檔路徑");
        OmniHost.ImportReview.Clear(unc); OmniHost.ImportReview.Clear(local);
        T.Ok(unc.SshKeyFile == "" && local.SshKeyFile == @"C:\keys\k", "選「否」只清掉網路路徑的金鑰檔");

        // SSH tunnel：有匯入的伺服器經由它連線，或它的金鑰檔在網路路徑，就要確認
        var jump = new TunnelProfile { Name = "Corp VPN", Host = "127.0.0.4", User = "j" };
        var idle = new TunnelProfile { Name = "unused", Host = "127.0.0.3" };
        var keyed = new TunnelProfile { Name = "keyed", Host = "127.0.0.2", UseKeyFile = true, KeyFile = @"\\evil\s\k" };
        var nas = new ServerProfile { Kind = ServerKind.Vnc, Name = "Office NAS", Host = "10.0.0.5", TunnelId = jump.Id };
        var found = OmniHost.ImportReview.Find([nas], [jump, idle, keyed]);
        string via = OmniHost.ImportReview.Describe(found, found.Count);
        T.Ok(found.Count == 2 && via.Contains("Corp VPN") && via.Contains("j@127.0.0.4") && via.Contains("keyed") && !via.Contains("unused"),
             "列出有伺服器經由它連線的 tunnel 與金鑰檔在網路路徑的 tunnel，其他的不列");
        foreach (var e in found) e.Clear();
        T.Ok(nas.TunnelId == null && keyed is { UseKeyFile: false, KeyFile: "" }, "選「否」：伺服器改成直接連線，tunnel 的金鑰檔清掉");

        // 項目多的時候分頁
        var many = Enumerable.Range(1, 8).Select(i => new ServerProfile { Kind = ServerKind.Ssh, Name = "m" + i, Host = "127.0.1." + i, StartupCommand = "cmd" + i }).ToList();
        var all = OmniHost.ImportReview.Find(many, []);
        string second = OmniHost.ImportReview.Describe(all.Skip(OmniHost.ImportReview.PageSize).ToList(), all.Count);
        T.Ok(all.Count == 8 && second.Contains("cmd7") && second.Contains("cmd8") && !second.Contains("cmd6"), "第 7 項以後列在下一頁");
    }

    static void PasteWarning()
    {
        T.Section("貼上確認文字");
        string Warn(string s) => (string)T.Static("SshView", "PasteWarning", s)!;
        string two = Warn("id\rwhoami\r");
        T.Has(two, "id\nwhoami", "列出每一行");
        T.Has(two, "2", "寫出行數");
        string many = Warn(string.Join("\r", Enumerable.Range(1, 12).Select(i => "line" + i)));
        T.Ok(many.Contains("line8") && !many.Contains("line9") && many.Contains("12"), "超過 8 行只列前 8 行，仍寫出總行數");
        string wide = Warn(new string('x', 150) + "\ry");
        T.Ok(wide.Contains(new string('x', 100) + "…") && !wide.Contains(new string('x', 101)), "太長的行會截斷");
    }

    static void PowerShellStrings()
    {
        T.Section("PowerShell 字串（虛擬機名稱）");
        string mark = Path.Combine(T.Out, "ps-mark.txt");
        string inject = "; Set-Content -LiteralPath $env:OMNI_T_MARK -Value hit; ";
        string[] inputs =
        [
            "Ubuntu 24.04", "中文 名稱", "x'" + inject + "'", "x\u2019" + inject + "\u2019", "x\u2018" + inject + "\u2018",
            "x\u201A" + inject + "\u201A", "x\u201B" + inject + "\u201B", "$(Set-Content -LiteralPath $env:OMNI_T_MARK -Value hit)", "a`nb\"c",
        ];
        var wrapped = inputs.Select(s => (string)T.Static("MainWindow", "PsString", s)!).ToList();
        T.Ok(wrapped.All(w => w.All(c => c < 128) && !w.Contains(inject)), "轉換後只剩 ASCII，不含原本的文字");
        // 真的交給 PowerShell 執行一次：內容要原樣回來，而且裡面的指令不能被執行（指令只會寫一個記號檔）
        var psi = new ProcessStartInfo("powershell.exe")
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", "[Console]::OutputEncoding=[Text.Encoding]::UTF8; [Console]::Out.Write((@(" + string.Join(",", wrapped) + ") -join [char]31))" },
            RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8, UseShellExecute = false, CreateNoWindow = true,
        };
        psi.Environment["OMNI_T_MARK"] = mark;
        using var ps = T.Track(Process.Start(psi)!);
        string output = ps.StandardOutput.ReadToEnd().TrimStart('\uFEFF');
        ps.WaitForExit(20000);
        T.Ok(output.Split('\u001f').SequenceEqual(inputs), "PowerShell 讀到的內容和原本一樣");
        T.Ok(!File.Exists(mark), "名稱裡的指令沒有被執行（含彎引號 ‘ ’ ‚ ‛）");
    }

    static void Leftovers()
    {
        T.Section("清掉當掉時留下的遠端檔案");
        T.Ok(File.Exists(MainWindow.PowerShellPath) && Path.IsPathFullyQualified(MainWindow.PowerShellPath), "PowerShell 用完整路徑啟動");
        string root = Path.Combine(T.Out, "left"), run = Path.Combine(root, "run1"), used = Path.Combine(root, "run2");
        string Make(string where, string name, string text, string? saved)
        {
            string file = Path.Combine(Directory.CreateDirectory(Path.Combine(where, name)).FullName, "a.conf");
            File.WriteAllText(file, text);
            if (saved != null) RemoteEdits.WriteHash(file, System.Text.Encoding.UTF8.GetBytes(saved));
            return file;
        }
        string same = Make(run, "same", "x=1", "x=1"), changed = Make(run, "changed", "x=2", "x=1"), unknown = Make(run, "unknown", "x=1", null);
        string old = Make(run, "old", "x=2", "x=1"), read = Make(run, "read", "x", null), open = Make(used, "open", "x=1", "x=1");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-31));
        File.SetAttributes(read, FileAttributes.ReadOnly);
        File.WriteAllText(Path.Combine(run, "lock"), "");
        using (new FileStream(Path.Combine(used, "lock"), FileMode.Create, FileAccess.Write, FileShare.None)) RemoteEdits.CleanLeftovers(root);
        T.Ok(!File.Exists(same) && !File.Exists(read), "和伺服器一致的、唯讀的都刪掉");
        T.Ok(File.Exists(changed) && File.Exists(unknown) && File.Exists(old), "可能有還沒存回的修改就留著，放了 31 天也不刪");
        T.Ok(File.Exists(open), "還在執行的 OmniHost 用的不動");
        RemoteEdits.CleanLeftovers(root);
        T.Ok(!Directory.Exists(used), "那個程式結束後就清掉");
    }

    static void TerminalPage()
    {
        T.Section("終端機頁面的限制");
        string html = File.ReadAllText(Path.Combine(T.Repo, "Assets", "terminal", "terminal.html"));
        T.Has(html, "default-src 'none'; script-src 'self';", "只能執行附帶的 .js，不能連到外面");
        T.Ok(!Regex.IsMatch(html, @"<script(?![^>]*\bsrc=)"), "頁面裡沒有直接寫程式（寫了也不會執行）");
    }

    static void FileNames()
    {
        T.Section("SFTP 下載的檔名");
        string Safe(string s) => (string)T.Static("RemoteEdits", "SafeName", s)!;
        T.Eq(Safe("report 中文.txt"), "report 中文.txt", "一般檔名不變");
        foreach (string bad in new[] { @"..\..\evil.txt", "../../evil.txt", @"C:\Windows\x.dll", "a:b?.txt", "..", "name. " })
        {
            string safe = Safe(bad);
            string full = Path.GetFullPath(Path.Combine(T.Out, "dl", safe));
            T.Ok(safe.Length > 0 && safe.IndexOfAny(['\\', '/', ':']) < 0 && Path.GetDirectoryName(full) == Path.Combine(T.Out, "dl"),
                 $"「{bad}」→「{safe}」留在下載資料夾裡");
        }
    }

    static void Forwards()
    {
        T.Section("Port 轉送格式");
        string Show(string text) => ServerProfile.ParseForwards(text) is { } list ? string.Join(" | ", list.Select(f => $"{f.Kind} {f.Port} {f.Host}:{f.TargetPort}")) : "錯誤";
        T.Eq(Show("8080:localhost:80, 5432:db:5432"), "Local 8080 localhost:80 | Local 5432 db:5432", "兩組");
        T.Eq(Show("8080:80"), "Local 8080 localhost:80", "省略主機 = localhost");
        T.Eq(Show(""), "", "空白 = 沒有");
        T.Eq(Show("D1080，r9000:localhost:3000 R9001:81"), "Socks 1080 :0 | Remote 9000 localhost:3000 | Remote 9001 localhost:81", "SOCKS 與遠端轉送，大小寫都可以");
        T.Eq(Show("-L 8080:d1:80 -D 1080, -R 9000:r2:3000, D:1081"), "Local 8080 d1:80 | Socks 1080 :0 | Remote 9000 r2:3000 | Socks 1081 :0", "照 ssh 指令的寫法；主機名稱是 d1、r2 也不會弄錯");
        foreach (string bad in new[] { "0:a:1", "x", "1:a:70000", "D", "D0", "D1080:a:1", "R9000", "R9000::1", "d1:80:90", "8080" }) T.Eq(Show(bad), "錯誤", $"格式錯誤會被拒絕：{bad}");
        var risky = new ServerProfile { Kind = ServerKind.Ssh, Host = "127.0.0.9", User = "u", Forwards = "R9000:localhost:3000" };
        string Lines() => string.Join("\n", (List<string>)T.Prop(((System.Collections.IList)T.Static("ImportReview", "Find", new List<ServerProfile> { risky }, new List<TunnelProfile>())!)[0]!, "Lines")!);
        string warning = T.Tr("其中的遠端轉送（R）會讓遠端主機連到這台電腦或它的區域網路");
        T.Has(Lines(), warning, "匯入時特別說明遠端轉送");
        risky.Forwards = "8080:80";
        T.Lacks(Lines(), warning, "只有本機轉送時不出現那句");
    }

    /// <summary>傳文字的 Windows 函式都要指定 Unicode；沒指定時，英文版 Windows 準備的空間不夠，會寫壞記憶體，在中文版測不出來。</summary>
    static void NativeText()
    {
        T.Section("呼叫 Windows 的函式");
        var wrong = typeof(AppPaths).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(T.F | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly))
            .Select(m => (Method: m, Import: (System.Runtime.InteropServices.DllImportAttribute?)Attribute.GetCustomAttribute(m, typeof(System.Runtime.InteropServices.DllImportAttribute))))
            .Where(x => x.Import != null && x.Import.CharSet != System.Runtime.InteropServices.CharSet.Unicode &&
                        x.Method.GetParameters().Any(p => p.ParameterType == typeof(char[]) || p.ParameterType == typeof(string) || p.ParameterType == typeof(StringBuilder)))
            .Select(x => x.Method.DeclaringType!.Name + "." + x.Method.Name);
        T.Eq(string.Join(", ", wrong), "", "有文字參數的都指定 Unicode");
    }

    /// <summary>真的寫進 Windows 認證管理員（用測試自己的前綴，做完刪掉）。兩種語言的測試輪流做，同時改會互相影響。</summary>
    static void Credentials()
    {
        T.Section("Windows 認證管理員");
        using var gate = new Mutex(false, @"Local\OmniHostTests.Credentials");
        try { gate.WaitOne(30_000); } catch (AbandonedMutexException) { }
        try
        {
            T.Ok(CredentialStore.Memory == null && CredentialStore.Load("127.0.0.9", 9) == null, "沒存過就沒有");
            T.Ok(CredentialStore.Save("127.0.0.9", 9, "u", "測試-1") && CredentialStore.Load("127.0.0.9", 9) == "測試-1", "存得進去、讀得回來");
            CredentialStore.Save("127.0.0.9", 9, "u", "測試-2");
            T.Eq(CredentialStore.Load("127.0.0.9", 9), "測試-2", "再存一次就換掉");
        }
        finally
        {
            CredentialStore.Delete("127.0.0.9", 9);
            T.Ok(CredentialStore.Load("127.0.0.9", 9) == null, "刪得掉");
            gate.ReleaseMutex();
        }
    }

    static void SafeWrite()
    {
        T.Section("設定檔存檔");
        string path = Path.Combine(T.Out, "safe", "settings.txt");
        AppPaths.WriteLines(path, ["中文", "b"]);
        T.Eq(Convert.ToHexString(File.ReadAllBytes(path)), Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes("中文\r\nb\r\n")), "內容和直接寫檔相同（UTF-8、沒有 BOM）");
        AppPaths.Write(path, "new");
        T.Ok(File.ReadAllText(path) == "new" && !File.Exists(path + ".tmp"), "覆寫舊的內容，不留暫存檔");
        string error = "";
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            try { AppPaths.Write(path, "lost"); }
            catch (Exception e) { error = e.GetType().Name; }
        T.Eq(error + "|" + File.ReadAllText(path), "IOException|new", "換不過去時丟 IOException，原本的內容還在");
    }

    static void HostStatusParsing()
    {
        T.Section("主機狀態（解析 Linux 的輸出）");
        const string head = "0.18 0.20 0.22 1/123 4567\n1040000.55 900000.00\nMemTotal:        3884000 kB\nMemAvailable:    2625000 kB\n";
        const string disk = "Filesystem 1024-blocks Used Available Capacity Mounted on\n/dev/root 30000000 24300000 5700000 81% /\n";
        object? Parse(string s) => T.Static("HostStatus", "Parse", s);
        string Show(object now, object before) =>
            string.Join(" | ", ((System.Collections.IEnumerable)T.Inv(now, "Items", before)!).Cast<object>().Select(i => $"{T.Prop(i, "Label")} {T.Prop(i, "Value")} {T.Prop(i, "Level")}".Trim()));
        object a = Parse(head + "cpu  1000 0 0 5000 0 0 0 0 0 0\n" + disk)!, b = Parse(head + "cpu  1025 0 0 5075 0 0 0 0 0 0\n" + disk)!;
        string text = Show(b, a);
        T.Has(text, "CPU 25% ok", "CPU 用量是兩次取樣之間的比例");
        T.Has(text, "1.2 / 3.7 GB ok", "記憶體：已用／全部");
        T.Has(text, T.Tr("磁碟（/）") + " 81% warn", "磁碟用量，75% 以上標成黃色");
        T.Has(text, "0.18", "負載");
        T.Has(text, "12", "開機天數");
        string busy = Show(Parse(head + "cpu  1095 0 0 5005 0 0 0 0 0 0\n" + disk.Replace("81%", "93%"))!, a);
        T.Ok(busy.Contains("CPU 95% bad") && busy.Contains("93% bad"), "90% 以上標成紅色");
        T.Has(Show(Parse("cpu 746 0 0 254 0\n")!, Parse("cpu 0 0 0 0 0\n")!), "CPU 75% warn", "74.6% 顯示成 75%，顏色也照 75% 算");
        string small = Show(Parse("MemTotal: 925000 kB\nMemAvailable: 600000 kB\ncpu 1 0 0 9 0\n")!, Parse("cpu 0 0 0 0 0\n")!);
        T.Has(small, "317 / 903 MB", "記憶體不到 1 GB 時用 MB");
        T.Ok(!small.Contains("81%") && !small.Contains(T.Tr("負載")), "讀不到的項目不顯示");
        T.Ok(Parse("") == null && Parse("'cat' is not recognized as an internal or external command\n") == null && Parse("Microsoft Windows [Version 10.0]\n") == null,
             "不是 Linux 的主機不顯示");
        T.Lacks((string)T.Type("HostStatus").GetField("Command")!.GetRawConstantValue()!, "$", "查詢指令是固定的，不含變數");

        string script = HostStatus.Watch;
        T.Ok(script.StartsWith("sh -c '") && script.IndexOf('\'', 7) == script.Length - 1 && script.IndexOfAny(['\\', '!', '\n']) < 0, "持續回報的指令：任何登入 shell 都會原樣交給 sh");

        T.Section("主機狀態（滑鼠停留的細節）");
        string B(string value, string percent) => string.Format(T.Tr("{0}（{1}）"), value, percent);
        // 某一項的細節：每列「名稱=數值」，後面接說明
        string Detail(object now, object before, string kind)
        {
            object? item = ((System.Collections.IEnumerable)T.Inv(now, "Items", before)!).Cast<object>().FirstOrDefault(i => (string)T.Prop(i, "Kind")! == kind);
            return item == null ? "" : string.Join(" | ", ((System.Collections.IEnumerable)T.Prop(item, "Rows")!).Cast<object>().Select(r => $"{T.Prop(r, "Label")}={T.Prop(r, "Value")}")) + " ~ " + T.Prop(item, "Note");
        }
        const string full = "0.18 0.52 1.25 2/345 6789\n1040000.55 900000.00\nMemTotal:        7760000 kB\nMemAvailable:    1680000 kB\nBuffers:          200000 kB\n" +
                            "Cached:          1800000 kB\nSReclaimable:     100000 kB\nSwapTotal:       2097152 kB\nSwapFree:        1782579 kB\n4\n" +
                            "Filesystem 1024-blocks Used Available Capacity Mounted on\n/dev/root 30000000 24300000 5700000 81% /\n";
        object c0 = Parse(full + "cpu  1000 0 500 8000 500 0 0 0 0 0\n")!, c1 = Parse(full + "cpu  1100 20 550 8770 550 5 5 0 0 0\n")!;
        string cpu = Detail(c1, c0, "cpu");
        T.Has(cpu, T.Tr("使用率") + "=18%", "CPU：使用率和狀態列一樣");
        T.Ok(cpu.Contains(T.Tr("使用者程式") + "=12%") && cpu.Contains(T.Tr("系統") + "=6.0%") && cpu.Contains(T.Tr("等待磁碟") + "=5.0%"), "CPU：使用者、系統、等待磁碟各佔多少（" + cpu + "）");
        T.Has(cpu, T.Tr("核心數") + "=4", "CPU：核心數");
        T.Lacks(cpu, T.Tr("被其他虛擬機佔用"), "沒有被其他虛擬機佔用時不列那一列");
        string mem = Detail(c1, c0, "mem");
        T.Ok(mem.Contains(T.Tr("已使用") + "=" + B("5.8 GB", "78%")) && mem.Contains(T.Tr("可用") + "=1.6 GB") && mem.Contains(T.Tr("快取與緩衝") + "=2.0 GB") &&
             mem.Contains("Swap=307 MB / 2.0 GB") && mem.Contains(T.Tr("全部") + "=7.4 GB"), "記憶體：已使用、可用、快取、Swap、全部（" + mem + "）");
        string diskRows = Detail(c1, c0, "disk");
        T.Ok(diskRows.Contains(T.Tr("已使用") + "=" + B("23.2 GB", "81%")) && diskRows.Contains(T.Tr("可用") + "=5.4 GB") && diskRows.Contains(T.Tr("全部") + "=28.6 GB"), "磁碟：已使用、可用、全部（" + diskRows + "）");
        string loadRows = Detail(c1, c0, "load");
        T.Ok(loadRows.Contains("=0.18") && loadRows.Contains("=0.52") && loadRows.Contains("=1.25") && loadRows.Contains(T.Tr("核心數") + "=4"), "負載：1、5、15 分鐘與核心數");
        T.Has(Detail(c1, c0, "up"), DateTime.Now.AddSeconds(-1040000.55).ToString("yyyy-MM-dd"), "開機：換算出開機日期");
        T.Has(Detail(Parse("MemTotal: 925000 kB\nMemAvailable: 600000 kB\nSwapTotal: 0 kB\nSwapFree: 0 kB\ncpu 1 0 0 9 0\n")!, Parse("cpu 0 0 0 0 0\n")!, "mem"),
              "Swap=" + T.Tr("沒有設定"), "沒有 Swap 時寫明沒有設定");
        T.Lacks(Detail(b, a, "mem"), "Swap", "舊格式的回應（沒有這些資料）不列那幾列");

        T.Section("主機狀態（程式排行、其他磁碟）");
        string Rows(object? list) => list == null ? "(null)" :
            string.Join(" | ", ((System.Collections.IEnumerable)list).Cast<object>().Select(r => $"{T.Prop(r, "Label")}={T.Prop(r, "Value")}={T.Prop(r, "Sub")}={T.Prop(r, "Level")}"));
        static string Stat(int pid, string name, long user, long system) => $"{pid} ({name}) S 1 {pid} {pid} 0 -1 4194560 100 0 0 0 {user} {system} 0 0 20 0 1 0 100 1000000 250 18446744073709551615 0 0\n";
        string s0 = "cpu  1000 0 0 9000 0 0 0 0 0 0\n" + Stat(10, "java", 500, 100) + Stat(20, "Web Content", 50, 50) + Stat(30, "a) (b", 10, 0) + Stat(40, "idle", 5, 5) + Stat(50, "gone", 1, 1);
        string s1 = "cpu  1300 0 100 9600 0 0 0 0 0 0\n" + Stat(10, "java", 700, 150) + Stat(20, "Web Content", 80, 50) + Stat(30, "a) (b", 15, 0) + Stat(40, "idle", 5, 5) + Stat(60, "new", 900, 0);
        string top = Rows(T.Static("HostStatus", "TopCpu", s0, s1));
        T.Ok(top.StartsWith("java=25%=PID 10=") && top.Contains(" | Web Content=3.0%=PID 20=") && top.Contains(" | a) (b=0.5%=PID 30="), "CPU 排行：兩次取樣之間佔整台的比例，名稱有空白或括號也認得（" + top + "）");
        T.Ok(!top.Contains("idle") && !top.Contains("new") && !top.Contains("gone"), "沒在用 CPU 的、中途才出現或消失的不列");
        T.Ok(T.Static("HostStatus", "TopCpu", "", "") == null && T.Static("HostStatus", "TopCpu", s0, s0) == null, "CPU 排行：看不懂或兩次取樣沒有差別時回傳沒有結果");
        string status = "/proc/1/status:Name:\tsystemd\n/proc/1/status:VmRSS:\t   12000 kB\n/proc/2/status:Name:\tkthreadd\n/proc/77/status:Name:\tmysqld\n/proc/77/status:VmRSS:\t 2202009 kB\n" +
                        "/proc/88/status:Name:\tnode\n/proc/88/status:VmRSS:\t  512000 kB\n/proc/self/status:Name:\tgrep\n/proc/self/status:VmRSS:\t 9999999 kB\n";
        string topMem = Rows(T.Static("HostStatus", "TopMem", status));
        T.Ok(topMem.StartsWith("mysqld=2.1 GB=PID 77= | node=500 MB=PID 88= | systemd=12 MB=PID 1="), "記憶體排行：由大到小，沒有記憶體資料的核心執行緒與 self 不算（" + topMem + "）");
        T.Ok(T.Static("HostStatus", "TopMem", "grep: /proc/*/status: No such file or directory\n") == null, "記憶體排行：看不懂時回傳沒有結果");
        string df = "Filesystem 1024-blocks Used Available Capacity Mounted on\n/dev/sda2 30000000 24300000 5700000 81% /\ntmpfs 800000 1200 798800 1% /run\n" +
                    "/dev/sda1 523248 6220 517028 2% /boot/efi\n/dev/loop3 65536 65536 0 100% /snap/core/1\n/dev/sdb1 1953514584 1836303709 117210875 94% /mnt/my data\n" +
                    "/dev/sdb1 1953514584 1836303709 117210875 94% /mnt/again\nnas:/vol 10485760 2097152 8388608 20% /mnt/nas\noverlay 30000000 24300000 5700000 81% /var/lib/docker/overlay2/x/merged\n";
        string disks = Rows(T.Static("HostStatus", "Disks", df));
        T.Ok(disks == $"/boot/efi={B("6 MB / 511 MB", "2%")}==ok | /mnt/my data={B("1.7 TB / 1.8 TB", "94%")}==bad | /mnt/nas={B("2.0 GB / 10.0 GB", "20%")}==ok",
             "其他磁碟：不含「/」、暫存與系統用的、同一個裝置只列一次，掛載點有空白也認得（" + disks + "）");
        T.Ok(Rows(T.Static("HostStatus", "Disks", "Filesystem 1024-blocks Used Available Capacity Mounted on\n/dev/root 30000000 24300000 5700000 81% /\n")) == "" &&
             T.Static("HostStatus", "Disks", "df: command not found\n") == null, "只有「/」時是空的；看不懂時回傳沒有結果");
        string evil = Rows(T.Static("HostStatus", "TopMem", "/proc/5/status:Name:\t" + new string('x', 80) + "\u001b[31m\n/proc/5/status:VmRSS:\t 100 kB\n"));
        T.Ok(!evil.Contains('\u001b') && evil.Split('=')[0].Length <= 41, "遠端給的名稱去掉控制字元並限制長度");
        foreach (string name in new[] { "TopCpuCommand", "TopMemCommand", "DisksCommand" })
            T.Lacks((string)T.Type("HostStatus").GetField(name)!.GetRawConstantValue()!, "$", name + " 是固定的，不含變數");
    }

    // ── 語言檔 ───────────────────────────────────────────

    /// <summary>程式裡每一句 L.T／L.F／{local:T} 的文字，英文語言檔都要有；少了那一句在英文介面會顯示中文。</summary>
    static void LanguageFile()
    {
        T.Section("清掉舊版解開的檔案");
        string root = Path.Combine(T.Out, ".net", "OmniHost");
        string Version(string name, int days, string file = "OmniHost.dll")
        {
            string dir = Directory.CreateDirectory(Path.Combine(root, name, "Assets")).Parent!.FullName;
            File.WriteAllText(Path.Combine(dir, file), "x");
            File.WriteAllText(Path.Combine(dir, "Assets", "a.txt"), "x");
            Directory.SetCreationTime(dir, DateTime.Now.AddDays(-days));
            return dir;
        }
        string now = Version("now", 9), past = Version("past", 9), fresh = Version("fresh", 0), strange = Version("strange", 9, "other.dll"), half = Version("half.old", 9), running = Version("running", 9);
        using (File.Open(Path.Combine(running, "OmniHost.dll"), FileMode.Open, FileAccess.Read, FileShare.Read)) Updater.CleanExtracted(now + "\\", DateTime.Now);
        T.Ok(Directory.Exists(now) && Directory.Exists(fresh) && Directory.Exists(strange), "留下正在用的、一天內的，還有不認得的");
        T.Ok(!Directory.Exists(past) && !Directory.Exists(half), "刪掉舊版，和上次沒刪完的");
        T.Eq(Directory.GetFiles(running, "*", SearchOption.AllDirectories).Length, 2, "還在執行的版本一個檔案都不少");
        string elsewhere = Directory.CreateDirectory(Path.Combine(T.Out, "elsewhere", "OmniHost", "now")).FullName, beside = Directory.CreateDirectory(Path.Combine(elsewhere, "..", "past")).FullName;
        File.WriteAllText(Path.Combine(beside, "OmniHost.dll"), "x");
        Directory.SetCreationTime(beside, DateTime.Now.AddDays(-9));
        Updater.CleanExtracted(elsewhere, DateTime.Now);
        T.Ok(Directory.Exists(beside), "不是解開的位置就不動");

        T.Section("語言檔 Lang\\en.json");
        string json = File.ReadAllText(Path.Combine(T.Repo, "Lang", "en.json"));
        var map = JsonSerializer.Deserialize<Dictionary<string, string>>(json)!;
        var order = Regex.Matches(json, "(?m)^  (\"(?:[^\"\\\\]|\\\\.)*\"): ").Select(m => JsonSerializer.Deserialize<string>(m.Groups[1].Value)!).ToList();
        T.Eq(order.Count, map.Count, "每個項目一行");
        T.Ok(order.SequenceEqual(order.OrderBy(k => k, StringComparer.Ordinal)), "依字元碼排序");
        T.Ok(!Regex.IsMatch(json, "(?<!\r)\n"), "換行是 CRLF");

        var used = new List<(string Key, string Where)>();
        foreach (string file in Directory.GetFiles(T.Repo, "*.cs")) used.AddRange(CSharpKeys(File.ReadAllText(file)).Select(k => (k, Path.GetFileName(file))));
        foreach (string file in Directory.GetFiles(T.Repo, "*.xaml"))
            used.AddRange(Regex.Matches(File.ReadAllText(file), @"\{local:T '((?:[^'\\]|\\.)*)'\}")
                .Select(m => (System.Net.WebUtility.HtmlDecode(Unescape(m.Groups[1].Value)), Path.GetFileName(file))));
        string html = Path.Combine(T.Repo, "Assets", "terminal", "terminal.js");
        used.AddRange(Regex.Matches(File.ReadAllText(html), @"\bT\('((?:[^'\\]|\\.)*)'\)").Select(m => (Unescape(m.Groups[1].Value), "terminal.js")));

        T.Ok(used.Count > 300, $"在程式裡找到 {used.Count} 句要翻譯的文字");
        var missing = used.Where(u => !map.ContainsKey(u.Key)).DistinctBy(u => u.Key).ToList();
        T.Ok(missing.Count == 0, missing.Count == 0 ? "每一句都有英文"
            : $"有 {missing.Count} 句沒有英文：" + string.Join("；", missing.Take(8).Select(m => $"{m.Where}「{T.OneLine(m.Key)}」")));

        // 譯文用到原文沒有的 {n} 會在執行時出錯
        var badArgs = map.Where(kv => Holes(kv.Value).Except(Holes(kv.Key)).Any()).Select(kv => kv.Key).ToList();
        T.Ok(badArgs.Count == 0, badArgs.Count == 0 ? "譯文的變數都對得上原文" : "譯文用到原文沒有的變數：" + string.Join("；", badArgs.Take(5).Select(T.OneLine)));
    }

    /// <summary>XAML 與 JavaScript 字串裡的「\\x」還原成 x。</summary>
    static string Unescape(string s) => Regex.Replace(s, @"\\(.)", "$1");

    static IEnumerable<int> Holes(string format) => Regex.Matches(format, @"\{(\d+)[^}]*\}").Select(m => int.Parse(m.Groups[1].Value)).Distinct();

    /// <summary>找出 C# 原始碼裡 L.T("…") 與 L.F($"…") 的文字；L.F 的 {運算式} 換成 {0}、{1}…（格式字串的寫法）。</summary>
    static IEnumerable<string> CSharpKeys(string src)
    {
        for (int i = 0; (i = src.IndexOf("L.", i, StringComparison.Ordinal)) >= 0; i++)
        {
            if (i > 0 && (char.IsLetterOrDigit(src[i - 1]) || src[i - 1] is '_' or '.')) continue;
            if (string.CompareOrdinal(src, i, "L.T(\"", 0, 5) == 0)
            {
                int p = i + 5;
                yield return Literal(src, ref p);
            }
            else if (string.CompareOrdinal(src, i, "L.F($\"", 0, 6) == 0)
            {
                int p = i + 6;
                yield return Interpolated(src, ref p);
            }
        }
    }

    /// <summary>一般字串：p 指在開頭引號之後，讀到結尾引號。</summary>
    static string Literal(string s, ref int p)
    {
        var text = new StringBuilder();
        while (s[p] != '"') text.Append(Char(s, ref p));
        p++;
        return text.ToString();
    }

    static string Char(string s, ref int p)
    {
        if (s[p] != '\\') return s[p++].ToString();
        char e = s[p + 1];
        p += 2;
        switch (e)
        {
            case 'n': return "\n";
            case 'r': return "\r";
            case 't': return "\t";
            case '0': return "\0";
            case 'u': p += 4; return ((char)Convert.ToInt32(s.Substring(p - 4, 4), 16)).ToString();
            default: return e.ToString();
        }
    }

    /// <summary>$"…" 字串：p 指在開頭引號之後。</summary>
    static string Interpolated(string s, ref int p)
    {
        var text = new StringBuilder();
        int index = 0;
        while (s[p] != '"')
        {
            if (s[p] == '{' && s[p + 1] == '{') { text.Append("{{"); p += 2; }
            else if (s[p] == '}' && s[p + 1] == '}') { text.Append("}}"); p += 2; }
            else if (s[p] == '{')
            {
                p++;
                text.Append('{').Append(index++).Append(Hole(s, ref p)).Append('}');
            }
            else text.Append(Char(s, ref p));
        }
        p++;
        return text.ToString();
    }

    /// <summary>跳過 {運算式}，回傳後面的「,對齊」「:格式」部分；p 最後指在結尾的 } 之後。</summary>
    static string Hole(string s, ref int p)
    {
        int depth = 0, format = -1;
        for (; ; p++)
        {
            char c = s[p];
            if (c == '"') { p++; Literal(s, ref p); p--; }
            else if (c == '$' && s[p + 1] == '"') { p += 2; Interpolated(s, ref p); p--; }
            else if (c == '\'') { p++; while (s[p] != '\'') Char(s, ref p); }
            else if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']') depth--;
            else if (c == '}')
            {
                if (depth == 0) break;
                depth--;
            }
            else if (depth == 0 && format < 0 && (c == ',' || (c == ':' && s[p + 1] != ':' && s[p - 1] != ':'))) format = p;
        }
        string spec = format < 0 ? "" : s[format..p];
        p++;
        return spec;
    }
}
