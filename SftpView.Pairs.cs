using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace OmniHost;

/// <summary>記住左右兩邊的資料夾，按一下一起切過去。放在「常用路徑」選單的上半部。</summary>
public partial class SftpView
{
    /// <summary>目前開著的這一組；null = 沒有記住。</summary>
    ServerProfile.FolderPair? CurrentPair => Profile.FolderPairs?.FirstOrDefault(p => p.Side == _side?.Profile.Id && p.Left == _localPath && p.Right == _remotePath);

    void AddPairs(ContextMenu menu)
    {
        // 路徑太長時省略中間，兩邊都看得到最後的資料夾
        static string Short(string path) => path.Length <= 34 ? path : path[..8] + "…" + path[^25..];
        foreach (var p in Profile.FolderPairs ?? [])
        {
            string host = p.Side is { } id ? (Host(id)?.DisplayName ?? L.T("已刪除的主機")) + L.T("：") : "";
            var where = new TextBlock { Text = host + Short(p.Left) + "　↔　" + Short(p.Right), FontSize = 12, MaxWidth = 520, TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Left };
            where.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            bool now = p == CurrentPair;
            var name = new TextBlock { Text = p.Name, FontWeight = FontWeights.SemiBold, MaxWidth = 520, TextTrimming = TextTrimming.CharacterEllipsis };
            string full = host + p.Left + "　↔　" + p.Right;
            var item = new MenuItem { Header = new StackPanel { Children = { name, where } }, IsCheckable = now, IsChecked = now, ToolTip = full };
            System.Windows.Automation.AutomationProperties.SetName(item, p.Name + L.T("，") + full);
            item.Click += (_, _) => _ = OpenPairAsync(p);
            menu.Items.Add(item);
        }
    }

    void RemovePair(ServerProfile.FolderPair p) => SavePairs(Profile.FolderPairs!.Where(x => x != p));

    /// <summary>資料夾或主機已經不在：開不了，問要不要從選單移除。</summary>
    void OfferRemove(ServerProfile.FolderPair p, string why)
    {
        SetEditText(why, StatusKind.Error);
        if (ConfirmDialog.Ask(Window.GetWindow(this), L.T("左右資料夾"), why + "\n\n" + L.F($"要從選單移除「{p.Name}」嗎？資料夾和檔案都不會動。"), L.T("移除")) == MessageBoxResult.Yes) RemovePair(p);
    }

    ServerProfile? Host(Guid id) => OtherHosts?.Invoke().FirstOrDefault(s => s.Id == id);

    void SavePair()
    {
        string left = _localPath, right = _remotePath;
        var side = _side?.Profile.Id;
        var dlg = new NameDialog(L.T("記住左右資料夾"), left + "　↔　" + right, RemoteEdits.SafeName(right.TrimEnd('/').Split('/')[^1])) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;
        // 同樣的兩邊再記一次就是改名稱
        SavePairs([.. (Profile.FolderPairs ?? []).Where(p => (p.Side, p.Left, p.Right) != (side, left, right)), new(dlg.Value, left, right, side)]);
    }

    void SavePairs(IEnumerable<ServerProfile.FolderPair> pairs)
    {
        Profile.FolderPairs = pairs.ToList() is { Count: > 0 } list ? list : null;
        ProfileChanged?.Invoke();
    }

    async Task OpenPairAsync(ServerProfile.FolderPair p)
    {
        if (_sftp == null) return;
        if (_side?.Profile.Id != p.Side)
        {
            if (_transferCts != null) { SetEditText(L.T("正在傳其他檔案，等傳完再試"), StatusKind.Error); return; }
            var host = p.Side is { } id ? Host(id) : null;
            if (p.Side != null && host == null) { OfferRemove(p, L.F($"「{p.Name}」左邊的主機已經不在清單裡")); return; }
            await OpenSideAsync(host);
            if (_side?.Profile.Id != p.Side || _sftp == null) return; // 連不上：原因已經顯示
        }
        if (p.Side == null && !Directory.Exists(p.Left)) { OfferRemove(p, L.F($"找不到這台電腦的資料夾：{p.Left}")); return; }
        await ShowLocalAsync(p.Left);
        await ShowRemoteAsync(p.Right);
    }
}
