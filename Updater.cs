using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace OmniHost;

/// <summary>
/// 檢查 GitHub 上有沒有新的正式版，並在使用者同意後下載、核對、換掉自己再重新啟動。
/// 只連 GitHub（api.github.com 查版本、github.com 下載），送出的只有一般的網頁要求，不含任何設定或伺服器資料。
/// 新版本要附有簽過章的更新資訊（update.json）才會接受；下載的檔案要和裡面的大小與 SHA-256 相同才會使用。
/// </summary>
static class Updater
{
    public const string Repo = "omni624562/omnihost";
    const string Asset = "OmniHost.exe";
    static readonly string LatestUrl = $"https://api.github.com/repos/{Repo}/releases/latest";
    static readonly string DownloadPrefix = $"https://github.com/{Repo}/releases/download/";
    const long MaxSize = 400L * 1024 * 1024; // 遠大於實際大小（約 70 MB）；超過就當成異常

    /// <summary>一個可下載的版本。</summary>
    public sealed record Release(Version Version, DateTime Published, string PageUrl, string DownloadUrl, string Sha256, long Size, string Notes = "");

    // ── 設定（update.txt：自動檢查、幾天一次、上次檢查的時間） ──

    static readonly string SettingsPath = AppPaths.File("update.txt");
    public static readonly int[] Intervals = [1, 7, 30];

    public static bool AutoCheck { get; set; } = true;
    public static int IntervalDays { get; set; } = 1;
    public static DateTime LastCheck { get; private set; } = DateTime.MinValue;

    static Updater()
    {
        try
        {
            string[] s = File.Exists(SettingsPath) ? File.ReadAllLines(SettingsPath) : [];
            if (s.Length > 0) AutoCheck = s[0] != "0";
            if (s.Length > 1 && int.TryParse(s[1], out int days) && Intervals.Contains(days)) IntervalDays = days;
            if (s.Length > 2 && long.TryParse(s[2], out long ticks) && ticks > 0 && ticks < DateTime.MaxValue.Ticks) LastCheck = new DateTime(ticks, DateTimeKind.Utc);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static void Save()
    {
        try
        {
            AppPaths.WriteLines(SettingsPath, [AutoCheck ? "1" : "0", IntervalDays.ToString(), LastCheck.Ticks.ToString()]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>現在該不該自動檢查：有開、能自己更新，而且距離上次檢查已經超過設定的間隔。</summary>
    public static bool Due(DateTime utcNow) => AutoCheck && CanSelfUpdate && !AppPaths.IsOverridden && utcNow - LastCheck >= TimeSpan.FromDays(IntervalDays);

    // ── 版本 ──

    public static Version Current { get; } = ParseVersion(AboutDialog.Version) ?? new Version(0, 0, 0);

    /// <summary>「v1.2.3」或「1.2.3」→ 版本；帶有預覽版字尾（-beta 等）或格式不對的回傳 null。</summary>
    public static Version? ParseVersion(string? text)
    {
        text = (text ?? "").Trim();
        if (text.StartsWith('v') || text.StartsWith('V')) text = text[1..];
        return text.Length > 0 && text.All(c => char.IsAsciiDigit(c) || c == '.') && Version.TryParse(text, out var v) && v.Build >= 0
            ? new Version(v.Major, v.Minor, v.Build) : null;
    }

    /// <summary>GitHub「最新版本」列出的東西：版本、執行檔，以及簽過章的更新資訊（update.json 與它的簽章）在哪裡。</summary>
    public sealed record Listing(Version Version, DateTime Published, string ExeUrl, string GitHubSha256, string ManifestUrl, string SignatureUrl);

    /// <summary>
    /// 解析 GitHub「最新版本」的回應。草稿、預覽版、沒有 OmniHost.exe，或下載位址不在這個專案的 release 底下的，
    /// 都當成沒有可用的版本（回傳 null）。update.json 與簽章沒有時位址是空字串（那一版不能自動更新）。
    /// </summary>
    public static Listing? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (Flag(root, "draft") || Flag(root, "prerelease")) return null;
            if (ParseVersion(Text(root, "tag_name")) is not { } version) return null;
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
            string exe = "", sha = "", manifest = "", signature = "";
            foreach (var a in assets.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Object) continue;
                string name = Text(a, "name"), url = Text(a, "browser_download_url");
                if (name is not (Asset or ManifestName or SignatureName)) continue;
                if (url != $"{DownloadPrefix}v{version}/{name}") return null; // 只接受這個專案、這一版底下的檔案
                if (name == ManifestName) manifest = url;
                else if (name == SignatureName) signature = url;
                else
                {
                    exe = url;
                    string digest = Text(a, "digest");
                    if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) sha = digest[7..].ToUpperInvariant();
                }
            }
            if (exe.Length == 0) return null;
            DateTime.TryParse(Text(root, "published_at"), System.Globalization.CultureInfo.InvariantCulture,
                              System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var published);
            return new Listing(version, published, exe, sha, manifest, signature);
        }
        catch (JsonException) { return null; }

        static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    }

    // ── 簽章 ──

    const string ManifestName = "update.json", SignatureName = "update.json.sig";
    const int MaxManifest = 256 * 1024;

    /// <summary>
    /// 驗證更新資訊簽章的公鑰（ECDSA P-256，SubjectPublicKeyInfo 的 base64；和版本庫裡的 update-key.pub 是同一把）。
    /// 對應的私鑰只放在 GitHub 的 secret（UPDATE_SIGNING_KEY），發版時用它簽 update.json。
    /// 只有檢查碼時，能改 release 檔案的人可以連檢查碼一起換掉；有簽章就做不到。
    /// </summary>
    internal static string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE7Po8008owtK3HtxP7R+KIIjr812k7S94BmYhVaeLSdhaAt+auzpukr8oL9DWKgJm5AL6+KfFiOcDu2CEnHgBhQ==";

    /// <summary>signature 是不是 PublicKey 對 data 的簽章（ECDSA、SHA-256、DER 格式，openssl dgst -sha256 -sign 產生的）。</summary>
    public static bool Verify(byte[] data, byte[] signature)
    {
        if (PublicKey.Length == 0) return false;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey), out _);
            return key.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception e) when (e is CryptographicException or FormatException) { return false; }
    }

    /// <summary>
    /// 用簽過章的更新資訊（update.json）組出可以下載的版本。簽章不對、內容看不懂、版本和 release 的標籤不同，
    /// 或檢查碼和 GitHub 自己算的不一樣，都丟出 InvalidDataException。signature 是 base64 文字檔的內容。
    /// </summary>
    public static Release Signed(Listing listing, byte[] manifest, byte[] signature)
    {
        byte[] sig;
        try { sig = Convert.FromBase64String(System.Text.Encoding.ASCII.GetString(signature).Trim()); }
        catch (FormatException) { sig = []; }
        if (!Verify(manifest, sig)) throw new InvalidDataException(L.T("更新資訊的簽章不正確，已拒絕這次更新。"));
        try
        {
            using var doc = JsonDocument.Parse(manifest);
            var root = doc.RootElement;
            string hash = (root.GetProperty("sha256").GetString() ?? "").ToUpperInvariant();
            long size = root.GetProperty("size").GetInt64();
            string notes = root.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
            if (ParseVersion(root.GetProperty("version").GetString()) != listing.Version) throw new InvalidDataException(L.T("更新資訊的版本和 release 不一致，已拒絕這次更新。"));
            if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit) || size <= 0 || size > MaxSize ||
                (listing.GitHubSha256.Length > 0 && listing.GitHubSha256 != hash))
                throw new InvalidDataException(L.T("更新資訊的檢查碼不正確，已拒絕這次更新。"));
            return new Release(listing.Version, listing.Published, PageUrl(listing.Version), listing.ExeUrl, hash, size, notes);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException(L.T("更新資訊看不懂，已拒絕這次更新。"));
        }
    }

    /// <summary>更新說明（CHANGELOG 的 Markdown）轉成一般文字：拿掉粗體與程式碼的記號，清單符號換成「・」。只當文字顯示。</summary>
    public static string PlainNotes(string markdown)
    {
        var lines = markdown.Replace("\r", "").Split('\n').Select(line =>
        {
            string t = line.Replace("**", "").Replace("`", "");
            string trimmed = t.TrimStart();
            if (trimmed.StartsWith("- ") || trimmed.StartsWith("* ")) return t[..(t.Length - trimmed.Length)] + "・" + trimmed[2..];
            return trimmed.StartsWith('#') ? trimmed.TrimStart('#').Trim() : t;
        });
        return string.Join("\n", lines).Trim();
    }

    /// <summary>更新說明分成一段一段：「- **標題：** 內文」拆成標題與內文，其他整行都是內文。只當文字顯示。</summary>
    internal static List<(string Title, string Body)> NoteItems(string markdown) => markdown.Replace("\r", "").Split('\n').Where(l => l.Trim().Length > 0).Select(line =>
    {
        var m = System.Text.RegularExpressions.Regex.Match(line, @"^\s*[-*] \*\*(.+?)\*\*(.*)$");
        return m.Success ? (PlainNotes(m.Groups[1].Value).TrimEnd('：', ':'), PlainNotes(m.Groups[2].Value)) : ("", PlainNotes(line));
    }).ToList();

    // ── 更新後第一次開啟時說明改了什麼（updated.txt：第一行版本，其餘是說明） ──

    static readonly string UpdatedPath = AppPaths.File("updated.txt");

    /// <summary>換上新版時記下版本與說明。</summary>
    public static void RememberUpdate(Release r)
    {
        try { File.WriteAllText(UpdatedPath, r.Version.ToString(3) + "\n" + PlainNotes(r.Notes)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>剛更新到目前這一版嗎？是的話回傳那一版的說明（可能是空字串）並清掉記錄；不是就回傳 null。</summary>
    public static string? TakeUpdateNotes()
    {
        try
        {
            if (!File.Exists(UpdatedPath)) return null;
            string[] lines = File.ReadAllLines(UpdatedPath);
            if (lines.Length == 0 || ParseVersion(lines[0]) != Current) return null; // 還沒重新啟動到新版（或又換了別版）：留著
            File.Delete(UpdatedPath);
            return string.Join("\n", lines.Skip(1)).Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static string PageUrl(Version v) => $"https://github.com/{Repo}/releases/tag/v{v.ToString(3)}";

    public static bool IsNewer(Release r) => r.Version > Current;

    // ── 連線 ──

    /// <summary>公司的 Proxy（系統設定的）要求驗證時，用登入 Windows 的帳號，和瀏覽器一樣；不會送給其他網站。測試時換成假的（不連網路）。</summary>
    internal static Func<HttpMessageHandler> MakeHandler = () =>
        new HttpClientHandler { AllowAutoRedirect = true, DefaultProxyCredentials = System.Net.CredentialCache.DefaultCredentials };

    /// <summary>連線失敗的說明；Proxy 不接受 Windows 帳號時，告訴使用者改用瀏覽器下載。</summary>
    public static string Describe(Exception e) =>
        e is HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError } && e.Message.Contains("407")
            ? L.T("公司的 Proxy 不接受這台電腦的 Windows 帳號（407）。請用瀏覽器到 GitHub 下載新版。") : e.Message;

    static HttpClient Client()
    {
        var c = new HttpClient(MakeHandler()) { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("OmniHost/" + Current);
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    /// <summary>
    /// 問 GitHub 最新的正式版。比目前新的版本要有簽過章的更新資訊才算數（回傳的 Release 可以直接下載）；
    /// 不比目前新的只回傳版本（不會下載，也就不必驗證）。
    /// 連不上、回應看不懂或簽章不對時丟出例外（HttpRequestException、TaskCanceledException、InvalidDataException）。
    /// </summary>
    public static async Task<Release> CheckAsync(CancellationToken ct = default)
    {
        using var client = Client();
        string json = await client.GetStringAsync(LatestUrl, ct);
        LastCheck = DateTime.UtcNow;
        Save();
        var listing = Parse(json) ?? throw new InvalidDataException(L.T("GitHub 上最新的版本沒有可以下載的執行檔。"));
        if (listing.Version <= Current) return new Release(listing.Version, listing.Published, PageUrl(listing.Version), "", "", 0);
        if (listing.ManifestUrl.Length == 0 || listing.SignatureUrl.Length == 0)
            throw new InvalidDataException(L.F($"新版本 {listing.Version.ToString(3)} 沒有簽章，不會自動更新。"));
        return Signed(listing, await Small(client, listing.ManifestUrl, ct), await Small(client, listing.SignatureUrl, ct));

        static async Task<byte[]> Small(HttpClient client, string url, CancellationToken ct)
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxManifest) throw new InvalidDataException(L.T("更新資訊看不懂，已拒絕這次更新。"));
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[8192];
            int n;
            while ((n = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + n > MaxManifest) throw new InvalidDataException(L.T("更新資訊看不懂，已拒絕這次更新。"));
                buffer.Write(chunk, 0, n);
            }
            return buffer.ToArray();
        }
    }

    // ── 下載與替換 ──

    /// <summary>這個程式的執行檔。</summary>
    public static string ExePath => Environment.ProcessPath ?? "";

    /// <summary>
    /// 能不能自己更新：要是 publish.ps1 產生的單一執行檔（開發時建置的版本是一整個資料夾，不能只換一個檔）。
    /// 單一執行檔的程式庫包在 exe 裡面（執行時解開到暫存資料夾），所以 exe 旁邊不會有 OmniHost.dll；開發的建置才有。
    /// </summary>
    public static bool CanSelfUpdate { get; } = IsSingleFile(ExePath);

    internal static bool IsSingleFile(string exe) =>
        Path.GetFileName(exe).Equals(Asset, StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(exe) is { Length: > 0 } dir &&
        !File.Exists(Path.Combine(dir, Path.ChangeExtension(Asset, ".dll")));

    /// <summary>已經下載並換上、等重新啟動的版本（這次執行期間）。</summary>
    public static Version? Ready { get; set; }

    static string NewPath => ExePath + ".new";
    static string OldPath => ExePath + ".old";

    /// <summary>
    /// 把新版下載到執行檔旁邊（OmniHost.exe.new），並核對大小與 SHA-256。不符就刪掉並丟出 InvalidDataException。
    /// progress 收到 0～1。
    /// </summary>
    public static async Task DownloadAsync(Release r, IProgress<double>? progress, CancellationToken ct, string? to = null)
    {
        string target = to ?? NewPath; // to：測試用，下載到別的地方
        try
        {
            using var client = Client();
            client.Timeout = Timeout.InfiniteTimeSpan; // 整個下載不設時限，靠 ct 取消
            using var response = await client.GetAsync(r.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(ct))
            await using (var file = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[81920];
                int n;
                while ((n = await source.ReadAsync(buffer, ct)) > 0)
                {
                    total += n;
                    if (total > r.Size) throw new InvalidDataException(L.T("下載的檔案比 GitHub 公布的大，已捨棄。"));
                    sha.AppendData(buffer, 0, n);
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                    progress?.Report((double)total / r.Size);
                }
            }
            if (total != r.Size || Convert.ToHexString(sha.GetHashAndReset()) != r.Sha256)
                throw new InvalidDataException(L.T("下載的檔案和 GitHub 公布的檢查碼不符，已捨棄。"));
        }
        catch
        {
            try { File.Delete(target); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>
    /// 用下載好的新版換掉自己：執行中的檔案不能覆寫但可以改名，所以把自己改名成 .old，再把 .new 改成正式的名稱。
    /// 換不成就還原。換好之後程式照常執行，下次啟動（或使用者選立即重新啟動）就是新版。
    /// </summary>
    public static void Swap()
    {
        string exe = ExePath, old = OldPath;
        File.Delete(old);
        File.Move(exe, old);
        try { File.Move(NewPath, exe); }
        catch
        {
            File.Move(old, exe);
            throw;
        }
    }

    /// <summary>更新後啟動新版時帶的參數：這一次一定重開剛才的分頁。</summary>
    public const string AfterUpdate = "--after-update";

    public static void StartNew() => Process.Start(new ProcessStartInfo(ExePath, AfterUpdate) { UseShellExecute = false });

    /// <summary>啟動時清掉上次更新留下的舊檔（.old）與沒用到的下載（.new）。</summary>
    public static void CleanUp()
    {
        if (!CanSelfUpdate) return;
        foreach (string path in new[] { OldPath, NewPath })
            try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        _ = Task.Run(() => CleanExtracted(AppContext.BaseDirectory, DateTime.Now));
    }

    /// <summary>
    /// 單一執行檔會把內容解開到「%TEMP%\.net\OmniHost\版本代碼」，每一版約 150 MB，.NET 不會自己清。
    /// 刪掉其他版本的，一天內的先留著（可能正在解開）。先改名再刪：還在執行的版本改不了名，就整個不動。
    /// </summary>
    internal static void CleanExtracted(string current, DateTime now)
    {
        var mine = new DirectoryInfo(Path.TrimEndingDirectorySeparator(current));
        if (mine.Parent is not { Name: "OmniHost", Parent.Name: ".net" } root) return;
        const string Leaving = ".old";
        try
        {
            foreach (var dir in root.GetDirectories())
                try
                {
                    if (dir.Name.Equals(mine.Name, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!dir.Name.EndsWith(Leaving, StringComparison.Ordinal))
                    {
                        if (now - dir.CreationTime < TimeSpan.FromDays(1) || !File.Exists(Path.Combine(dir.FullName, "OmniHost.dll"))) continue;
                        dir.MoveTo(dir.FullName + Leaving);
                    }
                    dir.Delete(recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static void OpenPage(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }
}
