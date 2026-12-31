using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace OmniHost;

/// <summary>清單中的一個檔案或資料夾（本機或遠端）。</summary>
public sealed class FileItem : INotifyPropertyChanged
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public bool IsDir { get; init; }
    public long Size { get; set; }
    public DateTime? Modified { get; set; }
    /// <summary>遠端的權限（含 setuid、setgid、sticky），例如八進位 755。</summary>
    public int Mode { get; init; }

    /// <summary>直接編輯中的標示：「編輯中」「未存回」，沒有在編輯是空字串。</summary>
    public string EditText { get; private set; } = "";
    public bool EditUnsent { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void SetEdit(bool editing, bool unsent)
    {
        EditText = !editing ? "" : unsent ? L.T("未存回") : L.T("編輯中");
        EditUnsent = unsent;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null)); // 大小、時間也可能剛更新
    }

    /// <summary>和另一邊比較的結果；沒有在比較是 None。</summary>
    public Difference Difference { get; private set; }
    public string DifferenceText => Difference switch
    {
        Difference.Same => L.T("相同"), Difference.Only => L.T("只有這邊"), Difference.Newer => L.T("較新"), Difference.Older => L.T("較舊"),
        Difference.Size => L.T("大小不同"), Difference.Time => L.T("只有時間不同"), Difference.Kind => L.T("類型不同"), Difference.Folder => L.T("沒有比內容"), _ => "",
    };
    /// <summary>底色：Only 綠、Changed 黃、其他不上色。</summary>
    public string DifferenceTint => Difference switch { Difference.Only => "Only", Difference.Newer or Difference.Older or Difference.Size or Difference.Kind => "Changed", _ => "" };

    public void SetDifference(Difference value)
    {
        if (Difference == value) return;
        Difference = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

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
    /// <summary>找檔案的結果顯示用：遠端的哪一個資料夾。</summary>
    public string RemoteFolder => FullPath[..Math.Max(1, FullPath.LastIndexOf('/'))];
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
    /// <summary>要把本機的這些檔案傳到多台主機；第二個是這個分頁目前的遠端資料夾。</summary>
    public event Action<List<string>, string>? UploadManyRequested;
    /// <summary>要在終端機分頁即時查看遠端的這個檔案。</summary>
    public event Action<string>? TailRequested;

    public Func<string, string, string, bool>? VerifyHostKey { get; init; }
    public Func<string?>? AskPassphrase { get; init; }

    SftpClient? _sftp;
    TunnelLease? _lease;
    bool _closing;
    TaskCompletionSource<string?>? _ended;
    string _localPath = "";   // "" 代表「本機磁碟」清單
    string _remotePath = "/";
    CancellationTokenSource? _transferCts;

    const string RemoteDragFormat = "OmniHost.RemoteItems";

    public SftpView(ServerProfile profile, TunnelProfile? tunnel)
    {
        InitializeComponent();
        Profile = profile;
        Tunnel = tunnel;
        ServerKey = $"{profile.User}@{profile.KeyHost}:{profile.Port}";
        ShowSide();
        ShortDetail = tunnel == null ? L.T("連線中…") : L.F($"經由 {tunnel.DisplayName} 連線中…");
        ShowOverlay(ShortDetail, profile.Address, buttons: false);
    }

    public async Task RunAsync(string? password, TunnelManager tunnels)
    {
        string? error = null;
        _tunnels = tunnels;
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
            RemoteEdits.Connected(this);
            Overlay.Visibility = Visibility.Collapsed;
            await ShowLocalAsync(Downloads);
            await ShowRemoteAsync(sftp.WorkingDirectory);
            if (_openPath is { } wanted) await OpenPathAsync(wanted);
            TakeUnfinished();
            error = await _ended.Task;
        }
        catch (Exception ex)
        {
            error = ex is OperationCanceledException ? null : OverlayLook.Friendly(ex);
            LogonFailed = ex is LoginFailedException;
            if (error != null && State == SessionState.Connecting && ex is not (LoginFailedException or HostKeyRejectedException) && _lease is { } lease) error = await lease.ExplainAsync(error);
        }
        finally
        {
            Cleanup();
            if (!_closing)
            {
                State = SessionState.Ended;
                EndError = error;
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
        if (_side is { } side) return ShowSideAsync(side, path);
        var items = new List<FileItem>();
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
                    if ((e.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) { hidden.Add(e.Name); continue; }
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
        SetLocal(path, items, hidden);
        return Task.CompletedTask;
    }

    void SetLocal(string path, List<FileItem> items, HashSet<string> hidden)
    {
        _localItems = items;
        _localHidden = hidden;
        if (path != _localPath) LocalFilter.Clear(); // 換資料夾就不再篩選；重新整理時保留
        _localPath = path;
        LocalPathBox.Text = path;
        BuildLocalCrumbs();
        ApplyLocalFilter();
        UpdateTransferButtons();
    }

    // ── 路徑列（可點的每一段；點空白處改成輸入框）──────────

    void BuildLocalCrumbs()
    {
        var parts = new List<(string label, string path)> { _side != null ? ("/", "/") : (L.T("所有磁碟"), "") };
        if (_side != null)
        {
            string at = "";
            foreach (var seg in _localPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
                parts.Add((seg, at = at + "/" + seg));
        }
        else if (_localPath.Length > 0)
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

    string LocalParent() => _side != null ? RemoteParent(_localPath) : _localPath.Length == 0 ? "" : Directory.GetParent(_localPath)?.FullName ?? "";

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

    async void LocalNewFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_localPath.Length == 0) return;
        var side = _side;
        var dlg = new NameDialog(L.T("新增資料夾"), side != null ? L.F($"在 {side.Profile.DisplayName} 的「{_localPath}」新增資料夾") : L.F($"在本機「{_localPath}」新增資料夾")) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true || _side != side) return;
        if (side != null)
        {
            try { await side.Sftp.CreateDirectoryAsync(RemoteJoin(_localPath, dlg.Value), CancellationToken.None); }
            catch (Exception ex) when (ex is not OperationCanceledException) { SetEditText(L.F($"無法新增資料夾：{ex.Message}"), StatusKind.Error); }
            await ShowLocalAsync(_localPath);
            return;
        }
        try { Directory.CreateDirectory(Path.Combine(_localPath, dlg.Value)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SetTransferText(L.F($"無法新增資料夾：{ex.Message}"), StatusKind.Error); }
        _ = ShowLocalAsync(_localPath);
    }

    void LocalDelete_Click(object sender, RoutedEventArgs e)
    {
        var items = LocalList.SelectedItems.Cast<FileItem>().ToList();
        if (items.Count == 0 || _localPath.Length == 0 || _side != null) return;
        if (ConfirmDialog.Ask(Window.GetWindow(this), L.T("刪除本機項目"), L.F($"要把 {Describe(items)} 移到資源回收筒嗎？"),
                              L.T("移到資源回收筒"), defaultYes: true) != MessageBoxResult.Yes) return;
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
        bool inDrives = _localPath.Length == 0, host = _side != null;
        LocalMenuOpen.Visibility = Show(n == 1 && (!host || LocalList.SelectedItem is FileItem { IsDir: true }));
        LocalMenuDiff.Visibility = Show(Pair(true) != null);
        LocalMenuUpload.Visibility = Show(n > 0 && !inDrives);
        LocalMenuUploadMany.Visibility = Show(n > 0 && !inDrives && !host);
        LocalMenuRename.Visibility = Show(n == 1 && !inDrives && !host);
        LocalMenuSep.Visibility = LocalMenuDelete.Visibility = Show(n > 0 && !inDrives && !host);
    }

    void LocalUploadMany_Click(object sender, RoutedEventArgs e)
    {
        var paths = LocalList.SelectedItems.Cast<FileItem>().Select(i => i.FullPath).ToList();
        if (paths.Count > 0 && _localPath.Length > 0 && _side == null) UploadManyRequested?.Invoke(paths, _remotePath);
    }

    static Visibility Show(bool b) => b ? Visibility.Visible : Visibility.Collapsed;

    void LocalOpen_Click(object sender, RoutedEventArgs e)
    {
        if (LocalList.SelectedItem is not FileItem item) return;
        if (item.IsDir) { _ = ShowLocalAsync(item.FullPath); return; }
        if (_side != null) return; // 不是這台電腦上的檔案
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(item.FullPath) { UseShellExecute = true }); }
        catch (Exception ex) { SetTransferText(L.F($"無法開啟：{ex.Message}"), StatusKind.Error); }
    }

    void LocalRename_Click(object sender, RoutedEventArgs e)
    {
        if (LocalList.SelectedItem is not FileItem item || _localPath.Length == 0 || _side != null) return;
        var dlg = new NameDialog(L.T("重新命名"), L.F($"把本機的「{item.Name}」重新命名為"), item.Name) { Owner = Window.GetWindow(this) };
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

    string? _openPath; // 連線好之後要開的路徑

    /// <summary>開啟遠端路徑：資料夾就進去，檔案就到它的資料夾並選取。還沒連好時先記著。</summary>
    public async Task OpenPathAsync(string path)
    {
        if (State != SessionState.Connected || _remotePath.Length == 0 || _sftp is not { } sftp) { _openPath = path; return; }
        _openPath = null;
        if (path[0] == '~') path = sftp.WorkingDirectory.TrimEnd('/') + "/" + path[1..].TrimStart('/');
        bool file = false;
        try { file = !(await sftp.GetAttributesAsync(path, CancellationToken.None)).IsDirectory; }
        catch (Exception ex) when (ex is not OperationCanceledException) { } // 找不到或沒有權限：下面開啟時會說明原因
        await ShowRemoteAsync(file ? RemoteParent(path) : path);
        if (file && _remoteItems.Find(i => i.FullPath == path) is { } item && RemoteList.Items.Contains(item))
        {
            RemoteList.SelectedItem = item;
            RemoteList.ScrollIntoView(item);
        }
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
        _remoteItems = items;
        string before = _remotePath;
        _remotePath = path.Length > 1 ? path.TrimEnd('/') : path;
        if (_remotePath != before) RemoteFilter.Clear();
        RemotePathBox.Text = _remotePath;
        BuildRemoteCrumbs();
        MarkEdits();
        ApplyRemoteFilter();
        UpdateDetail();
    }

    List<FileItem> _remoteItems = [];

    void ShowHidden_Changed(object sender, RoutedEventArgs e) { ApplyRemoteFilter(); if (_side != null) ApplyLocalFilter(); }

    static FileItem ToItem(ISftpFile f) => new()
    {
        Name = f.Name, FullPath = f.FullName, IsDir = f.IsDirectory, Size = f.Length, Modified = f.LastWriteTime,
        Mode = ModeOf(f.Attributes),
    };

    static int ModeOf(SftpFileAttributes a)
    {
        bool[] bits = [a.IsUIDBitSet, a.IsGroupIDBitSet, a.IsStickyBitSet, a.OwnerCanRead, a.OwnerCanWrite, a.OwnerCanExecute,
                       a.GroupCanRead, a.GroupCanWrite, a.GroupCanExecute, a.OthersCanRead, a.OthersCanWrite, a.OthersCanExecute];
        return bits.Aggregate(0, (mode, bit) => mode << 1 | (bit ? 1 : 0));
    }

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
        var file = n == 1 && RemoteList.SelectedItem is FileItem { IsDir: false } f ? f : null;
        RemoteMenuEdit.Visibility = Show(file != null);
        RemoteMenuEndEdit.Visibility = Show(file != null && RemoteEdits.Find(ServerKey, file.FullPath) != null);
        RemoteMenuEditor.Visibility = Show(file != null && EditorStore.Load() != null); // 還沒選過時，按「編輯」就會問
        RemoteMenuTail.Visibility = Show(file != null && !file.Name.Any(char.IsControl)); // 檔名會打進終端機，不能有控制字元
        RemoteMenuDiff.Visibility = Show(Pair(false) != null);
        RemoteMenuDownload.Visibility = Show(n > 0);
        RemoteMenuMode.Visibility = Show(n > 0);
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
        var dlg = new NameDialog(L.T("重新命名"), L.F($"把遠端的「{item.Name}」重新命名為"), item.Name) { Owner = Window.GetWindow(this) };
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

    void RemoteTail_Click(object sender, RoutedEventArgs e)
    {
        if (RemoteList.SelectedItem is FileItem { IsDir: false } file) TailRequested?.Invoke(file.FullPath);
    }

    async void RemoteMode_Click(object sender, RoutedEventArgs e)
    {
        var items = RemoteList.SelectedItems.Cast<FileItem>().ToList();
        if (items.Count == 0 || _sftp == null) return;
        var dlg = new ModeDialog(Describe(items), items.Select(i => i.Mode).ToList(), items.Any(i => i.IsDir)) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true) await SetModeAsync(items, dlg.Mode);
    }

    async Task SetModeAsync(List<FileItem> items, int mode)
    {
        var sftp = _sftp;
        if (sftp == null) return;
        string name = "";
        try
        {
            foreach (var i in items)
            {
                name = i.Name;
                await Task.Run(() => sftp.ChangePermissions(i.FullPath, short.Parse(Convert.ToString(mode, 8))));
            }
            SetEditText(L.F($"已把 {Describe(items)} 的權限改成 {Convert.ToString(mode, 8)}"), StatusKind.Done);
        }
        catch (Exception ex) { SetEditText(L.F($"無法修改「{name}」的權限：{ex.Message}"), StatusKind.Error); }
        await ShowRemoteAsync(_remotePath);
    }

    void RemoteList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RemoteList.SelectedItem is FileItem { IsDir: true } d) _ = ShowRemoteAsync(d.FullPath);
        // 要點在檔案上才編輯（點在捲軸或空白處不算）
        else if (e.ChangedButton == MouseButton.Left && FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject) != null) RemoteEdit_Click(sender, e);
    }

    void RemoteList_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter when RemoteList.SelectedItem is FileItem { IsDir: true } d: _ = ShowRemoteAsync(d.FullPath); break;
            case Key.Enter: RemoteEdit_Click(sender, e); break;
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
        if (items.Count == 0 || _sftp == null || _transferCts != null) return; // 傳輸中不能刪除：兩件事會共用同一組進度與取消
        if (ConfirmDialog.Ask(Window.GetWindow(this), L.T("刪除遠端項目"),
                L.F($"要永久刪除「{Profile.DisplayName}」上的 {Describe(items)} 嗎？\n\n位置：{_remotePath}\n\n遠端刪除無法復原") +
                (items.Any(i => i.IsDir) ? L.T("，資料夾會連同裡面的內容一起刪除。") : L.T("。")),
                L.T("永久刪除")) != MessageBoxResult.Yes) return;
        await RunTransferAsync("刪除", async ct =>
        {
            foreach (var i in items) await DeleteRemoteAsync(i, ct);
        });
    }

    async Task DeleteRemoteAsync(FileItem item, CancellationToken ct)
    {
        SetTransferText(L.F($"刪除：{item.FullPath}"), StatusKind.Delete);
        _current = item.Name;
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

    // ── 直接編輯遠端檔案 ─────────────────────────────────
    // 下載到暫存資料夾、用編輯程式開啟；存檔後由 RemoteEdits 發現，再叫 SaveBackAsync 存回伺服器

    const int MaxEditSize = 10 * 1024 * 1024;

    /// <summary>連到哪台伺服器、用哪個帳號；重新連線後靠這個接續編輯中的檔案。</summary>
    internal string ServerKey { get; }
    bool _openingEdit;

    void RemoteEdit_Click(object sender, RoutedEventArgs e)
    {
        if (RemoteList.SelectedItems.Count == 1 && RemoteList.SelectedItem is FileItem { IsDir: false } f) _ = EditAsync(f);
    }

    void RemoteEditor_Click(object sender, RoutedEventArgs e) => ChooseEditor();

    void RemoteEndEdit_Click(object sender, RoutedEventArgs e)
    {
        if (RemoteList.SelectedItem is not FileItem f || RemoteEdits.Find(ServerKey, f.FullPath) is not { } edit) return;
        if (edit.Busy) { SetEditText(L.F($"「{edit.Name}」正在存回伺服器，請稍後再試"), StatusKind.Info); return; }
        if (edit.HasUnsent() && !RemoteEdits.Ask(L.F($"「{edit.Name}」有修改還沒存回伺服器。要放棄這些修改嗎？"), L.T("結束編輯"), L.T("放棄修改"))) return;
        RemoteEdits.End(edit);
        SetEditText(L.F($"已結束編輯「{edit.Name}」，之後再存檔不會存回伺服器"), StatusKind.Info);
    }

    string? ChooseEditor()
    {
        var dlg = new EditorDialog { Owner = Window.GetWindow(this) };
        return dlg.ShowDialog() == true ? dlg.Value : null;
    }

    async Task EditAsync(FileItem item)
    {
        if (_sftp is not { } sftp || _openingEdit) return;
        if ((EditorStore.Load() ?? ChooseEditor()) is not { } editor) return;
        var edit = RemoteEdits.Find(ServerKey, item.FullPath);
        _openingEdit = true;
        try
        {
            // 本機有還沒存回的修改時，直接開啟本機的那一份，不能被重新下載蓋掉
            if (edit != null && (edit.Busy || edit.HasUnsent())) { OpenEditor(editor, edit.LocalPath); return; }

            SetEditText(L.F($"開啟遠端檔案：{item.Name}"), StatusKind.Download);
            var attr = await sftp.GetAttributesAsync(item.FullPath, CancellationToken.None);
            if (attr.IsDirectory) { SetEditText("", StatusKind.None); await ShowRemoteAsync(item.FullPath); return; } // 指向資料夾的連結
            if (!attr.IsRegularFile) { SetEditText(L.F($"「{item.Name}」不是一般檔案，無法編輯"), StatusKind.Info); return; }
            if (attr.Size > MaxEditSize)
            {
                SetEditText(L.F($"「{item.Name}」超過 {FileItem.FormatSize(MaxEditSize)}，請先下載再編輯"), StatusKind.Info);
                return;
            }
            var buffer = new MemoryStream();
            await sftp.DownloadFileAsync(item.FullPath, buffer, CancellationToken.None);
            byte[] data = buffer.ToArray();
            if (!LooksLikeText(data)) { SetEditText(L.F($"「{item.Name}」不是文字檔，請先下載再用適合的程式開啟"), StatusKind.Info); return; }

            // 先確認能不能寫入，免得改完才發現存不回去
            bool writable = true;
            try { await using var _ = await sftp.OpenAsync(item.FullPath, FileMode.Open, FileAccess.Write, CancellationToken.None); }
            catch (SftpPermissionDeniedException) { writable = false; }
            if (!writable)
            {
                SetEditText("", StatusKind.None);
                if (!RemoteEdits.Ask(L.F($"登入的帳號沒有權限修改「{item.Name}」，改了也無法存回伺服器。\n\n要以唯讀方式開啟嗎？"), L.T("沒有修改權限"), L.T("以唯讀開啟"))) return;
                string copy = RemoteEdits.NewLocalPath(item.Name);
                await File.WriteAllBytesAsync(copy, data);
                RemoteEdits.WriteHash(copy, data); // 編輯程式解除唯讀後改過，關閉時才看得出來
                File.SetAttributes(copy, FileAttributes.ReadOnly);
                OpenEditor(editor, copy);
                return;
            }

            if (edit != null && (edit.Busy || edit.HasUnsent())) { OpenEditor(editor, edit.LocalPath); return; } // 下載途中又存了檔
            bool isNew = edit == null;
            edit ??= new RemoteEdit
            {
                Server = ServerKey, ServerName = Profile.DisplayName, RemotePath = item.FullPath, LocalPath = RemoteEdits.NewLocalPath(item.Name),
            };
            if (isNew || !data.AsSpan().SequenceEqual(edit.Saved) || edit.Stamp() == default)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(edit.LocalPath)!);
                File.WriteAllBytes(edit.LocalPath, data);
            }
            edit.Saved = data;
            edit.Remote = (attr.LastWriteTimeUtc, attr.Size);
            edit.Seen = edit.Handled = edit.Stamp();
            if (isNew) RemoteEdits.Add(edit);
            if (OpenEditor(editor, edit.LocalPath)) SetEditText(L.F($"正在編輯「{item.Name}」，存檔後會自動存回伺服器"), StatusKind.Info);
            else if (isNew) RemoteEdits.End(edit);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { SetEditText(L.F($"無法開啟：{ex.Message}"), StatusKind.Error); }
        finally { _openingEdit = false; }
    }

    /// <summary>一律交給編輯程式開啟，不照副檔名開，才不會執行遠端的 .bat、.ps1 等檔案。</summary>
    bool OpenEditor(string editor, string path)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(editor) { ArgumentList = { path }, UseShellExecute = false });
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            SetEditText(L.F($"無法開啟編輯程式：{ex.Message}"), StatusKind.Error);
            return false;
        }
    }

    /// <summary>開頭 8000 位元組沒有 0 就當成文字檔（和 git 的判斷相同）；UTF-16 有 BOM 的也算。</summary>
    static bool LooksLikeText(byte[] data) =>
        data is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..] || !data.AsSpan(0, Math.Min(data.Length, 8000)).Contains((byte)0);

    /// <summary>把存檔後的內容寫回伺服器。遠端檔案被別人改過、或已經不在時先詢問。</summary>
    internal async Task SaveBackAsync(RemoteEdit edit, byte[] data)
    {
        edit.Busy = true;
        try
        {
            var sftp = _sftp ?? throw new IOException(L.T("與伺服器的連線中斷了"));
            SetEditText(L.F($"存回伺服器：{edit.Name}"), StatusKind.Upload);
            string? ask = null, yes = null;
            try
            {
                var now = await sftp.GetAttributesAsync(edit.RemotePath, CancellationToken.None);
                if ((now.LastWriteTimeUtc, now.Size) != edit.Remote)
                    (ask, yes) = (L.F($"「{edit.Name}」在你編輯的時候，伺服器上的檔案也被改過了（{now.LastWriteTime:yyyy/MM/dd HH:mm:ss}）。\n\n取消的話先不存回，你的修改還在這台電腦上。"), L.T("用我的版本覆寫"));
            }
            catch (SftpPathNotFoundException)
            {
                (ask, yes) = (L.F($"「{edit.Name}」已經不在伺服器上，可能被刪除或重新命名了。\n\n取消的話先不存回，你的修改還在這台電腦上。"), L.T("用我的版本重新建立"));
            }
            if (ask != null && !RemoteEdits.Ask(ask, L.T("存回伺服器"), yes))
            {
                SetEditText(L.F($"「{edit.Name}」的修改沒有存回；再存檔一次會重新詢問"), StatusKind.Info);
                return;
            }
            edit.InDoubt = true; // 上傳一開始就會清空遠端的檔案；存好之後設定 Saved 時解除
            await sftp.UploadFileAsync(new MemoryStream(data), edit.RemotePath, true, null, CancellationToken.None);
            var after = await sftp.GetAttributesAsync(edit.RemotePath, CancellationToken.None);
            edit.Saved = data;
            edit.Remote = (after.LastWriteTimeUtc, after.Size);
            edit.Unsent = false;
            if (_remoteItems.Find(i => i.FullPath == edit.RemotePath) is { } row) 
            {
                (row.Size, row.Modified) = (after.Size, after.LastWriteTime);
                if (Comparing) ApplyFilters();
            }
            SetEditText(L.F($"已把「{edit.Name}」存回伺服器（{DateTime.Now:HH:mm:ss}）"), StatusKind.Done);
        }
        catch (Exception ex)
        {
            SetEditText(L.F($"「{edit.Name}」沒有存回：{ex.Message}"), StatusKind.Error);
            RemoteEdits.Mark();
            RemoteEdits.Ask(L.F($"沒有把「{edit.Name}」存回伺服器：{ex.Message}\n\n你的修改還在這台電腦上：\n{edit.LocalPath}\n\n再存檔一次，或重新連線後，會再試著存回。"), L.T("還沒存回伺服器"));
        }
        finally
        {
            edit.Busy = false;
            RemoteEdits.Mark();
        }
    }

    /// <summary>在清單上標示編輯中的檔案。</summary>
    internal void MarkEdits()
    {
        foreach (var i in _remoteItems)
            if (RemoteEdits.Find(ServerKey, i.FullPath) is { } edit) i.SetEdit(true, edit.Unsent);
            else if (i.EditText.Length > 0) i.SetEdit(false, false);
    }

    /// <summary>編輯的訊息；正在上傳下載時不蓋掉進度。</summary>
    void SetEditText(string text, StatusKind kind)
    {
        if (_transferCts == null) SetTransferText(text, kind);
    }

    // ── 上傳／下載 ───────────────────────────────────────

    void Upload_Click(object sender, RoutedEventArgs e)
    {
        if (LocalList.SelectedItems.Count == 0 || _localPath.Length == 0)
        {
            SetTransferText(_side != null ? L.T("先在左邊選取要傳的檔案或資料夾") : L.T("先在左邊選取要上傳的檔案或資料夾"), StatusKind.Info);
            return;
        }
        if (_side != null) { _ = RelayAsync(true, LocalList.SelectedItems.Cast<FileItem>().ToList()); return; }
        _ = UploadAsync(LocalList.SelectedItems.Cast<FileItem>().Select(i => i.FullPath).ToList());
    }

    void Download_Click(object sender, RoutedEventArgs e)
    {
        if (RemoteList.SelectedItems.Count == 0 || _localPath.Length == 0)
        {
            SetTransferText(_localPath.Length == 0 ? L.T("先在左邊開啟要存放的資料夾") : _side != null ? L.T("先在右邊選取要傳的檔案或資料夾") : L.T("先在右邊選取要下載的檔案或資料夾"), StatusKind.Info);
            return;
        }
        _ = DownloadAsync(RemoteList.SelectedItems.Cast<FileItem>().ToList());
    }

    /// <summary>按鈕顯示選取數量；有選取的那一邊用強調色。</summary>
    void UpdateTransferButtons()
    {
        int up = _localPath.Length == 0 ? 0 : LocalList.SelectedItems.Count;
        int down = RemoteList.SelectedItems.Count;
        UploadButton.Content = _side != null ? up > 0 ? L.F($"傳 {up} 項到右邊 →") : L.T("傳到右邊 →") : up > 0 ? L.F($"上傳 {up} 項 →") : L.T("上傳 →");
        DownloadButton.Content = _side != null ? down > 0 ? L.F($"← 傳 {down} 項到左邊") : L.T("← 傳到左邊") : down > 0 ? L.F($"← 下載 {down} 項") : L.T("← 下載");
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
    /// <summary>正在上傳、下載或刪除。</summary>
    public bool Transferring => _transferCts != null;
    /// <summary>帳號、密碼或金鑰不對而登入失敗。</summary>
    public bool LogonFailed { get; private set; }
    public string? EndError { get; private set; }
    /// <summary>正在傳輸或刪除的項目名稱（做完一個就清空），失敗或取消時用來說明停在哪裡。</summary>
    string _current = "";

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

        if (overwrite == false) paths = paths.Where(p => !existing.Contains(Path.GetFileName(p.TrimEnd('\\')))).ToList();
        await RunBatchAsync(new Batch { Upload = true, Target = target, Paths = paths });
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
        var info = new FileInfo(local);
        string key = FileKey(local, info.Length, info.LastWriteTimeUtc);
        if (AlreadyDone(key, info.Length)) return;
        string name = _current = info.Name;
        long before = _doneBytes;
        _fileNo++;
        _lastUiTick = -1000;
        ReportProgress(name, before);
        await UploadFileAsync(local, remote, key, new Progress<long>(n => ReportProgress(name, before + n)), ct);
        MarkDone(key);
        _doneBytes = before + info.Length;
        _current = "";
    }

    async Task DownloadAsync(List<FileItem> items)
    {
        if (_side != null) { await RelayAsync(false, items); return; }
        if (_sftp == null || items.Count == 0 || _transferCts != null || _localPath.Length == 0) return;
        string target = _localPath;
        var existing = items.Where(i => Path.Exists(Path.Combine(target, RemoteEdits.SafeName(i.Name)))).Select(i => i.Name).ToList();
        bool? overwrite = AskOverwrite(existing, L.T("本機"));
        if (overwrite == null) return;

        if (overwrite == false) items = items.Where(i => !existing.Contains(i.Name)).ToList();
        await RunBatchAsync(new Batch { Upload = false, Target = target, Items = items });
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
            foreach (var c in children) await DownloadItemAsync(c, Path.Combine(local, RemoteEdits.SafeName(c.Name)), ct);
            return;
        }
        local = ClaimLocal(local, item.FullPath);
        string key = FileKey(item.FullPath, item.Size, item.Modified);
        if (AlreadyDone(key, item.Size)) return;
        long before = _doneBytes;
        _fileNo++;
        _lastUiTick = -1000;
        _current = item.Name;
        ReportProgress(item.Name, before);
        await DownloadFileAsync(item, local, key, new Progress<long>(n => ReportProgress(item.Name, before + n)), ct);
        MarkDone(key);
        _doneBytes = before + item.Size;
        _current = "";
    }

    /// <summary>有同名項目時詢問：true = 覆寫、false = 略過同名項目、null = 取消。</summary>
    bool? AskOverwrite(List<string> existing, string where)
    {
        if (existing.Count == 0) return true;
        string list = string.Join("\n", existing.Take(8).Select(n => "・" + n)) + (existing.Count > 8 ? L.F($"\n…等 {existing.Count} 個") : "");
        var r = ConfirmDialog.Ask(Window.GetWindow(this), L.T("已有同名項目"),
            L.F($"{where}已有同名項目：\n\n{list}\n\n「略過同名項目」會照常傳輸其餘的項目。"), L.T("覆寫"), L.T("略過同名項目"), L.T("不傳輸"));
        return r switch { MessageBoxResult.Yes => true, MessageBoxResult.No => false, _ => null };
    }

    /// <summary>執行一批傳輸：顯示進度、可取消，結束後重新整理兩邊清單。</summary>
    async Task RunTransferAsync(string what, Func<CancellationToken, Task> work)
    {
        _transferCts = new CancellationTokenSource();
        _doneBytes = _totalBytes = _resumedBytes = 0;
        _renamed = 0;
        ResumeButton.Visibility = Visibility.Collapsed;
        _fileNo = _totalFiles = 0;
        _current = "";
        var busy = what switch { "上傳" or "傳輸" => StatusKind.Upload, "下載" => StatusKind.Download, _ => StatusKind.Delete };
        _transferWhat = what = L.T(what); // 呼叫端傳中文原文，用來判斷種類；之後只用來顯示
        _lastUiTick = -1000;
        UploadButton.IsEnabled = DownloadButton.IsEnabled = false;
        TransferProgress.Value = 0;
        TransferProgress.Visibility = CancelTransferButton.Visibility = Visibility.Visible;
        SetTransferText(_route.Length > 0 ? _route + "…" : L.F($"{what}中…"), busy);
        string result;
        StatusKind kind;
        try
        {
            _transferClock.Restart();
            await work(_transferCts.Token);
            double secs = _transferClock.Elapsed.TotalSeconds;
            long sent = _doneBytes - _resumedBytes;
            result = sent > 0 && secs > 0
                ? L.F($"{what}完成：{FileItem.FormatSize(sent)}，{secs:0.0} 秒，平均 {FileItem.FormatSize((long)(sent / secs))}/s")
                : L.F($"{what}完成");
            if (_renamed > 0) result += L.F($"；{_renamed} 個檔案的名稱重複，已在名稱後面加上編號");
            kind = StatusKind.Done;
        }
        catch (OperationCanceledException)
        {
            // 上傳是直接寫進遠端的檔案，取消時那個檔案只有一部分
            result = L.F($"已取消{what}") + (busy == StatusKind.Upload && _current.Length > 0 ? L.F($"；遠端的「{_current}」只傳了一部分") : "");
            kind = StatusKind.Info;
        }
        catch (Exception ex)
        {
            result = (_current.Length > 0 ? L.F($"{what}「{_current}」失敗：{ex.Message}") : L.F($"{what}失敗：{ex.Message}")) +
                     (_fileNo > 1 ? L.F($"（前面 {_fileNo - 1} 個檔案已完成，其餘沒有處理）") : "");
            kind = StatusKind.Error;
        }
        finally
        {
            _transferCts.Dispose();
            _transferCts = null;
            UploadButton.IsEnabled = DownloadButton.IsEnabled = true;
            if (_route.Length > 0) SideButton.IsEnabled = true; // 兩台之間傳檔時才停用；馬上按「接續」要能連回左邊那一台
            _route = "";
            TransferProgress.Visibility = CancelTransferButton.Visibility = Visibility.Collapsed;
        }
        SetTransferText(result, kind);
        ResumeButton.Visibility = _batch != null ? Visibility.Visible : Visibility.Collapsed;
        await ShowLocalAsync(_localPath);
        await ShowRemoteAsync(_remotePath);
    }

    // 進度每 32KB 回報一次，高速時每秒上千次；畫面只需每秒更新約 8 次
    readonly System.Diagnostics.Stopwatch _transferClock = new();
    long _lastUiTick = -1000;

    void ReportProgress(string name, long done)
    {
        if (_transferCts == null) return; // 傳輸結束後才輪到的回報，不能蓋掉結果
        long now = _transferClock.ElapsedMilliseconds;
        if (now - _lastUiTick < 120) return;
        _lastUiTick = now;
        double pct = _totalBytes > 0 ? 100.0 * done / _totalBytes : 0;
        double speed = now > 0 ? Math.Max(0, done - _resumedBytes) / (now / 1000.0) : 0;
        TransferProgress.Value = pct;
        string count = _totalFiles > 1 ? L.F($"（{Math.Min(_fileNo, _totalFiles)}/{_totalFiles}）") : "";
        TransferText.Text = _route.Length > 0 ? L.F($"{_route}：{name}{count}") : L.F($"{_transferWhat}中：{name}{count}");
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
            if (_side != null) data.SetData(typeof(SideDrag), new SideDrag(this, items));
            else data.SetData(DataFormats.FileDrop, items.Select(i => i.FullPath).ToArray());
        }
        else data.SetData(RemoteDragFormat, items);
        DragDrop.DoDragDrop(list, data, DragDropEffects.Copy);
    }

    internal static T? FindAncestor<T>(DependencyObject? o) where T : DependencyObject
    {
        while (o != null && o is not T) o = o is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(o) : LogicalTreeHelper.GetParent(o);
        return o as T;
    }

    // 拖到遠端：本機清單或檔案總管的檔案 → 上傳
    void RemoteList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(typeof(SideDrag))) && _transferCts == null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void RemoteList_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(SideDrag)) is SideDrag drag) { if (drag.From == this) _ = RelayAsync(true, drag.Items); }
        else if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) _ = UploadAsync(paths.ToList());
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
        RemoteEdits.Disconnected(this);
        CloseTools();
        LeaveUnfinished();
        CloseSide();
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
