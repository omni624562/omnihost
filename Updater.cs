using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace OmniHost;

/// <summary>
/// 檢查 GitHub 上有沒有新的正式版，並在使用者同意後下載、核對、換掉自己再重新啟動。
/// 只連 GitHub（api.github.com 查版本、github.com 下載），送出的只有一般的網頁要求，不含任何設定或伺服器資料。
/// 下載的檔案要和 GitHub 公布的 SHA-256 相同才會使用。
/// </summary>
static class Updater
{
    public const string Repo = "omni624562/omnihost";
    const string Asset = "OmniHost.exe";
    static readonly string LatestUrl = $"https://api.github.com/repos/{Repo}/releases/latest";
    static readonly string DownloadPrefix = $"https://github.com/{Repo}/releases/download/";
    const long MaxSize = 400L * 1024 * 1024; // 遠大於實際大小（約 70 MB）；超過就當成異常

    /// <summary>一個可下載的版本。</summary>
    public sealed record Release(Version Version, DateTime Published, string PageUrl, string DownloadUrl, string Sha256, long Size);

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
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllLines(SettingsPath, [AutoCheck ? "1" : "0", IntervalDays.ToString(), LastCheck.Ticks.ToString()]);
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

    /// <summary>
    /// 解析 GitHub「最新版本」的回應。草稿、預覽版、沒有 OmniHost.exe、沒有 SHA-256，
    /// 或下載位址不在這個專案的 release 底下的，都當成沒有可用的版本（回傳 null）。
    /// </summary>
    public static Release? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (Flag(root, "draft") || Flag(root, "prerelease")) return null;
            if (ParseVersion(Text(root, "tag_name")) is not { } version) return null;
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
            foreach (var a in assets.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Object || Text(a, "name") != Asset) continue;
                string url = Text(a, "browser_download_url"), digest = Text(a, "digest");
                if (!url.StartsWith(DownloadPrefix, StringComparison.Ordinal) || !url.EndsWith("/" + Asset, StringComparison.Ordinal)) return null;
                if (!digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) return null;
                string hash = digest[7..].ToUpperInvariant();
                if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit)) return null;
                long size = a.TryGetProperty("size", out var sz) && sz.TryGetInt64(out long n) ? n : 0;
                if (size <= 0 || size > MaxSize) return null;
                DateTime.TryParse(Text(root, "published_at"), System.Globalization.CultureInfo.InvariantCulture,
                                  System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var published);
                return new Release(version, published, $"https://github.com/{Repo}/releases/tag/v{version}", url, hash, size);
            }
            return null;
        }
        catch (JsonException) { return null; }

        static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    }

    public static bool IsNewer(Release r) => r.Version > Current;

    // ── 連線 ──

    /// <summary>測試時換成假的（不連網路）。</summary>
    internal static Func<HttpMessageHandler> MakeHandler = () => new HttpClientHandler { AllowAutoRedirect = true };

    static HttpClient Client()
    {
        var c = new HttpClient(MakeHandler()) { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("OmniHost/" + Current);
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    /// <summary>問 GitHub 最新的正式版。連不上或回應看不懂時丟出例外（HttpRequestException、TaskCanceledException、InvalidDataException）。</summary>
    public static async Task<Release> CheckAsync(CancellationToken ct = default)
    {
        using var client = Client();
        string json = await client.GetStringAsync(LatestUrl, ct);
        LastCheck = DateTime.UtcNow;
        Save();
        return Parse(json) ?? throw new InvalidDataException(L.T("GitHub 上最新的版本沒有可以下載的執行檔。"));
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

    public static void StartNew() => Process.Start(new ProcessStartInfo(ExePath) { UseShellExecute = false });

    /// <summary>啟動時清掉上次更新留下的舊檔（.old）與沒用到的下載（.new）。</summary>
    public static void CleanUp()
    {
        if (!CanSelfUpdate) return;
        foreach (string path in new[] { OldPath, NewPath })
            try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static void OpenPage(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }
}
