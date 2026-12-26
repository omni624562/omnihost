using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace OmniHost;

/// <summary>遠端的一個檔案：Folder 是找到它時終端機所在的資料夾，Name 是畫面上寫的檔名或路徑。</summary>
public sealed record RemoteFile(string Folder, string Name);

/// <summary>
/// AI 助理的「附上檔案內容」：從選取的文字找出檔名，到遠端確認檔案存在，使用者按了才讀內容。
/// 只讀取、不改任何東西，用目前登入的帳號（不用 sudo）。
/// </summary>
static partial class AiFiles
{
    /// <summary>一個檔案最多附上的字數，太長只附前面。</summary>
    public const int MaxFileChars = 30_000;
    const int MaxBytes = MaxFileChars * 4;
    const int MaxCandidates = 40, MaxShown = 6;

    /// <summary>
    /// 選取的文字裡可能是檔名的部分：ls -l 的那一行取最後的檔名（資料夾不算），其他的每一段都試。
    /// 這裡只是猜，要到遠端確認過才算數。
    /// </summary>
    public static List<string> Candidates(string text)
    {
        var names = new List<string>();
        void Add(string name)
        {
            name = name.Trim().Trim('"', '\'', '`', '「', '」', '(', ')', ',', ';').TrimEnd('*', ':');
            name = LineNumber().Replace(name, ""); // 錯誤訊息常見的「檔案:行號」
            if (name.Length is 0 or > 250 || name is "." or ".." || name.StartsWith('-')) return;
            // 反斜線在不同 shell 的單引號裡意思不同；控制字元與看不見的字元也不該出現在檔名裡
            if (name.Any(c => c == '\\' || char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)) return;
            if (names.Count < MaxCandidates && !names.Contains(name)) names.Add(name);
        }
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd();
            if (LongListing().Match(line) is { Success: true } m)
            {
                if (m.Groups[1].Value is "-" or "l") Add(m.Groups[2].Value.Split(" -> ")[0]);
                continue;
            }
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 1 && line.Length <= 250) Add(line); // 名稱裡有空白
            foreach (string part in parts) Add(part);
        }
        return names;
    }

    [GeneratedRegex(@"^\s*([-dlbcps])[-rwxsStT]{9}[.+@]?\s+\d+\s+\S+\s+\S+\s+[\d.,]+[KMGTP]?\s+(?:\d{4}-\d\d-\d\d\s+\S+|\S+\s+\S+\s+\S+)\s+(.+)$")]
    private static partial Regex LongListing();
    [GeneratedRegex(@"(:\d+)+$")]
    private static partial Regex LineNumber();

    /// <summary>很可能放著密碼或金鑰的檔案，送到雲端前要特別提醒。</summary>
    public static bool Sensitive(string name) => SecretName().IsMatch(name);
    [GeneratedRegex(@"(^|/)(\.env(\..*)?|\.ssh/.*|id_(rsa|dsa|ecdsa|ed25519)|g?shadow-?|\.netrc|\.pgpass|\.my\.cnf|\.htpasswd|\.git-credentials|\.aws/.*|\.kube/config|.*(secret|credential|password|passwd|token).*|.*\.(pem|key|ppk|p12|pfx|kdbx|ovpn))$", RegexOptions.IgnoreCase)]
    private static partial Regex SecretName();

    // 檔名當成參數交給 sh，不拼進程式裡，所以檔名的內容不會被執行
    const string Home = "case $f in \"~/\"*) f=\"$HOME/${f#??}\";; esac; ";
    const string FindScript = "cd \"$1\" 2>/dev/null; shift; i=0; for f; do " + Home + "[ -f \"$f\" ] && echo $i; i=$((i+1)); done; :";
    static readonly string ReadScript = "cd \"$1\" 2>/dev/null; f=$2; " + Home + $"[ -r \"$f\" ] || exit 3; head -c {MaxBytes} < \"$f\"";

    static string Quote(string text) => "'" + text.Replace("'", "'\\''") + "'";
    internal static string Command(string script, params IEnumerable<string> args) => $"sh -c {Quote(script)} sh {string.Join(' ', args.Select(Quote))}";
    internal static string FindCommand(string folder, IEnumerable<string> names) => Command(FindScript, names.Prepend(folder));
    internal static string ReadCommand(RemoteFile file) => Command(ReadScript, file.Folder, file.Name);

    static (string Output, int? Exit) Run(SshClient ssh, string text)
    {
        using var command = ssh.CreateCommand(text);
        command.CommandTimeout = TimeSpan.FromSeconds(10);
        return (command.Execute(), command.ExitStatus);
    }

    static bool IsSshError(Exception ex) => ex is SshException or IOException or ObjectDisposedException or InvalidOperationException or TimeoutException;

    /// <summary>選取的文字裡有哪些是遠端真的有的檔案；查不到（例如遠端是 Windows）回傳空清單。</summary>
    public static async Task<List<RemoteFile>> FindAsync(SshClient ssh, Func<SshClient, string> folderOf, string text)
    {
        var names = Candidates(text);
        if (names.Count == 0) return [];
        try
        {
            return await Task.Run(() =>
            {
                string folder = folderOf(ssh);
                if (folder.Any(c => c == '\\' || char.IsControl(c))) return [];
                return Run(ssh, FindCommand(folder, names)).Output.Split('\n')
                    .Select(l => int.TryParse(l.Trim(), out int i) && i >= 0 && i < names.Count ? names[i] : null).OfType<string>()
                    .Take(MaxShown).Select(n => new RemoteFile(folder, n)).ToList();
            });
        }
        catch (Exception ex) when (IsSshError(ex)) { return []; }
    }

    /// <summary>讀檔案內容（太長只取前面）。讀不到或不是文字檔時丟出 AiException。</summary>
    public static async Task<(string Text, bool Cut)> ReadAsync(SshClient ssh, RemoteFile file)
    {
        string text;
        int? exit;
        try { (text, exit) = await Task.Run(() => Run(ssh, ReadCommand(file))); }
        catch (Exception ex) when (IsSshError(ex)) { throw new AiException(L.F($"讀不到「{file.Name}」：{ex.Message}")); }
        if (exit is not (0 or null)) throw new AiException(L.F($"讀不到「{file.Name}」：沒有權限，或檔案已經不在"));
        bool cut = System.Text.Encoding.UTF8.GetByteCount(text) >= MaxBytes - 4;
        if (cut) text = text.TrimEnd('\uFFFD'); // 最後一個字可能只讀到一半
        if (text.Contains('\0') || text.Count(c => c == '\uFFFD') > text.Length / 100) throw new AiException(L.F($"「{file.Name}」不是 UTF-8 文字檔，沒有附上"));
        text = text.Replace("\r\n", "\n");
        if (text.Trim().Length == 0) throw new AiException(L.F($"「{file.Name}」是空的"));
        return text.Length > MaxFileChars ? (text[..MaxFileChars], true) : (text, cut);
    }
}
