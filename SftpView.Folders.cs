using System.IO;
using System.Windows;
using System.Windows.Input;
using Renci.SshNet;

namespace OmniHost;

/// <summary>連同子資料夾一起比較、傳勾選的檔案，以及在遠端找檔案。</summary>
public partial class SftpView
{
    /// <summary>這個分頁打開的視窗，連線結束時一起關。</summary>
    readonly List<Window> _tools = [];

    void ShowTool(Window dlg)
    {
        dlg.Owner = Window.GetWindow(this);
        _tools.Add(dlg);
        dlg.Closed += (_, _) => _tools.Remove(dlg);
        dlg.Show();
    }

    void CloseTools() { foreach (var d in _tools.ToList()) d.Close(); }

    // ── 比較整個資料夾 ───────────────────────────────────

    void CompareFolders_Click(object sender, RoutedEventArgs e)
    {
        if (_sftp is not { } sftp || !Comparing) return;
        if (_tools.OfType<FolderDiffDialog>().FirstOrDefault() is { } open) { open.Activate(); return; }
        var side = _side;
        string left = _localPath, right = _remotePath;
        bool hidden = ShowHiddenToggle.IsChecked == true;
        ShowTool(new FolderDiffDialog(side?.Profile.DisplayName ?? L.T("這台電腦"), Profile.DisplayName, side != null, hidden)
        {
            Scan = (progress, ct) => Task.Run(async () =>
            {
                var there = FolderTree.RemoteAsync(sftp, right, hidden, progress, ct);
                var here = side != null ? FolderTree.RemoteAsync(side.Sftp, left, hidden, null, ct) : Task.Run(() => FolderTree.Local(left, hidden, null, ct));
                await Task.WhenAll(here, there);
                return (await here, await there);
            }),
            Send = (toRight, files) =>
            {
                if (_transferCts != null) return L.T("正在傳其他檔案，等傳完再試");
                if (_sftp != sftp || _side != side) return L.T("連線已經換過，請重新比較");
                _ = SendFoldersAsync(toRight, files, left, right);
                return null;
            },
        });
    }

    /// <summary>傳比較後勾選的檔案，放到另一邊相同的子資料夾。</summary>
    async Task SendFoldersAsync(bool toRight, List<FolderTree.Pair> files, string left, string right)
    {
        var side = _side;
        string root = toRight ? left : right, target = toRight ? right : left;
        FileItem From(FolderTree.Pair p) => (toRight ? p.Left : p.Right)!;
        var existing = new HashSet<string>();
        try
        {
            // 比較後才出現的也要問，所以再看一次。這台電腦不分大小寫，不能只看比較的結果
            if (!toRight && side == null) existing.UnionWith(files.Where(f => Path.Exists(LocalTarget(target, f.Path))).Select(f => f.Path));
            else
            {
                var to = toRight ? _sftp! : side!.Sftp;
                existing.UnionWith(files.Where(f => (toRight ? f.Right : f.Left) != null).Select(f => f.Path));
                foreach (var some in files.Where(f => !existing.Contains(f.Path)).Chunk(8))
                {
                    var there = await Task.WhenAll(some.Select(f => to.ExistsAsync(RemoteJoin(target, f.Path), CancellationToken.None)));
                    existing.UnionWith(some.Where((_, i) => there[i]).Select(f => f.Path));
                }
            }
        }
        catch (Exception ex) { SetEditText(L.F($"無法開啟遠端資料夾：{ex.Message}"), StatusKind.Error); return; }
        string where = toRight ? side != null ? Profile.DisplayName : L.T("遠端") : side?.Profile.DisplayName ?? L.T("本機");
        if (_transferCts != null || AskOverwrite([.. existing], where) is not { } overwrite || _side != side || _transferCts != null) return;
        if (!overwrite) files = [.. files.Where(f => !existing.Contains(f.Path))];
        if (files.Count == 0) return;
        await RunBatchAsync(new()
        {
            Upload = toRight, Target = target, Root = root, Side = side?.Profile,
            Relative = files.ToDictionary(f => From(f).FullPath, f => f.Path),
            Paths = toRight && side == null ? [.. files.Select(f => From(f).FullPath)] : [],
            Items = toRight && side == null ? [] : [.. files.Select(From)],
        });
    }

    /// <summary>遠端的路徑放到這台電腦的哪裡：每一段都換成 Windows 可以用的名稱，不會跑到資料夾外面。</summary>
    static string LocalTarget(string root, string path) => Path.Combine([root, .. path.Split('/').Select(RemoteEdits.SafeName)]);

    /// <summary>先建立中間的資料夾，再回傳檔案要放的位置。</summary>
    static async Task<string> RemoteTargetAsync(SftpClient sftp, string root, string path, HashSet<string> made, CancellationToken ct)
    {
        for (int i = path.IndexOf('/'); i > 0; i = path.IndexOf('/', i + 1))
        {
            string folder = RemoteJoin(root, path[..i]);
            if (made.Add(folder) && !await sftp.ExistsAsync(folder, ct)) await sftp.CreateDirectoryAsync(folder, ct);
        }
        return RemoteJoin(root, path);
    }

    // ── 在遠端找檔案 ─────────────────────────────────────

    /// <summary>篩選有打字時，在清單上方提供「連子資料夾一起找」。</summary>
    void ShowFind()
    {
        string text = RemoteFilter.Text.Trim();
        FindLink.Visibility = Show(text.Length > 0);
        FindLinkText.Text = L.F($"在 {_remotePath} 和子資料夾裡找「{text}」");
    }

    void Find_Click(object sender, RoutedEventArgs e) => OpenFind();

    void RemoteFilter_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; OpenFind(); }
        else Filter_KeyDown(sender, e);
    }

    void OpenFind()
    {
        string text = RemoteFilter.Text.Trim();
        if (_sftp is not { } sftp || text.Length == 0) return;
        foreach (var old in _tools.OfType<FindFilesDialog>().ToList()) old.Close();
        var dlg = new FindFilesDialog(sftp, _remotePath, text);
        dlg.Chosen += path => _ = GoToAsync(path);
        ShowTool(dlg);
    }

    /// <summary>打開所在的資料夾並選取它。</summary>
    async Task GoToAsync(string path)
    {
        if (_closing || _sftp == null) return;
        RemoteFilter.Clear();
        if (path.Split('/')[^1].StartsWith('.')) ShowHiddenToggle.IsChecked = true;
        await ShowRemoteAsync(RemoteParent(path));
        if (RemoteList.Items.Cast<FileItem>().FirstOrDefault(i => i.FullPath == path) is not { } item) return;
        RemoteList.SelectedItem = item;
        RemoteList.ScrollIntoView(item);
        RemoteList.Focus();
    }
}
