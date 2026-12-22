using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace RemoteHub;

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
    static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".heic", ".svg", ".ico" };
    static readonly HashSet<string> DocExt = new(StringComparer.OrdinalIgnoreCase)
        { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".md", ".csv", ".odt", ".rtf", ".html", ".htm" };
    // 資料夾、圖片、文件、其他檔案各用不同圖示
    public string Icon => IsDir ? ""
        : ImageExt.Contains(Path.GetExtension(Name)) ? ""
        : DocExt.Contains(Path.GetExtension(Name)) ? ""
        : "";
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

    const string RemoteDragFormat = "RemoteHub.RemoteItems";

    public SftpView(ServerProfile profile, TunnelProfile? tunnel)
    {
        InitializeComponent();
        Profile = profile;
        Tunnel = tunnel;
        // 選取列：系統強調色的淡色底（淺色、深色主題都看得清楚）
        var accent = TryFindResource("SystemAccentColor") is Color c ? c : Color.FromRgb(0x00, 0x78, 0xD4);
        Resources["SelectedRowBrush"] = new SolidColorBrush(accent) { Opacity = 0.28 };
        UpdateTransferButtons();
        ShortDetail = tunnel == null ? L.T("連線中…") : L.F($"經由 {tunnel.DisplayName} 連線中…");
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
                ShowOverlay(error == null ? L.T("連線已結束") : L.T("連線中斷"), error ?? Profile.Address, buttons: true);
                Changed?.Invoke();
            }
        }
    }

    void UpdateDetail()
    {
        Detail = Profile.Address + (Tunnel != null ? L.F($"（經由 {Tunnel.DisplayName}）") : "") + $" · SFTP · {_remotePath}";
        ShortDetail = $"SFTP · {_remotePath}" + (Tunnel != null ? L.F($" · 經由 {Tunnel.DisplayName}") : "");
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
            SetTransferText(L.F($"無法開啟本機資料夾：{ex.Message}"), StatusKind.Error);
            return Task.CompletedTask;
        }
        _localPath = path;
        LocalPathBox.Text = path;
        BuildLocalCrumbs();
        LocalList.ItemsSource = Sorted(items);
        UpdateTransferButtons();
        return Task.CompletedTask;
    }

    // ── 路徑列（可點的每一段；點空白處改成輸入框）──────────

    void BuildLocalCrumbs()
    {
        var parts = new List<(string label, string path)> { (L.T("本機"), "") };
        if (_localPath.Length > 0)
        {
            string root = Path.GetPathRoot(_localPath) ?? _localPath;
            parts.Add((root.TrimEnd('\\'), root));
            string acc = root;
            foreach (var seg in _localPath[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
                parts.Add((seg, acc = Path.Combine(acc, seg)));
        }
        BuildCrumbs(LocalCrumbs, LocalCrumbScroll, parts, p => _ = ShowLocalAsync(p), L.T("本機路徑"));
    }

    void BuildRemoteCrumbs()
    {
        var parts = new List<(string label, string path)> { (Profile.DisplayName, "/") };
        string acc = "";
        foreach (var seg in _remotePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
            parts.Add((seg, acc = acc + "/" + seg));
        BuildCrumbs(RemoteCrumbs, RemoteCrumbScroll, parts, p => _ = ShowRemoteAsync(p), L.T("遠端路徑"));
    }

    void BuildCrumbs(StackPanel panel, ScrollViewer scroll, List<(string label, string path)> parts, Action<string> go, string what)
    {
        panel.Children.Clear();
        for (int i = 0; i < parts.Count; i++)
        {
            if (i > 0)
                panel.Children.Add(new TextBlock
                {
                    Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 10,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(1, 0, 1, 0),
                    Foreground = (Brush)FindResource("TextFillColorSecondaryBrush"),
                });
            var (label, path) = parts[i];
            var b = new Button
            {
                Content = label, Style = (Style)FindResource("CrumbButton"),
                FontWeight = i == parts.Count - 1 ? FontWeights.SemiBold : FontWeights.Normal,
            };
            System.Windows.Automation.AutomationProperties.SetName(b, $"{what} {label}");
            b.Click += (_, _) => go(path);
            panel.Children.Add(b);
        }
        // 路徑太長時讓最後一段（目前資料夾）保持可見
        scroll.Dispatcher.BeginInvoke(scroll.ScrollToRightEnd, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    static void EditPath(TextBox box)
    {
        box.Visibility = Visibility.Visible;
        box.Focus();
        box.SelectAll();
    }

    static void EndEditPath(TextBox box, string current)
    {
        box.Text = current;
        box.Visibility = Visibility.Collapsed;
    }

    void LocalCrumbArea_MouseDown(object sender, MouseButtonEventArgs e)
    {
        LocalPathBox.Text = _localPath;
        EditPath(LocalPathBox);
        e.Handled = true;
    }

    void LocalPath_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => EndEditPath(LocalPathBox, _localPath);

    static List<FileItem> Sorted(IEnumerable<FileItem> items) =>
        items.OrderByDescending(i => i.IsDir).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    string LocalParent() => _localPath.Length == 0 ? "" : Directory.GetParent(_localPath)?.FullName ?? "";

    void LocalUp_Click(object sender, RoutedEventArgs e) => _ = ShowLocalAsync(LocalParent());
    void LocalRefresh_Click(object sender, RoutedEventArgs e) => _ = ShowLocalAsync(_localPath);

    void LocalPath_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { _ = ShowLocalAsync(LocalPathBox.Text.Trim()); LocalList.Focus(); }
        else if (e.Key == Key.Escape) LocalList.Focus();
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
        var dlg = new NameDialog(L.T("新增資料夾"), L.F($"在本機「{_localPath}」新增資料夾")) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;
        try { Directory.CreateDirectory(Path.Combine(_localPath, dlg.Value)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SetTransferText(L.F($"無法新增資料夾：{ex.Message}"), StatusKind.Error); }
        _ = ShowLocalAsync(_localPath);
    }

    void LocalDelete_Click(object sender, RoutedEventArgs e)
    {
        var items = LocalList.SelectedItems.Cast<FileItem>().ToList();
        if (items.Count == 0 || _localPath.Length == 0) return;
        if (MessageBox.Show(Window.GetWindow(this), L.F($"要把 {Describe(items)} 移到資源回收筒嗎？"), L.T("刪除本機項目"),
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
            SetTransferText(L.F($"刪除失敗：{ex.Message}"), StatusKind.Error);
        }
        _ = ShowLocalAsync(_localPath);
    }

    void LocalMenu_Opened(object sender, RoutedEventArgs e)
    {
        int n = LocalList.SelectedItems.Count;
        bool inDrives = _localPath.Length == 0;
        LocalMenuOpen.Visibility = Show(n == 1);
        LocalMenuUpload.Visibility = Show(n > 0 && !inDrives);
        LocalMenuRename.Visibility = Show(n == 1 && !inDrives);
        LocalMenuSep.Visibility = LocalMenuDelete.Visibility = Show(n > 0 && !inDrives);
    }

    static Visibility Show(bool b) => b ? Visibility.Visible : Visibility.Collapsed;

    void LocalOpen_Click(object sender, RoutedEventArgs e)
    {
        if (LocalList.SelectedItem is not FileItem item) return;
        if (item.IsDir) { _ = ShowLocalAsync(item.FullPath); return; }
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(item.FullPath) { UseShellExecute = true }); }
        catch (Exception ex) { SetTransferText(L.F($"無法開啟：{ex.Message}"), StatusKind.Error); }
    }

    void LocalRename_Click(object sender, RoutedEventArgs e)
    {
        if (LocalList.SelectedItem is not FileItem item || _localPath.Length == 0) return;
        var dlg = new NameDialog(L.T("重新命名"), L.F($"把本機的「{item.Name}」改名為"), item.Name) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true || dlg.Value == item.Name) return;
        string target = Path.Combine(_localPath, dlg.Value);
        try
        {
            if (Path.Exists(target) && !string.Equals(target, item.FullPath, StringComparison.OrdinalIgnoreCase))
                throw new IOException(L.F($"已有同名項目「{dlg.Value}」"));
            if (item.IsDir) Directory.Move(item.FullPath, target); else File.Move(item.FullPath, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SetTransferText(L.F($"無法重新命名：{ex.Message}"), StatusKind.Error); }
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
            SetTransferText(L.F($"無法開啟遠端資料夾：{ex.Message}"), StatusKind.Error);
            return;
        }
        _remotePath = path.Length > 1 ? path.TrimEnd('/') : path;
        RemotePathBox.Text = _remotePath;
        BuildRemoteCrumbs();
        _remoteItems = items;
        ApplyRemoteFilter();
        UpdateDetail();
    }

    List<FileItem> _remoteItems = [];

    /// <summary>預設不顯示「.」開頭的隱藏檔；按「顯示隱藏檔」才列出。</summary>
    void ApplyRemoteFilter() =>
        RemoteList.ItemsSource = Sorted(ShowHiddenToggle.IsChecked == true
            ? _remoteItems
            : _remoteItems.Where(i => !i.Name.StartsWith('.')));

    void ShowHidden_Changed(object sender, RoutedEventArgs e) => ApplyRemoteFilter();

    static FileItem ToItem(ISftpFile f) => new()
    {
        Name = f.Name, FullPath = f.FullName, IsDir = f.IsDirectory, Size = f.Length, Modified = f.LastWriteTime,
    };

    void RemoteUp_Click(object sender, RoutedEventArgs e) => _ = ShowRemoteAsync(RemoteParent(_remotePath));
    void RemoteRefresh_Click(object sender, RoutedEventArgs e) => _ = ShowRemoteAsync(_remotePath);

    void RemotePath_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            string path = RemotePathBox.Text.Trim();
            RemoteList.Focus();
            _ = ShowRemoteAsync(path);
        }
        else if (e.Key == Key.Escape) RemoteList.Focus();
    }

    void RemoteCrumbArea_MouseDown(object sender, MouseButtonEventArgs e)
    {
        RemotePathBox.Text = _remotePath;
        EditPath(RemotePathBox);
        e.Handled = true;
    }

    void RemotePath_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => EndEditPath(RemotePathBox, _remotePath);

    void RemoteMenu_Opened(object sender, RoutedEventArgs e)
    {
        int n = RemoteList.SelectedItems.Count;
        RemoteMenuOpen.Visibility = Show(n == 1 && RemoteList.SelectedItem is FileItem { IsDir: true });
        RemoteMenuDownload.Visibility = Show(n > 0);
        RemoteMenuRename.Visibility = Show(n == 1);
        RemoteMenuSep.Visibility = RemoteMenuDelete.Visibility = Show(n > 0);
    }

    void RemoteOpen_Click(object sender, RoutedEventArgs e)
    {
        if (RemoteList.SelectedItem is FileItem { IsDir: true } d) _ = ShowRemoteAsync(d.FullPath);
    }

    async void RemoteRename_Click(object sender, RoutedEventArgs e)
    {
        if (RemoteList.SelectedItem is not FileItem item || _sftp == null) return;
        var dlg = new NameDialog(L.T("重新命名"), L.F($"把遠端的「{item.Name}」改名為"), item.Name) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true || dlg.Value == item.Name) return;
        string target = RemoteJoin(_remotePath, dlg.Value);
        try
        {
            if (await _sftp.ExistsAsync(target, CancellationToken.None))
                throw new IOException(L.F($"已有同名項目「{dlg.Value}」"));
            await _sftp.RenameFileAsync(item.FullPath, target, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { SetTransferText(L.F($"無法重新命名：{ex.Message}"), StatusKind.Error); }
        await ShowRemoteAsync(_remotePath);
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
        var dlg = new NameDialog(L.T("新增資料夾"), L.F($"在遠端「{_remotePath}」新增資料夾")) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;
        try { await _sftp.CreateDirectoryAsync(RemoteJoin(_remotePath, dlg.Value), CancellationToken.None); }
        catch (Exception ex) when (ex is not OperationCanceledException) { SetTransferText(L.F($"無法新增資料夾：{ex.Message}"), StatusKind.Error); }
        await ShowRemoteAsync(_remotePath);
    }

    async void RemoteDelete_Click(object sender, RoutedEventArgs e)
    {
        var items = RemoteList.SelectedItems.Cast<FileItem>().ToList();
        if (items.Count == 0 || _sftp == null) return;
        if (MessageBox.Show(Window.GetWindow(this), L.F($"要永久刪除遠端的 {Describe(items)} 嗎？\n\n遠端刪除無法復原。"), L.T("刪除遠端項目"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await RunTransferAsync("刪除", async ct =>
        {
            foreach (var i in items) await DeleteRemoteAsync(i, ct);
        });
    }

    async Task DeleteRemoteAsync(FileItem item, CancellationToken ct)
    {
        SetTransferText(L.F($"刪除：{item.FullPath}"), StatusKind.Delete);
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
        items.Count == 1 ? L.F($"「{items[0].Name}」") : L.F($"「{items[0].Name}」等 {items.Count} 個項目");

    // ── 上傳／下載 ───────────────────────────────────────

    void Upload_Click(object sender, RoutedEventArgs e)
    {
        if (LocalList.SelectedItems.Count == 0 || _localPath.Length == 0)
        {
            SetTransferText(L.T("先在左邊選取要上傳的檔案或資料夾"), StatusKind.Info);
            return;
        }
        _ = UploadAsync(LocalList.SelectedItems.Cast<FileItem>().Select(i => i.FullPath).ToList());
    }

    void Download_Click(object sender, RoutedEventArgs e)
    {
        if (RemoteList.SelectedItems.Count == 0 || _localPath.Length == 0)
        {
            SetTransferText(_localPath.Length == 0 ? L.T("先在左邊開啟要存放的資料夾") : L.T("先在右邊選取要下載的檔案或資料夾"), StatusKind.Info);
            return;
        }
        _ = DownloadAsync(RemoteList.SelectedItems.Cast<FileItem>().ToList());
    }

    /// <summary>按鈕顯示選取數量；有選取的那一邊用強調色。</summary>
    void UpdateTransferButtons()
    {
        int up = _localPath.Length == 0 ? 0 : LocalList.SelectedItems.Count;
        int down = RemoteList.SelectedItems.Count;
        UploadButton.Content = up > 0 ? L.F($"上傳 {up} 項 →") : L.T("上傳 →");
        DownloadButton.Content = down > 0 ? L.F($"← 下載 {down} 項") : L.T("← 下載");
        var accent = (Style)FindResource("AccentButtonStyle");
        var normal = (Style)FindResource(typeof(Button));
        UploadButton.Style = up > 0 ? accent : normal;
        DownloadButton.Style = down > 0 ? accent : normal;
    }

    void List_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateTransferButtons();

    // 在空白處按右鍵：先取消選取，選單只顯示「新增資料夾」，避免誤刪之前選的項目
    void List_PreviewMouseRightDown(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject) == null) ((ListView)sender).UnselectAll();
    }

    long _doneBytes, _totalBytes;
    int _fileNo, _totalFiles;
    string _transferWhat = "";

    async Task UploadAsync(List<string> paths)
    {
        if (_sftp == null || paths.Count == 0 || _transferCts != null) return;
        string target = _remotePath;
        // 目標已有同名項目時先問
        var names = paths.Select(p => Path.GetFileName(p.TrimEnd('\\'))).ToList();
        var existing = new List<string>();
        foreach (var n in names)
            if (await _sftp.ExistsAsync(RemoteJoin(target, n), CancellationToken.None)) existing.Add(n);
        bool? overwrite = AskOverwrite(existing, L.T("遠端"));
        if (overwrite == null) return;

        await RunTransferAsync("上傳", async ct =>
        {
            _totalBytes = paths.Sum(LocalSize);
            _totalFiles = paths.Sum(LocalCount);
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

    static int LocalCount(string path) =>
        Directory.Exists(path) ? new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Count() : 1;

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
        _fileNo++;
        _lastUiTick = -1000;
        ReportProgress(name, before);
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
        bool? overwrite = AskOverwrite(existing, L.T("本機"));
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

    /// <summary>總大小（也順便累計檔案數到 _totalFiles）。</summary>
    async Task<long> RemoteSizeAsync(FileItem item, CancellationToken ct)
    {
        if (!item.IsDir) { _totalFiles++; return item.Size; }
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
        _fileNo++;
        _lastUiTick = -1000;
        ReportProgress(item.Name, before);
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
        string list = string.Join("\n", existing.Take(8).Select(n => "・" + n)) + (existing.Count > 8 ? L.F($"\n…等 {existing.Count} 個") : "");
        var r = MessageBox.Show(Window.GetWindow(this),
            L.F($"{where}已有同名項目：\n\n{list}\n\n是：覆寫　否：略過這些項目，其餘照常傳輸　取消：不傳輸"), L.T("已有同名項目"),
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return r switch { MessageBoxResult.Yes => true, MessageBoxResult.No => false, _ => null };
    }

    /// <summary>執行一批傳輸：顯示進度、可取消，結束後重新整理兩邊清單。</summary>
    async Task RunTransferAsync(string what, Func<CancellationToken, Task> work)
    {
        _transferCts = new CancellationTokenSource();
        _doneBytes = _totalBytes = 0;
        _fileNo = _totalFiles = 0;
        var busy = what switch { "上傳" => StatusKind.Upload, "下載" => StatusKind.Download, _ => StatusKind.Delete };
        _transferWhat = what = L.T(what); // 呼叫端傳中文原文，用來判斷種類；之後只用來顯示
        _lastUiTick = -1000;
        UploadButton.IsEnabled = DownloadButton.IsEnabled = false;
        TransferProgress.Value = 0;
        TransferProgress.Visibility = CancelTransferButton.Visibility = Visibility.Visible;
        SetTransferText(L.F($"{what}中…"), busy);
        string result;
        StatusKind kind;
        try
        {
            _transferClock.Restart();
            await work(_transferCts.Token);
            double secs = _transferClock.Elapsed.TotalSeconds;
            result = _doneBytes > 0 && secs > 0
                ? L.F($"{what}完成：{FileItem.FormatSize(_doneBytes)}，{secs:0.0} 秒，平均 {FileItem.FormatSize((long)(_doneBytes / secs))}/s")
                : L.F($"{what}完成");
            kind = StatusKind.Done;
        }
        catch (OperationCanceledException) { result = L.F($"已取消{what}"); kind = StatusKind.Info; }
        catch (Exception ex) { result = L.F($"{what}失敗：{ex.Message}"); kind = StatusKind.Error; }
        finally
        {
            _transferCts.Dispose();
            _transferCts = null;
            UploadButton.IsEnabled = DownloadButton.IsEnabled = true;
            TransferProgress.Visibility = CancelTransferButton.Visibility = Visibility.Collapsed;
        }
        SetTransferText(result, kind);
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
        string count = _totalFiles > 1 ? L.F($"（{Math.Min(_fileNo, _totalFiles)}/{_totalFiles}）") : "";
        TransferText.Text = L.F($"{_transferWhat}中：{name}{count}");
        string stats = L.F($"{FileItem.FormatSize(done)} / {FileItem.FormatSize(_totalBytes)}（{pct:0}%）");
        if (now >= 500 && speed > 0)
            stats += L.F($" · {FileItem.FormatSize((long)speed)}/s · 剩 {Remaining((_totalBytes - done) / speed)}");
        TransferStats.Text = stats;
    }

    static string Remaining(double secs) => secs switch
    {
        < 1 => L.T("不到 1 秒"),
        < 60 => L.F($"{secs:0} 秒"),
        < 3600 => L.F($"{(int)(secs / 60)} 分 {(int)secs % 60} 秒"),
        _ => L.F($"{(int)(secs / 3600)} 小時 {(int)(secs % 3600) / 60} 分"),
    };

    enum StatusKind { None, Info, Upload, Download, Delete, Done, Error }

    /// <summary>傳輸列的文字與左側圖示（完成打勾、失敗紅色）。</summary>
    void SetTransferText(string text, StatusKind kind = StatusKind.None)
    {
        TransferText.Text = text;
        TransferStats.Text = "";
        (string glyph, string? brush) = kind switch
        {
            StatusKind.Info => ("", null),
            StatusKind.Upload => ("", null),
            StatusKind.Download => ("", null),
            StatusKind.Delete => ("", null),
            StatusKind.Done => ("", "SystemFillColorSuccessBrush"),
            StatusKind.Error => ("", "SystemFillColorCriticalBrush"),
            _ => ("", null),
        };
        TransferIcon.Text = glyph;
        TransferIcon.Visibility = glyph.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (brush != null) TransferIcon.SetResourceReference(TextBlock.ForegroundProperty, brush);
        else TransferIcon.ClearValue(TextBlock.ForegroundProperty);
        TransferText.SetResourceReference(TextBlock.ForegroundProperty,
            kind == StatusKind.Error ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
    }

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
