using System.IO;
using System.Windows;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace OmniHost;

/// <summary>沒有完成的上傳、下載或兩台之間的傳輸：按「接續」時，做完的檔案略過，做到一半的檔案從中斷的地方繼續。</summary>
public partial class SftpView
{
    sealed class Batch
    {
        public required bool Upload;
        public required string Target;
        public List<string> Paths = [];     // 上傳：本機路徑
        public List<FileItem> Items = [];   // 下載：遠端項目；兩台之間：來源的項目
        /// <summary>兩台之間傳檔時左邊那一台（Upload = 從左邊傳到右邊）；null = 和這台電腦之間。</summary>
        public ServerProfile? Side;
        /// <summary>比較資料夾後挑的檔案：來源的完整路徑 → 放在 Target 底下的哪裡（用「/」分隔）；null = 直接放在 Target。</summary>
        public Dictionary<string, string>? Relative;
        /// <summary>挑檔案時的來源資料夾，和 Relative 一起用。</summary>
        public string? Root;
        /// <summary>已經完成的檔案（路徑、大小與修改時間；檔案後來改過就重傳）。</summary>
        public readonly HashSet<string> Done = [];
        /// <summary>做到一半的檔案。</summary>
        public string Partial = "";
        /// <summary>下載到一半的暫存檔。</summary>
        public string PartFile = "";
        /// <summary>下載：本機路徑 → 存在那裡的遠端檔案。Windows 不分大小寫，不同的遠端檔案可能變成同一個名稱。</summary>
        public readonly Dictionary<string, string> Targets = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>分頁結束時還沒做完的，重新連線後的新分頁接手（只在程式執行期間）。</summary>
    static readonly Dictionary<string, Batch> Unfinished = [];
    static readonly HashSet<string> PartFiles = [];
    static SftpView() => Application.Current.Exit += (_, _) => { foreach (string f in PartFiles.ToList()) DeletePart(f); };

    /// <summary>從伺服器上的檔案接續時往回多傳一點：斷線那時最後幾段不一定照順序寫完。</summary>
    const long UploadOverlap = 4 * 1024 * 1024;

    Batch? _batch;
    int _renamed;       // 這次因為名稱重複而改名的檔案數
    long _resumedBytes; // 這次不必重傳的部分，算速度時扣掉

    static string FileKey(string path, long size, DateTime? time) => $"{path}|{size}|{time?.Ticks}";

    static void DeletePart(string file)
    {
        PartFiles.Remove(file);
        if (file.Length == 0) return;
        try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    void SetBatch(Batch? batch)
    {
        if (_batch != null && _batch != batch) DeletePart(_batch.PartFile);
        _batch = batch;
    }

    /// <summary>這個檔案不必重傳：算進進度並略過。</summary>
    bool AlreadyDone(string key, long size)
    {
        if (_batch?.Done.Contains(key) != true) return false;
        _fileNo++;
        _doneBytes += size;
        _resumedBytes += size;
        return true;
    }

    void MarkDone(string key)
    {
        _batch!.Done.Add(key);
        _batch.Partial = _batch.PartFile = "";
    }

    Task RunBatchAsync(Batch batch)
    {
        SetBatch(batch);
        if (batch.Side != null) return RunRelayAsync(batch);
        return batch.Upload
            ? RunTransferAsync("上傳", async ct =>
            {
                _totalBytes = batch.Paths.Sum(LocalSize);
                _totalFiles = batch.Paths.Sum(LocalCount);
                var made = new HashSet<string>();
                foreach (var p in batch.Paths)
                    await UploadItemAsync(p, batch.Relative is { } to ? await RemoteTargetAsync(_sftp!, batch.Target, to[p], made, ct) : RemoteJoin(batch.Target, Path.GetFileName(p.TrimEnd('\\'))), ct);
                SetBatch(null);
            })
            : RunTransferAsync("下載", async ct =>
            {
                _totalBytes = 0;
                foreach (var i in batch.Items) _totalBytes += await RemoteSizeAsync(i, ct);
                foreach (var i in batch.Items)
                {
                    string to = LocalTarget(batch.Target, batch.Relative?[i.FullPath] ?? RemoteEdits.SafeName(i.Name));
                    if (batch.Relative != null) Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    await DownloadItemAsync(i, to, ct);
                }
                SetBatch(null);
            });
    }

    void Resume_Click(object sender, RoutedEventArgs e)
    {
        if (_batch != null && _sftp != null && _transferCts == null) _ = _batch.Side != null ? ResumeRelayAsync(_batch) : RunBatchAsync(_batch);
    }

    /// <summary>重新連線後，接手上一個分頁沒做完的。</summary>
    void TakeUnfinished()
    {
        if (!Unfinished.Remove(ServerKey, out var batch)) return;
        SetBatch(batch);
        SetTransferText(batch.Side is { } side ? batch.Upload ? L.F($"上次從 {side.DisplayName} 傳到 {Profile.DisplayName} 沒有完成") : L.F($"上次從 {Profile.DisplayName} 傳到 {side.DisplayName} 沒有完成")
            : batch.Upload ? L.F($"上次上傳到 {batch.Target} 沒有完成") : L.F($"上次下載到 {batch.Target} 沒有完成"), StatusKind.Info);
        ResumeButton.Visibility = Visibility.Visible;
    }

    void LeaveUnfinished()
    {
        if (_batch == null) return;
        if (Unfinished.Remove(ServerKey, out var old) && old != _batch) DeletePart(old.PartFile);
        Unfinished[ServerKey] = _batch;
        _batch = null;
    }

    /// <summary>上傳一個檔案；上次傳到一半的，確認內容接得起來才從中間繼續。</summary>
    async Task UploadFileAsync(string local, string remote, string key, IProgress<long> progress, CancellationToken ct)
    {
        var sftp = _sftp!;
        await using var input = File.OpenRead(local);
        long start = _batch!.Partial == key ? await ResumePointAsync(sftp, input, remote, ct) : 0;
        _batch.Partial = key;
        if (start == 0)
        {
            await sftp.UploadFileAsync(input, remote, true, new Progress<UploadFileProgressReport>(r => progress.Report((long)r.TotalBytesUploaded)), ct);
        }
        else
        {
            _resumedBytes += start;
            await WriteFromAsync(sftp, input, remote, start, progress, ct);
            await CheckSizeAsync(sftp, remote, input.Length, ct);
        }
        await KeepTimeAsync(sftp, remote, File.GetLastWriteTimeUtc(local));
    }

    /// <summary>傳完後把修改時間改成和來源一樣，比較資料夾時才看得出哪一邊是新的。只能寫入、不是擁有者的檔案改不了時間，檔案已經傳好，所以不當成失敗。</summary>
    internal static async Task KeepTimeAsync(SftpClient sftp, string remote, DateTime utc)
    {
        if (utc.Year is < 1971 or > 2100) return; // SFTP 只能存 1970～2106 年
        try { await Task.Run(() => sftp.SetLastWriteTimeUtc(remote, utc)); }
        catch (Renci.SshNet.Common.SshException ex) when (ex is not Renci.SshNet.Common.SshConnectionException) { }
    }

    static async Task CheckSizeAsync(SftpClient sftp, string remote, long expected, CancellationToken ct)
    {
        if ((await sftp.GetAttributesAsync(remote, ct)).Size != expected) throw new IOException(L.T("接續後的檔案大小不對，請重新上傳"));
    }

    /// <summary>可以從哪裡接續；0 = 從頭傳。</summary>
    static async Task<long> ResumePointAsync(SftpClient sftp, Stream input, string remote, CancellationToken ct)
    {
        if (!await sftp.ExistsAsync(remote, ct)) return 0;
        long size = (await sftp.GetAttributesAsync(remote, ct)).Size;
        long start = size - UploadOverlap;
        const int check = 32 * 1024;
        if (start < check || size > input.Length) return 0;
        // 接續點之前的一段要和來源相同，才確定是同一個檔案
        byte[] mine = new byte[check], theirs = new byte[check];
        input.Position = start - check;
        await input.ReadExactlyAsync(mine, ct);
        await using (var there = await sftp.OpenAsync(remote, FileMode.Open, FileAccess.Read, ct))
        {
            there.Seek(start - check, SeekOrigin.Begin);
            await there.ReadExactlyAsync(theirs, ct);
        }
        if (mine.AsSpan().SequenceEqual(theirs)) return start;
        input.Position = 0;
        return 0;
    }

    /// <summary>從中間開始寫。一次只等一段回應會很慢，所以開好幾個寫入點輪流寫。</summary>
    static async Task WriteFromAsync(SftpClient sftp, Stream input, string remote, long start, IProgress<long> progress, CancellationToken ct)
    {
        const int chunk = 128 * 1024, writers = 16;
        var streams = new SftpFileStream?[writers];
        var tasks = new Task[writers];
        Array.Fill(tasks, Task.CompletedTask);
        try
        {
            input.Position = start;
            long at = start, length = input.Length;
            for (int i = 0; at < length; i = (i + 1) % writers)
            {
                await tasks[i];
                ct.ThrowIfCancellationRequested();
                var data = new byte[(int)Math.Min(chunk, length - at)];
                await input.ReadExactlyAsync(data, ct);
                var stream = streams[i] ??= await sftp.OpenAsync(remote, FileMode.Open, FileAccess.Write, ct);
                tasks[i] = WriteAsync(stream, at, data, ct);
                at += data.Length;
                progress.Report(at);
            }
            await Task.WhenAll(tasks);
        }
        finally
        {
            try { await Task.WhenAll(tasks); } catch (Exception) { } // 等全部停下來才關檔
            foreach (var s in streams)
                try { s?.Dispose(); } catch (Exception) { } // 已經斷線時關檔會失敗，上面的錯誤才是原因
        }

        static async Task WriteAsync(SftpFileStream stream, long at, byte[] data, CancellationToken ct)
        {
            stream.Seek(at, SeekOrigin.Begin);
            await stream.WriteAsync(data, ct);
            await stream.FlushAsync(ct);
        }
    }

    /// <summary>這個遠端檔案要存在哪裡；同一批裡已經有別的檔案用了這個名稱，就在後面加上編號（接續時編號不變）。</summary>
    string ClaimLocal(string local, string remote)
    {
        string name = Path.GetFileName(local), stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
        if (stem.Length == 0) (stem, ext) = (name, "");
        string to = local;
        for (int n = 2; ; n++)
        {
            if (_batch!.Targets.GetValueOrDefault(to) == remote) break;
            if (!_batch.Targets.ContainsKey(to) && (to == local || !Path.Exists(to))) { _batch.Targets[to] = remote; break; }
            to = Path.Combine(Path.GetDirectoryName(local)!, $"{stem} ({n}){ext}");
        }
        if (to != local) _renamed++;
        return to;
    }

    /// <summary>下載時的暫存檔：不能用到使用者自己的，或同一批裡別的檔案的名稱。</summary>
    string PartName(string local)
    {
        string part = local + ".part";
        for (int n = 2; _batch!.Targets.ContainsKey(part) || Path.Exists(part) && !PartFiles.Contains(part); n++) part = $"{local}.part{n}";
        return part;
    }

    /// <summary>標上「來自網路」（和瀏覽器下載的一樣），Windows 打開程式或 Office 檔時才會先警告。</summary>
    internal static void MarkDownloaded(string file)
    {
        try { File.WriteAllText(file + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // FAT 隨身碟等存不了標記
    }

    /// <summary>下載一個檔案到暫存檔，完成才換掉原本的檔案；上次下載到一半的從暫存檔的結尾繼續。</summary>
    async Task DownloadFileAsync(FileItem item, string local, string key, IProgress<long> progress, CancellationToken ct)
    {
        var sftp = _sftp!;
        string part = _batch!.PartFile;
        bool resume = _batch.Partial == key && File.Exists(part) && new FileInfo(part).Length is > 0 and var have && have <= item.Size &&
                      (await sftp.GetAttributesAsync(item.FullPath, ct)).LastWriteTime == item.Modified; // 大小相同但改過：從頭下載，不能把新舊內容接在一起
        if (!resume)
        {
            DeletePart(part);
            _batch.Targets.Remove(part);
            part = PartName(local);
            (_batch.Partial, _batch.PartFile) = (key, part);
            PartFiles.Add(part);
        }
        _batch.Targets[part] = part; // 同一批裡如果有同名的檔案，要避開它
        await using (var output = new FileStream(part, resume ? FileMode.Append : FileMode.Create, FileAccess.Write))
        {
            if (resume)
            {
                long at = output.Position;
                _resumedBytes += at;
                await using var input = await sftp.OpenAsync(item.FullPath, FileMode.Open, FileAccess.Read, ct);
                if (input.Length != item.Size) throw new IOException(L.T("遠端的檔案改過了，請重新下載"));
                input.Seek(at, SeekOrigin.Begin);
                var buffer = new byte[256 * 1024];
                for (int n; (n = await input.ReadAsync(buffer, ct)) > 0;)
                {
                    await output.WriteAsync(buffer.AsMemory(0, n), ct);
                    progress.Report(at += n);
                }
                if (at != item.Size) throw new IOException(L.T("遠端的檔案改過了，請重新下載"));
            }
            else await sftp.DownloadFileAsync(item.FullPath, output, new Progress<DownloadFileProgressReport>(r => progress.Report((long)r.TotalBytesDownloaded)), ct);
        }
        MarkDownloaded(part); // 會改到修改時間，要在下一行之前
        if (item.Modified is { Year: > 1970 } time)
            try { File.SetLastWriteTime(part, time); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // 有些隨身碟和網路磁碟改不了，檔案已經下載好
        File.Move(part, local, true);
        PartFiles.Remove(part);
        _batch.Targets.Remove(part);
    }
}
