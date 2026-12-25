using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OmniHost;

/// <summary>不必開視窗的檢查：預設值、匯入、確認文字、PowerShell 字串、檔名、語言檔。</summary>
static class UnitTests
{
    public static void Run()
    {
        Defaults();
        RdpFiles();
        ImportReview();
        PasteWarning();
        PowerShellStrings();
        FileNames();
        Forwards();
        HostStatusParsing();
        LanguageFile();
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
        T.Ok(ServerProfile.ParseForwards("8080:localhost:80, 5432:db:5432") is [(8080, "localhost", 80), (5432, "db", 5432)], "兩組");
        T.Ok(ServerProfile.ParseForwards("8080:80") is [(8080, "localhost", 80)], "省略主機 = localhost");
        T.Ok(ServerProfile.ParseForwards("") is { Count: 0 }, "空白 = 沒有");
        T.Ok(ServerProfile.ParseForwards("0:a:1") == null && ServerProfile.ParseForwards("x") == null && ServerProfile.ParseForwards("1:a:70000") == null, "格式錯誤會被拒絕");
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
    }

    // ── 語言檔 ───────────────────────────────────────────

    /// <summary>程式裡每一句 L.T／L.F／{local:T} 的文字，英文語言檔都要有；少了那一句在英文介面會顯示中文。</summary>
    static void LanguageFile()
    {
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
        string html = Path.Combine(T.Repo, "Assets", "terminal", "terminal.html");
        used.AddRange(Regex.Matches(File.ReadAllText(html), @"\bT\('((?:[^'\\]|\\.)*)'\)").Select(m => (Unescape(m.Groups[1].Value), "terminal.html")));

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
