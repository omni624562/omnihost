using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace OmniHost;

/// <summary>一個正在編輯的遠端檔案：本機暫存檔，加上最後一次和伺服器一致時的內容與檔案狀態。</summary>
sealed class RemoteEdit
{
    public required string Server { get; init; }
    public required string ServerName { get; init; }
    public required string RemotePath { get; init; }
    public required string LocalPath { get; init; }
    /// <summary>最後一次和伺服器一致的內容。</summary>
    public byte[] Saved { get; set { field = value; InDoubt = false; RemoteEdits.WriteHash(LocalPath, value); } } = [];
    /// <summary>正在存回，或存到一半失敗：伺服器上的檔案可能不完整，本機的內容改回 Saved 也不能當成一致。</summary>
    public bool InDoubt { get; set { field = value; if (value) RemoteEdits.ForgetHash(LocalPath); } }
    /// <summary>當時遠端檔案的時間與大小；存回前比對，不同就表示別人改過。</summary>
    public (DateTime time, long size) Remote { get; set; }
    /// <summary>正在存回，或正在詢問使用者。</summary>
    public bool Busy { get; set; }
    /// <summary>有修改還沒存回伺服器（存回失敗、沒連線，或使用者選擇先不存回）。</summary>
    public bool Unsent { get; set; }

    public (DateTime, long) Seen { get; set; }
    public (DateTime, long) Handled { get; set; }

    public string Name => RemotePath[(RemotePath.LastIndexOf('/') + 1)..];

    public (DateTime, long) Stamp() => new FileInfo(LocalPath) is { Exists: true } f ? (f.LastWriteTimeUtc, f.Length) : default;

    /// <summary>本機暫存檔目前的內容；檔案不存在，或編輯程式正在寫入時是 null。</summary>
    public byte[]? ReadLocal()
    {
        try
        {
            using var s = new FileStream(LocalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>本機內容和伺服器上的不同（直接比對內容，剛按下存檔也算）。</summary>
    public bool HasUnsent() => InDoubt ? File.Exists(LocalPath) : ReadLocal() is { } b && !b.AsSpan().SequenceEqual(Saved);
}

/// <summary>
/// 所有正在編輯的遠端檔案。每秒檢查暫存檔有沒有存檔，有就交給同一台伺服器的 SFTP 分頁存回。
/// 不跟著分頁走：斷線或關閉分頁後，重新連線會接著存回；程式結束時才清除暫存檔。
/// </summary>
static class RemoteEdits
{
    static readonly List<RemoteEdit> All = [];
    static readonly List<SftpView> Views = []; // 目前連線中的檔案分頁
    static readonly string Base = Path.Combine(Path.GetTempPath(), "OmniHost"), Root = Path.Combine(Base, Guid.NewGuid().ToString("N")[..8]);
    const string LockName = "lock", HashSuffix = ".sha256";
    static FileStream? _lock; // 開著時表示這個資料夾還在用
    static DispatcherTimer? _timer;

    public static RemoteEdit? Find(string server, string path) => All.Find(e => e.Server == server && e.RemotePath == path);
    /// <summary>關閉後要留在這台電腦上的檔案：還沒存回的修改，和用編輯程式另存在同一個資料夾的檔案。</summary>
    public static List<string> Remaining() => !Directory.Exists(Root) ? [] :
        [.. Directory.GetDirectories(Root).SelectMany(dir => Files(dir).Where(f => !Expendable(f, dir + HashSuffix)))];

    /// <summary>
    /// 伺服器給的檔名轉成本機可用的檔名：Windows 不允許的字元改成底線。
    /// 「\」「:」也會換掉，檔名裡的「..\」或「C:\」才不會寫到指定的資料夾以外。
    /// </summary>
    public static string SafeName(string name)
    {
        string safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).TrimEnd('.', ' ');
        return safe.Length > 0 ? safe : "_";
    }

    /// <summary>每個檔案放在各自的資料夾，檔名才能維持原樣。</summary>
    public static string NewLocalPath(string name)
    {
        string dir = Path.Combine(Root, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        _lock ??= new FileStream(Path.Combine(Root, LockName), FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        return Path.Combine(dir, SafeName(name));
    }

    public static void Add(RemoteEdit edit)
    {
        All.Add(edit);
        if (_timer == null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, _) => Check();
        }
        _timer.Start();
        Mark();
    }

    /// <summary>結束編輯：不再監看，並刪除暫存檔；另存在同一個資料夾的檔案留著。</summary>
    public static void End(RemoteEdit edit)
    {
        All.Remove(edit);
        if (All.Count == 0) _timer?.Stop();
        string dir = Path.GetDirectoryName(edit.LocalPath)!;
        try { File.Delete(edit.LocalPath); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (Files(dir).All(f => f == edit.LocalPath || Expendable(f, dir + HashSuffix))) DeleteEdit(dir);
        Mark();
    }

    public static void Connected(SftpView view)
    {
        Views.Add(view);
        foreach (var e in All.Where(e => e.Server == view.ServerKey && e.Unsent)) e.Handled = default; // 之前沒存回的再試一次
    }

    public static void Disconnected(SftpView view) => Views.Remove(view);

    /// <summary>更新各分頁清單上的「編輯中」標示。</summary>
    public static void Mark()
    {
        foreach (var v in Views) v.MarkEdits();
    }

    static void Check()
    {
        foreach (var e in All.ToList())
        {
            if (e.Busy) continue;
            var stamp = e.Stamp();
            if (stamp == default || stamp == e.Handled) continue;
            // 連續兩次檢查都一樣才算寫完，避免讀到存到一半的檔案
            if (stamp != e.Seen) { e.Seen = stamp; continue; }
            if (e.ReadLocal() is not { } data) continue;
            e.Handled = stamp;
            bool changed = e.InDoubt || !data.AsSpan().SequenceEqual(e.Saved);
            if (e.Unsent != changed) { e.Unsent = changed; Mark(); }
            if (!changed) continue;
            if (Views.Find(v => v.ServerKey == e.Server) is { } view) _ = view.SaveBackAsync(e, data);
            else _ = WarnAsync(e);
        }
    }

    static async Task WarnAsync(RemoteEdit e)
    {
        e.Busy = true;
        await Dispatcher.Yield(); // 訊息視窗開著時，其他檔案照常檢查
        Ask(L.F($"「{e.Name}」有新的修改，但「{e.ServerName}」的檔案分頁沒有連線，所以還沒存回伺服器。\n\n重新開啟這台伺服器的檔案分頁，就會自動存回。"), L.T("還沒存回伺服器"));
        e.Busy = false;
    }

    /// <summary>顯示在主視窗上的訊息；主視窗已關閉時不顯示。</summary>
    public static bool Ask(string text, string title, string? yes = null) =>
        Application.Current?.MainWindow is { IsLoaded: true } main &&
        (yes == null ? MessageBox.Show(main, text, title, MessageBoxButton.OK, MessageBoxImage.Warning)
                     : ConfirmDialog.Ask(main, title, text, yes)) == MessageBoxResult.Yes;

    /// <summary>程式結束：清除暫存檔，還沒存回的留著。</summary>
    public static void CleanUp()
    {
        _timer?.Stop();
        _lock?.Dispose();
        _lock = null;
        if (Directory.Exists(Root)) CleanRun(Root);
    }

    /// <summary>記下和伺服器一致時的內容（只存雜湊），當掉之後才知道留下來的檔案有沒有還沒存回的修改。</summary>
    public static void WriteHash(string local, byte[] data)
    {
        try { File.WriteAllText(Path.GetDirectoryName(local) + HashSuffix, Hash(data)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>不再確定和伺服器一致：留下來的檔案一律當成還沒存回。</summary>
    public static void ForgetHash(string local)
    {
        try { File.Delete(Path.GetDirectoryName(local) + HashSuffix); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static string Hash(byte[] data) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));

    /// <summary>
    /// 清掉以前留下的暫存檔（程式當掉時來不及清）。只刪和伺服器一致的、唯讀開啟的；
    /// 可能有還沒存回的修改就一直留著，不自動刪除。還在執行的 OmniHost 用的資料夾不動。
    /// </summary>
    public static void CleanLeftovers(string? root = null)
    {
        try
        {
            if (!Directory.Exists(root ??= Base)) return;
            foreach (string run in Directory.GetDirectories(root).Where(d => d != Root))
                try
                {
                    File.Delete(Path.Combine(run, LockName)); // 還在用的刪不掉，會丟出例外
                    CleanRun(run);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static void CleanRun(string run)
    {
        try
        {
            foreach (string dir in Directory.GetDirectories(run))
                if (Files(dir).All(f => Expendable(f, dir + HashSuffix))) DeleteEdit(dir);
            if (Directory.GetDirectories(run).Length == 0) DeleteDir(run);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static string[] Files(string dir) => Directory.Exists(dir) ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories) : [];

    /// <summary>刪掉也不會遺失修改：唯讀開啟的，或內容和伺服器一致。讀不到就當成不能刪。</summary>
    static bool Expendable(string file, string hash)
    {
        try { return File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly) || File.Exists(hash) && File.ReadAllText(hash) == Hash(File.ReadAllBytes(file)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static void DeleteEdit(string dir)
    {
        DeleteDir(dir);
        try { File.Delete(dir + HashSuffix); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static void DeleteDir(string dir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); // 唯讀檔要先解除才能刪
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>編輯遠端檔案用的程式，存在設定資料夾的 editor.txt（執行檔路徑）。</summary>
static class EditorStore
{
    static readonly string FilePath = AppPaths.File("editor.txt");

    /// <summary>還沒選過，或選的程式已經不在時是 null。</summary>
    public static string? Load()
    {
        try { return File.Exists(FilePath) && File.ReadAllText(FilePath).Trim() is { Length: > 0 } p && File.Exists(p) ? p : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public static void Save(string path)
    {
        try
        {
            AppPaths.Write(FilePath, path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>編輯程式的名稱；不是常見的那幾個就用檔名。</summary>
    public static string Name(string path) =>
        Installed().FirstOrDefault(i => string.Equals(i.path, path, StringComparison.OrdinalIgnoreCase)).name ?? Path.GetFileNameWithoutExtension(path);

    /// <summary>這台電腦上找得到的編輯程式。</summary>
    public static List<(string name, string path)> Installed()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        (string name, string path)[] known =
        [
            ("VS Code", Path.Combine(local, @"Programs\Microsoft VS Code\Code.exe")),
            ("VS Code", Path.Combine(programs, @"Microsoft VS Code\Code.exe")),
            ("Notepad++", Path.Combine(programs, @"Notepad++\notepad++.exe")),
            (L.T("記事本"), Path.Combine(Environment.SystemDirectory, "notepad.exe")),
        ];
        return known.Where(k => File.Exists(k.path)).DistinctBy(k => k.name).ToList();
    }
}
