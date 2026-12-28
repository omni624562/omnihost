using System.IO;
using System.Windows;
using Renci.SshNet;

namespace OmniHost;

/// <summary>「比較內容」：把左右兩個文字檔並排，標出不同的地方。只讀取，不更改檔案。</summary>
public partial class SftpView
{
    bool _comparing;

    static FileItem? OneFile(System.Windows.Controls.ListView list) => list.SelectedItems.Count == 1 && list.SelectedItem is FileItem { IsDir: false } f ? f : null;

    /// <summary>要比較的兩個檔案：左右各選一個就比那兩個，不然找另一邊的同名檔案。沒有可以比的是 null。</summary>
    (FileItem Left, FileItem Right)? Pair(bool fromLeft)
    {
        if (OneFile(fromLeft ? LocalList : RemoteList) is not { } file) return null;
        var other = OneFile(fromLeft ? RemoteList : LocalList) ?? (fromLeft ? _remoteItems : _localItems).FirstOrDefault(i => !i.IsDir && i.Name == file.Name);
        return other == null ? null : fromLeft ? (file, other) : (other, file);
    }

    void LocalDiff_Click(object sender, RoutedEventArgs e) => _ = DiffAsync(true);
    void RemoteDiff_Click(object sender, RoutedEventArgs e) => _ = DiffAsync(false);

    async Task DiffAsync(bool fromLeft)
    {
        if (Pair(fromLeft) is not var (left, right) || _sftp is not { } sftp || _comparing) return;
        var side = _side;
        _comparing = true;
        SetEditText(L.F($"正在讀取「{left.Name}」…"), StatusKind.Info);
        try
        {
            var a = side == null ? await ReadLocalAsync(left) : await ReadRemoteAsync(side.Sftp, left, side.Profile.DisplayName);
            var b = await ReadRemoteAsync(sftp, right, Profile.DisplayName);
            var dlg = await FileDiffDialog.CreateAsync(a, b);
            SetEditText("", StatusKind.None);
            if (_closing) return;
            dlg.Owner = Window.GetWindow(this);
            dlg.Show();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { SetEditText(L.F($"無法比較：{ex.Message}"), StatusKind.Error); }
        finally { _comparing = false; }
    }

    static async Task<DiffFile> ReadLocalAsync(FileItem item)
    {
        var info = new FileInfo(item.FullPath);
        CheckSize(item, info.Length);
        return Text(item, new(L.T("這台電腦"), item.FullPath, info.LastWriteTime, await File.ReadAllBytesAsync(item.FullPath)));
    }

    static async Task<DiffFile> ReadRemoteAsync(SftpClient sftp, FileItem item, string where)
    {
        var a = await sftp.GetAttributesAsync(item.FullPath, CancellationToken.None);
        if (!a.IsRegularFile) throw new IOException(L.F($"「{item.Name}」不是一般檔案")); // 讀裝置或管線會卡住
        CheckSize(item, a.Size);
        var buffer = new MemoryStream();
        await sftp.DownloadFileAsync(item.FullPath, buffer, CancellationToken.None);
        return Text(item, new(where, item.FullPath, a.LastWriteTime, buffer.ToArray()));
    }

    static void CheckSize(FileItem item, long size)
    {
        if (size > MaxEditSize) throw new IOException(L.F($"「{item.Name}」超過 {FileItem.FormatSize(MaxEditSize)}"));
    }

    static DiffFile Text(FileItem item, DiffFile file) => LooksLikeText(file.Data) ? file : throw new IOException(L.F($"「{item.Name}」不是文字檔"));
}
