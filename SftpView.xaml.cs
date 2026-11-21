using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace VncPiViewer;

/// <summary>清單中的一個檔案或資料夾（本機或遠端）。</summary>
public sealed class FileItem
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public bool IsDir { get; init; }
    public long Size { get; init; }
    public DateTime? Modified { get; init; }

    static readonly Brush FolderBrush = new SolidColorBrush(Color.FromRgb(0xDC, 0xB6, 0x7A));
    static readonly Brush FileBrush = new SolidColorBrush(Color.FromRgb(0x88, 0x87, 0x80));
    public string Icon => IsDir ? "" : "";
    public Brush IconBrush => IsDir ? FolderBrush : FileBrush;
    public string SizeText => IsDir ? "" : FormatSize(Size);
    public string TimeText => Modified?.ToString("yyyy/MM/dd HH:mm") ?? "";

    public static string FormatSize(long b) => b switch
    {
        < 1024 => $"{b} B",
        < 1024 * 1024 => $"{b / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{b / 1048576.0:0.#} MB",
        _ => $"{b / 1073741824.0:0.##} GB",
    };
}

/// <summary>
/// SFTP 分頁：左邊本機、右邊遠端，上傳下載（含資料夾）、拖曳、新增資料夾、刪除。
/// 登入方式與 SSH 終端機相同（密碼或金鑰、主機金鑰確認、可經由 tunnel）。
/// </summary>
public partial class SftpView : UserControl, ISessionView
{
    public ServerProfile Profile { get; }
    public TunnelProfile? Tunnel { get; }
    public SessionState State { get; private set; } = SessionState.Connecting;
    public string Detail { get; private set; } = "";
    public string ShortDetail { get; private set; } = "";

    public event Action? Changed;
    public event Action? LoggedIn;
    public event Action? CloseRequested;
    public event Action? ReconnectRequested;

    public Func<string, string, string, bool>? VerifyHostKey { get; init; }
    public Func<string?>? AskPassphrase { get; init; }

    SftpClient? _sftp;
    TunnelLease? _lease;
    bool _closing;
    TaskCompletionSource<string?>? _ended;
    string _localPath = "";   // "" 代表「本機磁碟」清單
    string _remotePath = "/";
    CancellationTokenSource? _transferCts;

    const string RemoteDragFormat = "VncPiViewer.RemoteItems";

    public SftpView(ServerProfile profile, TunnelProfile? tunnel)
    {
        InitializeComponent();
        Profile = profile;
        Tunnel = tunnel;
        RemoteTitle.Text = profile.DisplayName;
        ShortDetail = tunnel == null ? "連線中…" : $"經由 {tunnel.DisplayName} 連線中…";
        ShowOverlay(ShortDetail, profile.Address, buttons: false);
    }

    public async Task RunAsync(string? password, TunnelManager tunnels)
    {
        string? error = null;
        _ended = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            string host = Profile.Host;
            int port = Profile.Port;
            if (Tunnel != null)
            {
                _lease = await tunnels.ForwardAsync(Tunnel, host, port, CancellationToken.None);
                (host, port) = ("127.0.0.1", _lease.LocalPort);
            }
            if (_closing) return;

            var sftp = new SftpClient(SshLogin.Info(Profile, host, port, password, AskPassphrase))
            {
                KeepAliveInterval = TimeSpan.FromSeconds(30),
                OperationTimeout = TimeSpan.FromSeconds(60),
            };
            _sftp = sftp;
            sftp.ErrorOccurred += (_, e) => Dispatcher.BeginInvoke(() => _ended?.TrySetResult(e.Exception.Message));
            await SshLogin.ConnectAsync(sftp, Profile, Tunnel, VerifyHostKey);
            if (_closing) return;

            State = SessionState.Connected;
            LoggedIn?.Invoke();
            Overlay.Visibility = Visibility.Collapsed;
            await ShowLocalAsync(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
            await ShowRemoteAsync(sftp.WorkingDirectory);
            error = await _ended.Task;
        }
        catch (Exception ex)
        {
            error = ex is OperationCanceledException ? null : ex.Message;
        }
        finally
        {
            Cleanup();
            if (!_closing)
            {
                State = SessionState.Ended;
                ShowOverlay(error == null ? "連線已結束" : "連線中斷", error ?? Profile.Address, buttons: true);
                Changed?.Invoke();
            }
        }
    }

    void UpdateDetail()
    {
        Detail = Profile.Address + (Tunnel != null ? $"（經由 {Tunnel.DisplayName}）" : "") + $" · SFTP · {_remotePath}";
        ShortDetail = $"SFTP · {_remotePath}" + (Tunnel != null ? $" · 經由 {Tunnel.DisplayName}" : "");
        Changed?.Invoke();
    }

    // ── 本機清單 ─────────────────────────────────────────

    Task ShowLocalAsync(string path)
    {
        var items = new List<FileItem>();
        try
        {
            if (path.Length == 0)
            {
                foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady))
                    items.Add(new FileItem { Name = d.Name, FullPath = d.RootDirectory.FullName, IsDir = true });
            }
            else
            {
                var dir = new DirectoryInfo(path);
                foreach (var e in dir.EnumerateFileSystemInfos())
                {
                    if ((e.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                    items.Add(new FileItem
                    {
                        Name = e.Name, FullPath = e.FullName, IsDir = e is DirectoryInfo,
                        Size = e is FileInfo f ? f.Length : 0, Modified = e.LastWriteTime,
                    });
                }
                path = dir.FullName;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            SetTransferText($"無法開啟本機資料夾：{ex.Message}");
            LocalPathBox.Text = _localPath;
            return Task.CompletedTask;
        }
        _localPath = path;
        LocalPathBox.Text = path.Length == 0 ? "本機磁碟" : path;
        LocalList.ItemsSource = Sorted(items);
        return Task.CompletedTask;
    }

    static List<FileItem> Sorted(IEnumerable<FileItem> items) =>
        items.OrderByDescending(i => i.IsDir).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    string LocalParent() => _localPath.Length == 0 ? "" : Directory.GetParent(_localPath)?.FullName ?? "";

    void LocalUp_Click(object sender, RoutedEventArgs e) => _ = ShowLocalAsync(LocalParent());
    void LocalRefresh_Click(object sender, RoutedEventArgs e) => _ = ShowLocalAsync(_localPath);

    void LocalPath_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _ = ShowLocalAsync(LocalPathBox.Text.Trim());
    }

    void LocalList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LocalList.SelectedItem is FileItem { IsDir: true } d) _ = ShowLocalAsync(d.FullPath);
    }

    void LocalList_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter when LocalList.SelectedItem is FileItem { IsDir: true } d: _ = ShowLocalAsync(d.FullPath); break;
            case Key.Back: _ = ShowLocalAsync(LocalParent()); break;
            case Key.F5: _ = ShowLocalAsync(_localPath); break;
            case Key.Delete: LocalDelete_Click(sender, e); break;
            default: return;
        }
        e.Handled = true;
    }

    void LocalNewFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_localPath.Length == 0) return;
        var dlg = new NameDialog("新增資料夾", $"在本機「{_localPath}」新增資料夾") { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;
        try { Directory.CreateDirectory(Path.Combine(_localPath, dlg.Value)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SetTransferText($"無法新增資料夾：{ex.Message}"); }
        _ = ShowLocalAsync(_localPath);
    }

    void LocalDelete_Click(object sender, RoutedEventArgs e)
    {
        var items = LocalList.SelectedItems.Cast<FileItem>().ToList();
        if (items.Count == 0 || _localPath.Length == 0) return;
        if (MessageBox.Show(Window.GetWindow(this), $"要把 {Describe(items)} 移到資源回收筒嗎？", "刪除本機項目",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            foreach (var i in items)
            {
                if (i.IsDir)
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(i.FullPath,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                else
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(i.FullPath,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            SetTransferText($"刪除失敗：{ex.Message}");
        }
        _ = ShowLocalAsync(_localPath);
    }

    // ── 遠端清單 ─────────────────────────────────────────

    static string RemoteJoin(string dir, string name) => (dir == "/" ? "" : dir.TrimEnd('/')) + "/" + name;
    static string RemoteParent(string path)
    {
        string p = path.TrimEnd('/');
        int i = p.LastIndexOf('/');
        return i <= 0 ? "/" : p[..i];
    }

    async Task ShowRemoteAsync(string path)
    {
        if (_sftp == null) return;
        var items = new List<FileItem>();
        try
        {
            await foreach (var f in _sftp.ListDirectoryAsync(path, CancellationToken.None))
            {
                if (f.Name is "." or "..") continue;
                items.Add(ToItem(f));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetTransferText($"無法開啟遠端資料夾：{ex.Message}");
            RemotePathBox.Text = _remotePath;
            return;
        }
        _remotePath = path.Length > 1 ? path.TrimEnd('/') : path;
        RemotePathBox.Text = _remotePath;
        RemoteList.ItemsSource = Sorted(items.Where(i => !i.Name.StartsWith('.')).Concat(items.Where(i => i.Name.StartsWith('.'))));
        UpdateDetail();
    }

    static FileItem ToItem(ISftpFile f) => new()
    {
        Name = f.Name, FullPath = f.FullName, IsDir = f.IsDirectory, Size = f.Length, Modified = f.LastWriteTime,
    };

    void RemoteUp_Click(object sender, RoutedEventArgs e) => _ = ShowRemoteAsync(RemoteParent(_remotePath));
    void RemoteRefresh_Click(object sender, RoutedEventArgs e) => _ = ShowRemoteAsync(_remotePath);

    void RemotePath_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _ = ShowRemoteAsync(RemotePathBox.Text.Trim());
    }

    void RemoteList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RemoteList.SelectedItem is FileItem { IsDir: true } d) _ = ShowRemoteAsync(d.FullPath);
    }

    void RemoteList_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter when RemoteList.SelectedItem is FileItem { IsDir: true } d: _ = ShowRemoteAsync(d.FullPath); break;
            case Key.Back: _ = ShowRemoteAsync(RemoteParent(_remotePath)); break;
            case Key.F5: _ = ShowRemoteAsync(_remotePath); break;
            case Key.Delete: RemoteDelete_Click(sender, e); break;
            default: return;
        }
        e.Handled = true;
    }

    async void RemoteNewFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_sftp == null) return;
        var dlg = new NameDialog("新增資料夾", $"在遠端「{_remotePath}」新增資料夾") { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;
        try { await _sftp.CreateDirectoryAsync(RemoteJoin(_remotePath, dlg.Value), CancellationToken.None); }
        catch (Exception ex) when (ex is not OperationCanceledException) { SetTransferText($"無法新增資料夾：{ex.Message}"); }
        await ShowRemoteAsync(_remotePath);
    }

    async void RemoteDelete_Click(object sender, RoutedEventArgs e)
    {
        var items = RemoteList.SelectedItems.Cast<FileItem>().ToList();
        if (items.Count == 0 || _sftp == null) return;
        if (MessageBox.Show(Window.GetWindow(this), $"要永久刪除遠端的 {Describe(items)} 嗎？\n\n遠端刪除無法復原。", "刪除遠端項目",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await RunTransferAsync("刪除", async ct =>
        {
            foreach (var i in items) await DeleteRemoteAsync(i, ct);
        });
    }

    async Task DeleteRemoteAsync(FileItem item, CancellationToken ct)
    {
        SetTransferText($"刪除：{item.FullPath}");
        if (item.IsDir)
        {
            var children = new List<FileItem>();
            await foreach (var f in _sftp!.ListDirectoryAsync(item.FullPath, ct))
                if (f.Name is not ("." or "..")) children.Add(ToItem(f));
            foreach (var c in children) await DeleteRemoteAsync(c, ct);
            await _sftp.DeleteDirectoryAsync(item.FullPath, ct);
        }
        else await _sftp!.DeleteFileAsync(item.FullPath, ct);
    }

    static string Describe(List<FileItem> items) =>
        items.Count == 1 ? $"「{items[0].Name}」" : $"「{items[0].Name}」等 {items.Count} 個項目";

    // ── 上傳／下載 ───────────────────────────────────────

    void Upload_Click(object sender, RoutedEventArgs e) =>
        _ = UploadAsync(LocalList.SelectedItems.Cast<FileItem>().Select(i => i.FullPath).ToList());

    void Download_Click(object sender, RoutedEventArgs e) =>
        _ = DownloadAsync(RemoteList.SelectedItems.Cast<FileItem>().ToList());

    long _doneBytes, _totalBytes;

    async Task UploadAsync(List<string> paths)
    {
        if (_sftp == null || paths.Count == 0 || _transferCts != null) return;
        string target = _remotePath;
        // 目標已有同名項目時先問
        var names = paths.Select(p => Path.GetFileName(p.TrimEnd('\\'))).ToList();
        var existing = new List<string>();
        foreach (var n in names)
            if (await _sftp.ExistsAsync(RemoteJoin(target, n), CancellationToken.None)) existing.Add(n);
        bool? overwrite = AskOverwrite(existing, "遠端");
        if (overwrite == null) return;

        await RunTransferAsync("上傳", async ct =>
        {
            _totalBytes = paths.Sum(LocalSize);
            foreach (var p in paths)
            {
                string name = Path.GetFileName(p.TrimEnd('\\'));
                if (existing.Contains(name) && overwrite == false) continue;
                await UploadItemAsync(p, RemoteJoin(target, name), ct);
            }
        });
    }

    static long LocalSize(string path) =>
        Directory.Exists(path)
            ? new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length)
            : File.Exists(path) ? new FileInfo(path).Length : 0;

    async Task UploadItemAsync(string local, string remote, CancellationToken ct)
    {
        if (Directory.Exists(local))
        {
            if (!await _sftp!.ExistsAsync(remote, ct)) await _sftp.CreateDirectoryAsync(remote, ct);
            foreach (var e in new DirectoryInfo(local).EnumerateFileSystemInfos())
                await UploadItemAsync(e.FullName, RemoteJoin(remote, e.Name), ct);
            return;
        }
        string name = Path.GetFileName(local);
        long before = _doneBytes;
        await using var input = File.OpenRead(local);
        var progress = new Progress<UploadFileProgressReport>(r => ReportProgress(name, before + (long)r.TotalBytesUploaded));
        await _sftp!.UploadFileAsync(input, remote, true, progress, ct);
        _doneBytes = before + input.Length;
    }

    async Task DownloadAsync(List<FileItem> items)
    {
        if (_sftp == null || items.Count == 0 || _transferCts != null || _localPath.Length == 0) return;
        string target = _localPath;
        var existing = items.Where(i => Path.Exists(Path.Combine(target, i.Name))).Select(i => i.Name).ToList();
        bool? overwrite = AskOverwrite(existing, "本機");
        if (overwrite == null) return;

        await RunTransferAsync("下載", async ct =>
        {
            _totalBytes = 0;
            foreach (var i in items) _totalBytes += await RemoteSizeAsync(i, ct);
            foreach (var i in items)
            {
                if (existing.Contains(i.Name) && overwrite == false) continue;
                await DownloadItemAsync(i, Path.Combine(target, i.Name), ct);
            }
        });
    }

    async Task<long> RemoteSizeAsync(FileItem item, CancellationToken ct)
    {
        if (!item.IsDir) return item.Size;
        long sum = 0;
        await foreach (var f in _sftp!.ListDirectoryAsync(item.FullPath, ct))
            if (f.Name is not ("." or "..") && !f.IsSymbolicLink) sum += await RemoteSizeAsync(ToItem(f), ct);
        return sum;
    }

    async Task DownloadItemAsync(FileItem item, string local, CancellationToken ct)
    {
        if (item.IsDir)
        {
            Directory.CreateDirectory(local);
            var children = new List<FileItem>();
            await foreach (var f in _sftp!.ListDirectoryAsync(item.FullPath, ct))
                if (f.Name is not ("." or "..") && !(f.IsSymbolicLink && f.IsDirectory)) children.Add(ToItem(f));
            foreach (var c in children) await DownloadItemAsync(c, Path.Combine(local, c.Name), ct);
            return;
        }
        long before = _doneBytes;
        try
        {
            await using var output = File.Create(local);
            var progress = new Progress<DownloadFileProgressReport>(r => ReportProgress(item.Name, before + (long)r.TotalBytesDownloaded));
            await _sftp!.DownloadFileAsync(item.FullPath, output, progress, ct);
        }
        catch
        {
            try { File.Delete(local); } catch (IOException) { } // 不留下下載一半的檔案
            throw;
        }
        _doneBytes = before + item.Size;
    }

    /// <summary>有同名項目時詢問：true = 覆寫、false = 略過同名項目、null = 取消。</summary>
    bool? AskOverwrite(List<string> existing, string where)
    {
        if (existing.Count == 0) return true;
        string list = string.Join("\n", existing.Take(8).Select(n => "・" + n)) + (existing.Count > 8 ? $"\n…等 {existing.Count} 個" : "");
        var r = MessageBox.Show(Window.GetWindow(this),
            $"{where}已有同名項目：\n\n{list}\n\n是：覆寫　否：略過這些項目，其餘照常傳輸　取消：不傳輸", "已有同名項目",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return r switch { MessageBoxResult.Yes => true, MessageBoxResult.No => false, _ => null };
    }

    /// <summary>執行一批傳輸：顯示進度、可取消，結束後重新整理兩邊清單。</summary>
    async Task RunTransferAsync(string what, Func<CancellationToken, Task> work)
    {
        _transferCts = new CancellationTokenSource();
        _doneBytes = _totalBytes = 0;
        _lastUiTick = -1000;
        UploadButton.IsEnabled = DownloadButton.IsEnabled = false;
        TransferProgress.Value = 0;
        TransferProgress.Visibility = CancelTransferButton.Visibility = Visibility.Visible;
        string result;
        try
        {
            _transferClock.Restart();
            await work(_transferCts.Token);
            double secs = _transferClock.Elapsed.TotalSeconds;
            result = _doneBytes > 0 && secs > 0
                ? $"{what}完成：{FileItem.FormatSize(_doneBytes)}，{secs:0.0} 秒，平均 {FileItem.FormatSize((long)(_doneBytes / secs))}/s"
                : $"{what}完成";
        }
        catch (OperationCanceledException) { result = $"已取消{what}"; }
        catch (Exception ex) { result = $"{what}失敗：{ex.Message}"; }
        finally
        {
            _transferCts.Dispose();
            _transferCts = null;
            UploadButton.IsEnabled = DownloadButton.IsEnabled = true;
            TransferProgress.Visibility = CancelTransferButton.Visibility = Visibility.Collapsed;
        }
        SetTransferText(result);
        await ShowLocalAsync(_localPath);
        await ShowRemoteAsync(_remotePath);
    }

    // 進度每 32KB 回報一次，高速時每秒上千次；畫面只需每秒更新約 8 次
    readonly System.Diagnostics.Stopwatch _transferClock = new();
    long _lastUiTick = -1000;

    void ReportProgress(string name, long done)
    {
        long now = _transferClock.ElapsedMilliseconds;
        if (now - _lastUiTick < 120) return;
        _lastUiTick = now;
        double pct = _totalBytes > 0 ? 100.0 * done / _totalBytes : 0;
        double speed = now > 0 ? done / (now / 1000.0) : 0;
        TransferProgress.Value = pct;
        SetTransferText($"傳輸中：{name}　{FileItem.FormatSize(done)} / {FileItem.FormatSize(_totalBytes)}（{pct:0}%）　{FileItem.FormatSize((long)speed)}/s");
    }

    void SetTransferText(string text) => TransferText.Text = text;

    void CancelTransfer_Click(object sender, RoutedEventArgs e) => _transferCts?.Cancel();

    // ── 拖曳 ─────────────────────────────────────────────

    Point _dragStart;
    bool _dragArmed;

    void List_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 只有按在項目上才準備拖曳（按在捲軸、欄位標題上不算）
        _dragArmed = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject) != null;
        _dragStart = e.GetPosition(null);
    }

    void List_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragArmed || e.LeftButton != MouseButtonState.Pressed) return;
        var d = e.GetPosition(null) - _dragStart;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragArmed = false;
        var list = (ListView)sender;
        var items = list.SelectedItems.Cast<FileItem>().ToList();
        if (items.Count == 0 || _transferCts != null) return;
        var data = new DataObject();
        if (list == LocalList)
        {
            if (_localPath.Length == 0) return;
            data.SetData(DataFormats.FileDrop, items.Select(i => i.FullPath).ToArray());
        }
        else data.SetData(RemoteDragFormat, items);
        DragDrop.DoDragDrop(list, data, DragDropEffects.Copy);
    }

    static T? FindAncestor<T>(DependencyObject? o) where T : DependencyObject
    {
        while (o != null && o is not T) o = o is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(o) : LogicalTreeHelper.GetParent(o);
        return o as T;
    }

    // 拖到遠端：本機清單或檔案總管的檔案 → 上傳
    void RemoteList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && _transferCts == null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void RemoteList_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) _ = UploadAsync(paths.ToList());
    }

    // 拖到本機：遠端清單的項目 → 下載
    void LocalList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(RemoteDragFormat) && _transferCts == null && _localPath.Length > 0
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void LocalList_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(RemoteDragFormat) is List<FileItem> items) _ = DownloadAsync(items);
    }

    // ── 分頁共同介面 ─────────────────────────────────────

    public void Close()
    {
        _closing = true;
        _transferCts?.Cancel();
        _ended?.TrySetResult(null);
        Cleanup();
    }

    void Cleanup()
    {
        try { _sftp?.Dispose(); } catch (Exception) { }
        _sftp = null;
        _lease?.Dispose();
        _lease = null;
    }

    void ShowOverlay(string title, string text, bool buttons)
    {
        OverlayTitle.Text = title;
        OverlayText.Text = text;
        OverlayButtons.Visibility = buttons ? Visibility.Visible : Visibility.Collapsed;
        Overlay.Visibility = Visibility.Visible;
    }

    void Reconnect_Click(object sender, RoutedEventArgs e) => ReconnectRequested?.Invoke();
    void CloseTab_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    public void FocusScreen() => RemoteList.Focus();
    public void ScheduleResize() { }
}
