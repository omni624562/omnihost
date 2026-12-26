using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace OmniHost;

/// <summary>一個檢查過的查詢指令。Reads = 會讀檔案內容，執行前要使用者按允許。</summary>
public sealed record AiQueryCommand(string Text, IReadOnlyList<string> Args, bool Reads);

/// <summary>
/// AI 可以自己執行的查詢。只有下面列出的指令與選項才算查詢，其他一律拒絕（不看 AI 怎麼說）；
/// 會更改、刪除、連到別的主機、不會結束，或會顯示環境變數的用法都不列。
/// 每個參數都加上引號交給遠端，不經過 shell 解讀，所以也沒有管線、重新導向、變數與萬用字元。
/// </summary>
static partial class AiQuery
{
    public const int MaxRounds = 10, MaxPerRound = 5;
    const int HeadChars = 2_000, TailChars = 4_000;

    /// <summary>
    /// Flags：可以合併的單字母選項；Valued：後面要接值的單字母選項；Longs：-- 開頭的選項，結尾是 = 的要接值；
    /// Operand：不是選項的參數要符合的格式（null = 不接受）。
    /// </summary>
    sealed record Rule(string Flags = "", string Valued = "", string Longs = "", string? Operand = null, bool Reads = false);

    const string Word = @"[\w.@:+,/%=-]+", Any = ".+";

    static readonly Dictionary<string, Rule> Rules = new()
    {
        ["uptime"] = new("ps"), ["whoami"] = new(), ["nproc"] = new(), ["pwd"] = new(), ["id"] = new("unGg", Operand: Word),
        ["hostname"] = new("fI"), ["uname"] = new("asrvmnpio"), ["w"] = new("hs"), ["who"] = new("abH"), ["last"] = new("xFwi", "n"),
        ["free"] = new("bkmghtw"), ["vmstat"] = new(), ["lsmod"] = new(), ["lscpu"] = new(), ["lsusb"] = new("tv"), ["lspci"] = new("vkn"),
        ["df"] = new("hTiakl", "", "human-readable", Any), ["du"] = new("shxkmac", "d", "max-depth= human-readable summarize", Any),
        ["lsblk"] = new("fpamnl", "o"), ["findmnt"] = new("lD", Operand: Any), ["mount"] = new(), ["swapon"] = new("", "", "show"),
        ["ls"] = new("aAlhtrS1dRFinscgoU", "", "all human-readable", Any), ["stat"] = new("L", Operand: Any), ["file"] = new("bL", Operand: Any),
        ["which"] = new("a", Operand: Word),
        ["ps"] = new("eAfFlLHTjw", "opCq", "sort= no-headers", "aux|ax|axu|auxw+|auxf|axf|axjf"), ["pgrep"] = new("aflx", Operand: Word),
        ["ss"] = new("tulnpaeoms46xiH", Operand: @"state|established|listening|and|or|(sport|dport)|=|:\d+|(sport|dport) (=|eq) :\d+"),
        ["netstat"] = new("tulnpaers46i"),
        ["journalctl"] = new("xekbrqam", "unpogtSU", "no-pager since= until= unit= priority= lines= boot disk-usage list-boots reverse output= catalog quiet user dmesg grep="),
        ["dmesg"] = new("Txk", "l", "level= ctime"),
        ["sensors"] = new(), ["nvidia-smi"] = new(), ["timedatectl"] = new(Operand: "status|show"), ["hostnamectl"] = new(Operand: "status"),
        // 會讀檔案內容
        ["cat"] = new("nAET", Operand: Any, Reads: true), ["wc"] = new("lwcm", Operand: Any, Reads: true),
        ["head"] = new("qv0123456789", "nc", "lines= bytes=", Any, true), ["tail"] = new("qv0123456789", "nc", "lines= bytes=", Any, true),
        ["grep"] = new("inEFvcwHhlosx", "ABCm", "ignore-case line-number count max-count= context= after-context= before-context=", Any, true),
        ["crontab"] = new("l", Reads: true),
    };

    /// <summary>有子指令的：第一個參數決定規則。</summary>
    static readonly Dictionary<string, Dictionary<string, Rule>> SubRules = new()
    {
        ["docker"] = new()
        {
            ["ps"] = new("aqsl", "nf", "all no-trunc size quiet filter= format="), ["images"] = new("aq", "f", "all no-trunc quiet filter= format=", Word),
            ["logs"] = new("t", "n", "tail= since= until= timestamps", Word), ["port"] = new(Operand: Word),
            ["info"] = new(), ["version"] = new(),
        },
        ["apt"] = new() { ["list"] = new("", "", "installed upgradable all-versions", Word), ["show"] = new(Operand: Word) },
        ["apt-cache"] = new() { ["policy"] = new(Operand: Word), ["show"] = new(Operand: Word), ["search"] = new(Operand: Word) },
        ["dpkg"] = new() { ["-l"] = new(Operand: Word), ["-s"] = new(Operand: Word), ["-S"] = new(Operand: Any), ["-L"] = new(Operand: Word), ["--print-architecture"] = new() },
        ["pacman"] = new() { ["-Q"] = new(Operand: Word), ["-Qi"] = new(Operand: Word), ["-Ql"] = new(Operand: Word), ["-Qe"] = new() },
        ["rpm"] = new() { ["-qa"] = new(), ["-q"] = new(Operand: Word), ["-qi"] = new(Operand: Word), ["-ql"] = new(Operand: Word) },
        ["snap"] = new() { ["list"] = new(Operand: Word) },
        ["vcgencmd"] = new() { ["measure_temp"] = new(), ["get_throttled"] = new(), ["measure_volts"] = new(Operand: @"\w+"), ["measure_clock"] = new(Operand: @"\w+") },
        ["loginctl"] = new() { ["list-sessions"] = new(), ["list-users"] = new() },
        ["getent"] = new() { ["passwd"] = new(Operand: Word), ["group"] = new(Operand: Word), ["services"] = new(Operand: Word) },
    };

    /// <summary>用整行的格式判斷的。</summary>
    [GeneratedRegex(@"^(ip( -(4|6|br|brief|s|d))*( (a|addr|address|l|link|r|route|n|neigh|rule)( (show|list|ls)(( dev)? [\w.@:-]+)?)?)" +
        @"|lsof( -(n|P|nP|Pn|i(TCP|UDP|tcp|udp)?(:\d+)?|nPi|Pni|sTCP:LISTEN))+( :\d+)?" +
        @"|date( -(u|R|I))*( \+[^\n]*)?" +
        @"|nmcli( (d|dev|device|c|con|connection|g|general)( (status|show))?)?" +
        @"|docker (compose (ps|ls)|system df|(network|volume) ls|stats --no-stream( [\w.-]+)*)" +
        @"|(python3?|node|php|gcc|git|docker|ruby|mysql|mariadb|psql|openssl|podman) --version|nginx -v|java -version|go version|openssl version)$")]
    private static partial Regex Whole();

    static readonly HashSet<string> FindTests = ["-name", "-iname", "-path", "-ipath", "-type", "-size", "-mtime", "-mmin", "-ctime", "-newer", "-maxdepth", "-mindepth",
        "-user", "-group", "-perm", "-empty", "-xdev", "-not", "-o", "-a", "-print", "-ls"];
    static readonly string[] SystemctlVerbs = ["status", "is-active", "is-enabled", "is-failed", "list-units", "list-unit-files", "list-timers", "list-sockets", "list-dependencies"];
    static readonly Rule Systemctl = new("alq", "nt", "failed all full no-pager plain no-legend user state= type= lines=", Word);

    /// <summary>給 AI 看的清單。</summary>
    public static string Names => string.Join("、", Rules.Keys.Concat(SubRules.Keys).Concat(["systemctl", "find", "ip", "lsof", "date", "nmcli"]));

    /// <summary>檢查一行指令；不是允許的查詢就回傳 null。</summary>
    public static AiQueryCommand? Parse(string line)
    {
        line = line.Trim();
        if (line.Length is 0 or > 500 || Tokens(line) is not { Count: > 0 } args) return null;
        if (args.Any(a => a.Contains("environ", StringComparison.OrdinalIgnoreCase))) return null; // 環境變數常放著密碼
        string name = args[0];
        var rest = args.Skip(1).ToList();
        AiQueryCommand Ok(bool reads = false) => new(line, args, reads);

        // 只有 date 的格式（最後一個參數）可以有空白；+ 開頭的只能是最後一個，後面才不會再夾帶別的選項
        if (Whole().IsMatch(string.Join(' ', args)) && args.All(a => a.Length > 0) &&
            args.SkipLast(1).All(a => !a.Contains(' ') && a[0] != '+') && (name == "date" || !args[^1].Contains(' '))) return Ok();
        if (name == "find") return rest.All(a => !a.StartsWith('-') && a.Length > 0 && a != "!" || FindTests.Contains(a) || FindNumber().IsMatch(a)) ? Ok() : null;
        if (name == "systemctl")
        {
            string? verb = rest.FirstOrDefault(a => !a.StartsWith('-'));
            return Allowed(Systemctl, rest, out var units) && (verb == null || units.Count > 0 && units[0] == verb && SystemctlVerbs.Contains(verb)) ? Ok() : null;
        }
        if (SubRules.TryGetValue(name, out var subs))
            return rest.Count > 0 && subs.TryGetValue(rest[0], out var sub) && Allowed(sub, rest.Skip(1).ToList(), out _) ? Ok() : null;
        if (!Rules.TryGetValue(name, out var rule) || !Allowed(rule, rest, out var operands)) return null;
        if (name == "crontab") return rest is ["-l"] ? Ok(true) : null;
        if (!rule.Reads) return Ok();
        // grep 的第一個參數是要找的文字，其他是檔案
        var files = name == "grep" ? operands.Skip(1).ToList() : operands;
        return files.Count > 0 && !files.Any(f => AiFiles.Sensitive(f) || SecretPath().IsMatch(f)) ? Ok(true) : null;
    }

    [GeneratedRegex(@"^[-+]\d+[ckMG]?$")] private static partial Regex FindNumber();
    [GeneratedRegex(@"^/dev/|(^|/)[^/]*_history$|(^|/)\.gnupg/")] private static partial Regex SecretPath();

    static bool Allowed(Rule rule, List<string> args, out List<string> operands)
    {
        operands = [];
        var longs = rule.Longs.Split(' ');
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            bool TakeValue() => ++i < args.Count && args[i].Length > 0 && !args[i].StartsWith('-');
            if (a.Length == 0 || a is "-" or "--") return false;
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                int eq = a.IndexOf('=');
                if (eq > 0 ? !longs.Contains(a[2..(eq + 1)]) : !longs.Contains(a[2..]) && !(longs.Contains(a[2..] + "=") && TakeValue())) return false;
            }
            else if (a[0] == '-')
            {
                for (int j = 1; j < a.Length; j++)
                {
                    if (rule.Flags.Contains(a[j])) continue;
                    if (!rule.Valued.Contains(a[j])) return false;
                    if (j == a.Length - 1 ? !TakeValue() : !a[(j + 1)..].All(char.IsAsciiDigit)) return false; // 黏在一起的值只接受數字
                    break;
                }
            }
            else if (rule.Operand != null && Regex.IsMatch(a, $@"\A(?:{rule.Operand})\z")) operands.Add(a);
            else return false;
        }
        return true;
    }

    /// <summary>拆成參數；有任何要靠 shell 解讀的符號就回傳 null。</summary>
    static List<string>? Tokens(string line)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        bool started = false;
        char quote = '\0';
        foreach (char c in line)
        {
            if (c == '\\' || char.IsControl(c) && c != '\t' || char.GetUnicodeCategory(c) == UnicodeCategory.Format) return null;
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else if (quote == '"' && c is '$' or '`') return null;
                else current.Append(c);
            }
            else if (c is '\'' or '"') (quote, started) = (c, true);
            else if (c is ' ' or '\t')
            {
                if (started) tokens.Add(current.ToString());
                current.Clear();
                started = false;
            }
            else if ("|&;<>()$`*?[]{}~#!".Contains(c)) return null;
            else { current.Append(c); started = true; }
        }
        if (quote != '\0') return null;
        if (started) tokens.Add(current.ToString());
        return tokens;
    }

    /// <summary>回答裡要求執行的查詢（```query 區塊，一行一個）。</summary>
    public static List<string> Find(string answer) =>
        [.. AiClient.Split(answer).Where(p => p.Query).SelectMany(p => p.Text.Split('\n')).Select(l => l.Trim()).Where(l => l.Length > 0)];

    const string RunScript = "cd \"$1\" 2>/dev/null; shift; PATH=\"$PATH:/usr/sbin:/sbin\"; SYSTEMD_PAGER=; PAGER=cat; export PATH SYSTEMD_PAGER PAGER; " +
                             "{ \"$@\" 2>&1 </dev/null; echo \"[exit $?]\"; } | head -c 24000";

    internal static string Command(string folder, AiQueryCommand query) => AiFiles.Command(RunScript, [folder, .. query.Args]);

    /// <summary>在背景執行（不經過終端機），回傳輸出；最多等 15 秒，太長只留頭尾。</summary>
    public static async Task<string> RunAsync(SshClient ssh, Func<SshClient, string> folderOf, AiQueryCommand query, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            string folder = await Task.Run(() => folderOf(ssh), limit.Token);
            using var command = ssh.CreateCommand(Command(folder, query));
            await command.ExecuteAsync(limit.Token);
            string output = Clean(command.Result);
            return output.Length > 0 ? output : L.T("（沒有輸出）");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return L.T("（超過 15 秒沒有完成，已停止等待）"); }
        catch (Exception ex) when (ex is SshException or IOException or ObjectDisposedException or InvalidOperationException) { return L.F($"（執行失敗：{ex.Message}）"); }
    }

    internal static string Clean(string output)
    {
        output = string.Concat(Escape().Replace(output, "").Replace("\r\n", "\n").Where(c => c is '\n' or '\t' || !char.IsControl(c))).Trim('\n');
        return output.Length <= HeadChars + TailChars ? output : output[..HeadChars] + "\n" + L.T("…（太長，中間省略）…") + "\n" + output[^TailChars..];
    }

    [GeneratedRegex(@"\x1B(\[[0-?]*[ -/]*[@-~]|\][^\a\x1B]*(\a|\x1B\\)?|.)")] private static partial Regex Escape();
}
