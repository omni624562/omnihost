using System.IO;
using System.IO.Pipelines;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace OmniHost;

/// <summary>左邊改開另一台主機，兩台之間直接傳檔：資料邊收邊送，經過這台電腦但不存成檔案。</summary>
public partial class SftpView
{
    /// <summary>左邊開著的另一台主機；null = 這台電腦。</summary>
    sealed record Side(ServerProfile Profile, SftpClient Sftp, TunnelLease? Lease, ConnectionLog.Session Log);
    sealed record SideDrag(SftpView From, List<FileItem> Items);
    sealed record Step(string From, string To, bool Dir, long Size, DateTime Time);

    Side? _side;
    TunnelManager? _tunnels;
    string _route = ""; // 正在傳的方向，例如「從 web-1 傳到 test-1」

    /// <summary>左邊可以選的其他主機。</summary>
    public Func<List<ServerProfile>>? OtherHosts { get; init; }
    /// <summary>連到另一台要用的跳板主機和密碼；第二個參數 = 密碼剛被拒絕，要重新問。null = 使用者取消。</summary>
    public Func<ServerProfile, bool, (TunnelProfile? Tunnel, string? Pass)?>? SideLogin { get; init; }
    public Func<ServerProfile, string?>? SidePassphrase { get; init; }

    static string Downloads => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    void Side_Click(object sender, RoutedEventArgs e)
    {
        var menu = SideButton.ContextMenu = new ContextMenu { FontSize = 14, PlacementTarget = SideButton, Placement = PlacementMode.Bottom };
        void Item(string text, ServerProfile? p)
        {
            var item = new MenuItem { Header = text.Replace("_", "__"), IsCheckable = true, IsChecked = _side?.Profile == p };
            item.Click += (_, _) => { if (_side?.Profile != p) _ = OpenSideAsync(p); };
            menu.Items.Add(item);
        }
        Item(L.T("這台電腦"), null);
        foreach (var group in (OtherHosts?.Invoke() ?? []).GroupBy(s => s.Group).OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
        {
            menu.Items.Add(new Separator());
            if (group.Key.Length > 0) menu.Items.Add(new MenuItem { Header = group.Key.Replace("_", "__"), IsEnabled = false, FontSize = 12 });
            foreach (var s in group) Item(s.DisplayName, s);
        }
        menu.IsOpen = true;
    }

    /// <summary>左邊換成另一台主機，或換回這台電腦（null）。連不上時留在原本的。</summary>
    async Task OpenSideAsync(ServerProfile? p)
    {
        if (_transferCts != null || !SideButton.IsEnabled) return;
        if (p == null)
        {
            CloseSide();
            await ShowLocalAsync(Downloads);
            return;
        }
        SideButton.IsEnabled = false;
        try
        {
            for (bool ask = false; ; ask = true)
            {
                if (SideLogin?.Invoke(p, ask) is not { } login || _closing) { SetTransferText(""); return; }
                SetTransferText(L.F($"正在連線到 {p.DisplayName}…"), StatusKind.Info);
                try
                {
                    var side = await ConnectSideAsync(p, login.Tunnel, login.Pass);
                    if (_closing || State != SessionState.Connected) { Disconnect(side); return; }
                    CloseSide();
                    _side = side;
                    side.Sftp.ErrorOccurred += (_, e) => Dispatcher.BeginInvoke(() => SideLost(side, e.Exception));
                    side.Log.Connected();
                    SetTransferText("");
                    ShowSide();
                    await ShowLocalAsync(side.Sftp.WorkingDirectory);
                    return;
                }
                catch (LoginFailedException) when (!p.UsesKeyFile) { }
            }
        }
        catch (Exception ex)
        {
            SetTransferText(ex is OperationCanceledException ? "" : L.F($"無法連線到 {p.DisplayName}：{OverlayLook.Friendly(ex)}"), ex is OperationCanceledException ? StatusKind.None : StatusKind.Error);
        }
        finally { SideButton.IsEnabled = _transferCts == null; }
    }

    async Task<Side> ConnectSideAsync(ServerProfile p, TunnelProfile? tunnel, string? pass)
    {
        TunnelLease? lease = null;
        SftpClient? sftp = null;
        try
        {
            var (host, port) = (p.Host, p.Port);
            if (tunnel != null)
            {
                lease = await _tunnels!.ForwardAsync(tunnel, host, port, CancellationToken.None);
                (host, port) = ("127.0.0.1", lease.LocalPort);
            }
            sftp = new SftpClient(SshLogin.Info(p, host, port, pass, () => SidePassphrase?.Invoke(p))) { KeepAliveInterval = TimeSpan.FromSeconds(30), OperationTimeout = TimeSpan.FromSeconds(60) };
            await SshLogin.ConnectAsync(sftp, p, tunnel, VerifyHostKey);
            return new Side(p, sftp, lease, new(p, true));
        }
        catch
        {
            sftp?.Dispose();
            lease?.Dispose();
            throw;
        }
    }

    static void Disconnect(Side side)
    {
        side.Log.Ended(null);
        try { side.Sftp.Dispose(); } catch (Exception) { }
        side.Lease?.Dispose();
    }

    void CloseSide()
    {
        if (_side is not { } side) return;
        _side = null;
        Disconnect(side);
        ShowSide();
    }

    void SideLost(Side side, Exception ex)
    {
        if (_side != side) return;
        side.Log.Ended(ex.Message);
        CloseSide();
        SetEditText(L.F($"與 {side.Profile.DisplayName} 的連線中斷了"), StatusKind.Error);
        _ = ShowLocalAsync(Downloads);
    }

    /// <summary>左邊的名稱、按鈕與說明跟著換。</summary>
    void ShowSide()
    {
        bool host = _side != null;
        SideName.Text = host ? _side!.Profile.DisplayName : L.T("這台電腦");
        SideIcon.Text = host ? "\uE839" : "\uE7F4";
        AutomationProperties.SetName(SideButton, L.T("左邊顯示哪一台") + " " + SideName.Text);
        LocalDeleteButton.Visibility = Show(!host); // 只負責傳檔；要刪除或改名，到那一台自己的分頁
        LocalMenuUpload.Header = host ? L.T("傳到右邊") : L.T("上傳到右邊");
        RemoteMenuDownload.Header = host ? L.T("傳到左邊") : L.T("下載到左邊");
        string direct = L.T("兩台主機之間直接傳，不會在這台電腦存成檔案");
        UploadButton.ToolTip = host ? direct : L.T("把左邊選取的項目上傳到右邊目前的資料夾");
        DownloadButton.ToolTip = host ? direct : L.T("把右邊選取的項目下載到左邊目前的資料夾");
        AutomationProperties.SetName(UploadButton, host ? L.T("傳到右邊") : L.T("上傳"));
        AutomationProperties.SetName(DownloadButton, host ? L.T("傳到左邊") : L.T("下載"));
        PickUpload.ToolTip = host ? null : L.T("選取左邊較新的和只有左邊有的，再按「上傳」");
        PickDownload.ToolTip = host ? null : L.T("選取右邊較新的和只有右邊有的，再按「下載」");
        UpdateTransferButtons();
    }

    async Task ShowSideAsync(Side side, string path)
    {
        var items = new List<FileItem>();
        try
        {
            await foreach (var f in side.Sftp.ListDirectoryAsync(path, CancellationToken.None))
                if (f.Name is not ("." or "..")) items.Add(ToItem(f));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_side == side) SetEditText(L.F($"無法開啟遠端資料夾：{ex.Message}"), StatusKind.Error);
            return;
        }
        if (_side == side) SetLocal(path.Length > 1 ? path.TrimEnd('/') : path, items, []);
    }

    // ── 兩台之間傳檔 ─────────────────────────────────────

    async Task RelayAsync(bool toRight, List<FileItem> items)
    {
        if (_side is not { } side || _sftp is not { } right || items.Count == 0 || _transferCts != null) return;
        var (to, toName) = toRight ? (right, Profile.DisplayName) : (side.Sftp, side.Profile.DisplayName);
        string target = toRight ? _remotePath : _localPath;
        var existing = new List<string>();
        try
        {
            foreach (var i in items)
                if (await to.ExistsAsync(RemoteJoin(target, i.Name), CancellationToken.None)) existing.Add(i.Name);
        }
        catch (Exception ex) { SetEditText(L.F($"無法開啟遠端資料夾：{ex.Message}"), StatusKind.Error); return; }
        if (_transferCts != null || AskOverwrite(existing, toName) is not { } overwrite || _side != side) return;
        if (!overwrite) items = items.Where(i => !existing.Contains(i.Name)).ToList();
        if (items.Count > 0) await RunBatchAsync(new() { Upload = toRight, Target = target, Items = items, Side = side.Profile });
    }

    /// <summary>接續兩台之間的傳輸：左邊已經不是那一台時先連回去。</summary>
    async Task ResumeRelayAsync(Batch batch)
    {
        if (_side?.Profile != batch.Side)
        {
            await OpenSideAsync(batch.Side);
            if (_side?.Profile != batch.Side || _batch != batch) return;
            await ShowLocalAsync(batch.Upload ? batch.Root ?? RemoteParent(batch.Items[0].FullPath) : batch.Target);
        }
        if (_transferCts == null && _side?.Profile == batch.Side) await RunBatchAsync(batch);
    }

    async Task RunRelayAsync(Batch batch)
    {
        if (_side is not { } side || _sftp is not { } right) return;
        var (from, to) = batch.Upload ? (side.Sftp, right) : (right, side.Sftp);
        var (fromName, toName) = batch.Upload ? (side.Profile.DisplayName, Profile.DisplayName) : (Profile.DisplayName, side.Profile.DisplayName);
        int skipped = 0;
        _route = L.F($"正在從 {fromName} 傳到 {toName}");
        SideButton.IsEnabled = false;
        await RunTransferAsync("傳輸", async ct =>
        {
            var steps = new List<Step>();
            var made = new HashSet<string>();
            foreach (var i in batch.Items) skipped += await PlanAsync(from, i.FullPath, batch.Relative is { } where ? await RemoteTargetAsync(to, batch.Target, where[i.FullPath], made, ct) : RemoteJoin(batch.Target, i.Name), steps, ct);
            _totalBytes = steps.Sum(s => s.Size);
            _totalFiles = steps.Count(s => !s.Dir);
            foreach (var s in steps)
            {
                ct.ThrowIfCancellationRequested();
                if (s.Dir)
                {
                    if (!await to.ExistsAsync(s.To, ct)) await to.CreateDirectoryAsync(s.To, ct);
                    continue;
                }
                string key = FileKey(s.From, s.Size, s.Time);
                if (AlreadyDone(key, s.Size)) continue;
                string name = _current = s.From[(s.From.LastIndexOf('/') + 1)..];
                long before = _doneBytes;
                _fileNo++;
                _lastUiTick = -1000;
                ReportProgress(name, before);
                await RelayFileAsync(from, to, s, key, new Progress<long>(n => ReportProgress(name, before + n)), ct);
                MarkDone(key);
                _doneBytes = before + s.Size;
                _current = "";
            }
            SetBatch(null);
        });
        if (skipped > 0) TransferText.Text += L.F($"（{skipped} 個連結或特殊檔案沒有傳）");
    }

    /// <summary>
    /// 列出要建立的資料夾和要傳的檔案，回傳略過幾個。選取的項目照連結指向的內容傳；
    /// 資料夾裡指向資料夾的連結（可能繞回來）、壞掉的連結，和不是檔案的（讀了會卡住）略過。
    /// </summary>
    static async Task<int> PlanAsync(SftpClient sftp, string path, string to, List<Step> steps, CancellationToken ct)
    {
        var a = await sftp.GetAttributesAsync(path, ct);
        if (!a.IsDirectory)
        {
            if (!a.IsRegularFile) return 1;
            steps.Add(new(path, to, false, a.Size, a.LastWriteTimeUtc));
            return 0;
        }
        steps.Add(new(path, to, true, 0, default));
        int skipped = 0;
        var children = new List<(string Path, string Name, bool Plain)>();
        await foreach (var f in sftp.ListDirectoryAsync(path, ct))
            if (f.Name is not ("." or "..")) children.Add((f.FullName, f.Name, f.IsDirectory || f.IsRegularFile));
        foreach (var c in children)
        {
            if (!c.Plain)
                try { if (!(await sftp.GetAttributesAsync(c.Path, ct)).IsRegularFile) { skipped++; continue; } }
                catch (SftpPathNotFoundException) { skipped++; continue; }
            skipped += await PlanAsync(sftp, c.Path, RemoteJoin(to, c.Name), steps, ct);
        }
        return skipped;
    }

    /// <summary>從一台讀、同時寫到另一台；中間最多暫存 4 MB，寫得慢時讀的那邊會等。上次傳到一半的，確認內容接得起來才從中間繼續。</summary>
    async Task RelayFileAsync(SftpClient from, SftpClient to, Step s, string key, IProgress<long> progress, CancellationToken ct)
    {
        // 清單裡的兩台可能其實是同一台：路徑、大小和時間都一樣就是同一個檔案，寫下去會先把來源清空
        if (s.From == s.To && await to.ExistsAsync(s.To, ct) && await to.GetAttributesAsync(s.To, ct) is var there && there.Size == s.Size && there.LastWriteTimeUtc == s.Time) return;
        if (_batch!.Partial == key)
        {
            await using var input = await from.OpenAsync(s.From, FileMode.Open, FileAccess.Read, ct);
            if (await ResumePointAsync(to, input, s.To, ct) is > 0 and var start)
            {
                _resumedBytes += start;
                await WriteFromAsync(to, input, s.To, start, progress, ct);
                await CheckSizeAsync(to, s.To, s.Size, ct);
                await KeepTimeAsync(to, s.To, s.Time);
                return;
            }
        }
        _batch.Partial = key;
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 4 << 20, resumeWriterThreshold: 2 << 20, useSynchronizationContext: false));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var read = Task.Run(async () =>
        {
            Exception? error = null;
            try { await from.DownloadFileAsync(s.From, pipe.Writer.AsStream(leaveOpen: true), stop.Token); }
            catch (Exception ex) { error = ex; }
            await pipe.Writer.CompleteAsync(error); // 讀取失敗時，寫的那邊會收到同一個錯誤
        }, CancellationToken.None);
        try
        {
            await Task.Run(() => to.UploadFileAsync(pipe.Reader.AsStream(leaveOpen: true), s.To, true, new Progress<UploadFileProgressReport>(r => progress.Report((long)r.TotalBytesUploaded)), stop.Token), CancellationToken.None);
        }
        finally
        {
            stop.Cancel(); // 寫入失敗時讓讀的那邊停下來；都傳完時沒有影響
            await pipe.Reader.CompleteAsync();
            await read;
        }
        await KeepTimeAsync(to, s.To, s.Time);
    }
}
