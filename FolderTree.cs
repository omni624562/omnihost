using System.ComponentModel;
using System.IO;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace OmniHost;

/// <summary>一個資料夾和裡面所有的子資料夾（這台電腦或遠端）：列出檔案、比較兩邊、找檔案。只讀取，不更改任何檔案。</summary>
public sealed class FolderTree // 需為 public，繫結才讀得到 Pair
{
    public const int MaxFiles = 50_000;
    const int AtOnce = 8;

    /// <summary>檔案，鍵是從最上層算起的路徑，用「/」分隔。</summary>
    public readonly Dictionary<string, FileItem> Files = [];
    public readonly HashSet<string> Folders = [];
    /// <summary>有這個項目但沒有列進來的（隱藏檔、連結、讀不到的資料夾）：不能說成另一邊才有。</summary>
    public readonly HashSet<string> Skipped = [];
    /// <summary>沒有權限讀取的資料夾數、沒有列進來的連結和特殊檔案數。</summary>
    public int Unreadable, Links;

    void Add(string path, FileItem file)
    {
        if (Files.Count >= MaxFiles) throw new IOException(L.F($"超過 {MaxFiles.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} 個檔案，請改選比較小的資料夾"));
        Files[path] = file;
    }

    // ── 列出 ─────────────────────────────────────────────

    public static FolderTree Local(string root, bool hidden, IProgress<int>? progress, CancellationToken ct)
    {
        var tree = new FolderTree();
        void Walk(DirectoryInfo dir, string prefix)
        {
            ct.ThrowIfCancellationRequested();
            List<FileSystemInfo> items;
            try { items = [.. dir.EnumerateFileSystemInfos()]; }
            catch (Exception ex) when (prefix.Length > 0 && ex is IOException or UnauthorizedAccessException) { tree.Skipped.Add(prefix.TrimEnd('/')); tree.Unreadable++; return; }
            foreach (var e in items)
            {
                string path = prefix + e.Name;
                if ((e.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 || !hidden && e.Name.StartsWith('.')) tree.Skipped.Add(path);
                else if (e.LinkTarget != null) { tree.Skipped.Add(path); tree.Links++; }
                else if (e is DirectoryInfo sub) { tree.Folders.Add(path); Walk(sub, path + "/"); }
                else if (e is FileInfo f) tree.Add(path, new() { Name = e.Name, FullPath = e.FullName, Size = f.Length, Modified = f.LastWriteTime });
            }
            progress?.Report(tree.Files.Count);
        }
        Walk(new DirectoryInfo(root), "");
        return tree;
    }

    public static async Task<FolderTree> RemoteAsync(SftpClient sftp, string root, bool hidden, IProgress<int>? progress, CancellationToken ct)
    {
        var tree = new FolderTree();
        var links = new List<(string Path, ISftpFile File)>();
        string start = root.TrimEnd('/') + "/";
        await WalkAsync(sftp, root, (path, f) =>
        {
            path = path[start.Length..];
            if (!hidden && f.Name.StartsWith('.')) tree.Skipped.Add(path);
            else if (f.IsSymbolicLink) links.Add((path, f));
            else if (f.IsDirectory) { tree.Folders.Add(path); return true; }
            else if (f.IsRegularFile) tree.Add(path, new() { Name = f.Name, FullPath = f.FullName, Size = f.Length, Modified = f.LastWriteTime });
            else { tree.Skipped.Add(path); tree.Links++; } // 裝置、管線：讀了會卡住
            return false;
        }, path => { tree.Skipped.Add(path[start.Length..]); tree.Unreadable++; }, _ => progress?.Report(tree.Files.Count), ct);
        // 指向檔案的連結照檔案的內容算；指向資料夾的（可能繞回來）和壞掉的不列
        foreach (var some in links.Chunk(AtOnce))
        {
            var found = await Task.WhenAll(some.Select(async l =>
            {
                try { return await sftp.GetAttributesAsync(l.File.FullName, ct); }
                catch (Exception ex) when (ex is SftpPathNotFoundException or SftpPermissionDeniedException) { return null; }
            }));
            foreach (var (l, a) in some.Zip(found))
                if (a is { IsRegularFile: true }) tree.Add(l.Path, new() { Name = l.File.Name, FullPath = l.File.FullName, Size = a.Size, Modified = a.LastWriteTime });
                else { tree.Skipped.Add(l.Path); tree.Links++; }
        }
        return tree;
    }

    /// <summary>走過遠端的資料夾，同時列好幾個，等回應的時間才不會一直累加。最上層讀不到時丟例外。</summary>
    /// <param name="visit">每個項目呼叫一次（完整路徑、項目），回傳要不要進去這個資料夾。</param>
    /// <param name="denied">沒有權限讀取，或剛好被刪掉的資料夾。</param>
    /// <param name="listed">每列完一個資料夾，目前總共幾個。</param>
    static async Task WalkAsync(SftpClient sftp, string root, Func<string, ISftpFile, bool> visit, Action<string> denied, Action<int> listed, CancellationToken ct)
    {
        async Task<(string Folder, List<ISftpFile> Items, Exception? Error)> List(string folder)
        {
            var items = new List<ISftpFile>();
            try
            {
                await foreach (var f in sftp.ListDirectoryAsync(folder, ct).ConfigureAwait(false))
                    if (f.Name is not ("." or "..")) items.Add(f);
                return (folder, items, null);
            }
            catch (Exception ex) { return (folder, items, ex); }
        }
        var waiting = new Queue<string>([root]);
        var running = new List<Task<(string Folder, List<ISftpFile> Items, Exception? Error)>>();
        for (int count = 0; waiting.Count + running.Count > 0;)
        {
            while (running.Count < AtOnce && waiting.TryDequeue(out var next)) running.Add(List(next));
            var done = await Task.WhenAny(running);
            running.Remove(done);
            var (folder, items, error) = await done;
            ct.ThrowIfCancellationRequested();
            if (error != null && (folder == root || error is not (SftpPermissionDeniedException or SftpPathNotFoundException))) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
            if (error != null) { denied(folder); continue; }
            foreach (var f in items)
            {
                string path = folder.TrimEnd('/') + "/" + f.Name;
                if (visit(path, f)) waiting.Enqueue(path);
            }
            listed(++count);
        }
    }

    // ── 比較 ─────────────────────────────────────────────

    /// <summary>兩邊的一個檔案。Difference 從左邊看：Newer = 左邊較新；Only 時看 Left、Right 哪一個有。</summary>
    public sealed class Pair : INotifyPropertyChanged
    {
        public required string Path { get; init; }
        public FileItem? Left { get; init; }
        public FileItem? Right { get; init; }
        public Difference Difference { get; init; }

        bool _picked;
        public bool Picked
        {
            get => _picked;
            set { if (_picked == value) return; _picked = value; PropertyChanged?.Invoke(this, new(nameof(Picked))); }
        }
        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>一邊是檔案、另一邊是資料夾的不能傳。</summary>
        public bool CanSend => Difference != Difference.Kind;
        public bool ToRight => Left != null && Difference is Difference.Only or Difference.Newer;
        public bool ToLeft => Right != null && Difference is Difference.Only or Difference.Older;
        public string Text => Difference switch
        {
            Difference.Only => Left != null ? L.T("只有左邊有") : L.T("只有右邊有"), Difference.Newer => L.T("左邊較新"), Difference.Older => L.T("右邊較新"),
            Difference.Size => L.T("大小不同"), Difference.Time => L.T("只有時間不同"), _ => L.T("類型不同"),
        };
        public string Tint => Difference switch { Difference.Only => "Only", Difference.Time => "", _ => "Changed" };
        public string LeftText => Describe(Left);
        public string RightText => Describe(Right);
        static string Describe(FileItem? f) => f == null ? "—" : f.SizeText + " · " + f.TimeText;
    }

    /// <summary>不一樣的檔案，依路徑排列；完全相同的不列。任何一邊沒有列進來的項目和它裡面的都不比。</summary>
    public static List<Pair> Compare(FolderTree left, FolderTree right)
    {
        static IEnumerable<string> Parents(string path)
        {
            for (int i = path.LastIndexOf('/'); i > 0; i = path.LastIndexOf('/', i - 1)) yield return path[..i];
        }
        var pairs = new List<Pair>();
        foreach (string path in left.Files.Keys.Union(right.Files.Keys).Order(StringComparer.CurrentCultureIgnoreCase))
        {
            if (Parents(path).Prepend(path).Any(p => left.Skipped.Contains(p) || right.Skipped.Contains(p))) continue;
            FileItem? a = left.Files.GetValueOrDefault(path), b = right.Files.GetValueOrDefault(path);
            var other = a == null ? left : right;
            var difference = a != null && b != null ? SftpView.Compare(a, b)
                : other.Folders.Contains(path) || Parents(path).Any(other.Files.ContainsKey) ? Difference.Kind : Difference.Only;
            if (difference != Difference.Same) pairs.Add(new() { Path = path, Left = a, Right = b, Difference = difference });
        }
        return pairs;
    }

    // ── 找檔案 ───────────────────────────────────────────

    /// <summary>名稱包含這些字，不分大小寫；有 * 或 ? 時整個名稱要符合。</summary>
    public static bool Matches(string name, string text) => text.IndexOfAny(['*', '?']) < 0 ? name.Contains(text, StringComparison.CurrentCultureIgnoreCase)
        : System.Text.RegularExpressions.Regex.IsMatch(name, "^" + System.Text.RegularExpressions.Regex.Escape(text).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
              System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.NonBacktracking);

    /// <summary>在遠端的資料夾和子資料夾裡找名稱符合的檔案和資料夾，包含隱藏的。回傳幾個資料夾讀不到。</summary>
    /// <param name="found">找到一個；回傳 false 就不再找。</param>
    public static async Task<int> FindAsync(SftpClient sftp, string root, string text, Func<ISftpFile, string, bool> found, Action<int> listed, CancellationToken ct)
    {
        int unreadable = 0;
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await WalkAsync(sftp, root, (path, f) =>
            {
                if (!enough.IsCancellationRequested && Matches(f.Name, text) && !found(f, path)) enough.Cancel();
                return f.IsDirectory && !f.IsSymbolicLink && path is not ("/proc" or "/sys" or "/dev"); // 這幾個是系統產生的，不是真的檔案
            }, _ => unreadable++, listed, enough.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return unreadable;
    }
}
