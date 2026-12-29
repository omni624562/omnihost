using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace OmniHost;

/// <summary>兩邊清單的排序與篩選，以及遠端的常用路徑。</summary>
public partial class SftpView
{
    /// <summary>有變更要存進伺服器清單（常用路徑）。</summary>
    public event Action? ProfileChanged;

    List<FileItem> _localItems = [];
    (string Key, bool Down) _localSort = ("name", false), _remoteSort = ("name", false);

    /// <summary>資料夾一律在檔案前面；大小、時間相同的再依名稱。</summary>
    static List<FileItem> Sorted(IEnumerable<FileItem> items, (string Key, bool Down) sort)
    {
        var folders = items.OrderByDescending(i => i.IsDir);
        var names = StringComparer.CurrentCultureIgnoreCase;
        return [.. sort switch
        {
            ("size", false) => folders.ThenBy(i => i.IsDir ? 0 : i.Size).ThenBy(i => i.Name, names),
            ("size", true) => folders.ThenByDescending(i => i.IsDir ? 0 : i.Size).ThenBy(i => i.Name, names),
            ("time", false) => folders.ThenBy(i => i.Modified).ThenBy(i => i.Name, names),
            ("time", true) => folders.ThenByDescending(i => i.Modified).ThenBy(i => i.Name, names),
            (_, true) => folders.ThenByDescending(i => i.Name, names),
            _ => folders.ThenBy(i => i.Name, names),
        }];
    }

    // 比較中：一邊換了資料夾，另一邊的標示也要更新
    void ApplyLocalFilter() { if (CompareToggle.IsChecked == true) ApplyFilters(); else FillLocal(); }
    void ApplyRemoteFilter() { if (CompareToggle.IsChecked == true) ApplyFilters(); else FillRemote(); }

    void FillLocal() => Fill(LocalList, _localItems.Where(i => (_side == null || ShowHiddenToggle.IsChecked == true || !i.Name.StartsWith('.')) && Wanted(i)), _localSort, LocalFilter, LocalFilterHint, LocalNoMatch, LocalHeader);

    /// <summary>預設不顯示「.」開頭的隱藏檔；按「顯示隱藏檔」才列出。</summary>
    void FillRemote()
    {
        Fill(RemoteList, _remoteItems.Where(i => (ShowHiddenToggle.IsChecked == true || !i.Name.StartsWith('.')) && Wanted(i)), _remoteSort, RemoteFilter, RemoteFilterHint, RemoteNoMatch, RemoteHeader);
        ShowFind();
    }

    static void Fill(ListView list, IEnumerable<FileItem> items, (string Key, bool Down) sort, TextBox filter, TextBlock hint, TextBlock noMatch, Grid header)
    {
        string text = filter.Text.Trim();
        hint.Visibility = Show(filter.Text.Length == 0);
        var shown = Sorted(items.Where(i => text.Length == 0 || i.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase)), sort);
        // 看不見的項目不留在選取裡，刪除、傳輸才不會動到它
        var selected = list.SelectedItems.Cast<FileItem>().Where(shown.Contains).ToList();
        list.ItemsSource = shown;
        foreach (var i in selected) list.SelectedItems.Add(i);
        noMatch.Text = L.F($"沒有名稱包含「{text}」的項目");
        noMatch.Visibility = Show(text.Length > 0 && shown.Count == 0);
        foreach (Button b in header.Children)
        {
            string key = (string)b.Tag, label = key switch { "size" => L.T("大小"), "time" => L.T("修改時間"), _ => L.T("名稱") };
            b.Content = key != sort.Key ? label : label + (sort.Down ? " ↓" : " ↑");
        }
    }

    /// <summary>按同一欄就反向；換一欄時，大小和時間先看最大、最新的。</summary>
    static (string, bool) Next((string Key, bool Down) now, object sender) =>
        (string)((Button)sender).Tag is var key && key == now.Key ? (key, !now.Down) : (key, key != "name");

    void LocalSort_Click(object sender, RoutedEventArgs e) { _localSort = Next(_localSort, sender); ApplyLocalFilter(); }
    void RemoteSort_Click(object sender, RoutedEventArgs e) { _remoteSort = Next(_remoteSort, sender); ApplyRemoteFilter(); }
    void LocalFilter_Changed(object sender, TextChangedEventArgs e) => ApplyLocalFilter();
    void RemoteFilter_Changed(object sender, TextChangedEventArgs e) => ApplyRemoteFilter();

    void Filter_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        ((TextBox)sender).Clear();
        e.Handled = true;
    }

    // ── 常用路徑 ─────────────────────────────────────────

    void Places_Click(object sender, RoutedEventArgs e)
    {
        var menu = PlacesButton.ContextMenu = new ContextMenu { FontSize = 14, PlacementTarget = PlacesButton, Placement = PlacementMode.Bottom };
        void Item(string text, Action click, bool check = false, string glyph = "")
        {
            // 用 TextBlock 顯示：路徑裡的「_」才不會被當成快速鍵
            var item = new MenuItem { Header = new TextBlock { Text = text, MaxWidth = 420, TextTrimming = TextTrimming.CharacterEllipsis }, IsCheckable = check, IsChecked = check, Icon = glyph.Length > 0 ? MenuIcon.Of(glyph) : null, ToolTip = check || text.Length < 50 ? null : text };
            System.Windows.Automation.AutomationProperties.SetName(item, text);
            item.Click += (_, _) => click();
            menu.Items.Add(item);
        }
        void Title(string text) => menu.Items.Add(new MenuItem { Header = text, IsEnabled = false, FontSize = 12 });
        Title(L.T("左右資料夾"));
        AddPairs(menu);
        if (CurrentPair is { } pair) Item(L.T("移除目前這組"), () => RemovePair(pair), glyph: "\uE738");
        else if (_localPath.Length > 0) Item(L.T("記住目前左右兩邊…"), SavePair, glyph: "\uE710");
        menu.Items.Add(new Separator());
        Title(L.T("右邊的資料夾"));
        foreach (string path in Profile.RemotePlaces) Item(path, () => _ = ShowRemoteAsync(path), path == _remotePath);
        if (Profile.RemotePlaces.Contains(_remotePath)) Item(L.T("移除目前的資料夾"), () => SavePlaces(Profile.RemotePlaces.Where(p => p != _remotePath)), glyph: "\uE738");
        else Item(L.T("加入目前的資料夾"), () => SavePlaces(Profile.RemotePlaces.Append(_remotePath)), glyph: "\uE710");
        if (Profile.RemotePlaces.Count > 0) Item(L.T("管理…"), () =>
        {
            var dlg = new LinesDialog(L.F($"「{Profile.DisplayName}」的常用路徑"), L.T("一行一個遠端資料夾，照這裡的順序顯示。刪掉整行就是移除，不會動到主機上的資料夾。"), Profile.RemotePlaces) { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() == true) SavePlaces(dlg.Lines);
        }, glyph: "\uE70F");
        menu.IsOpen = true;
    }

    void SavePlaces(IEnumerable<string> places)
    {
        Profile.RemotePlaces = [.. places.Select(p => p.Trim()).Where(p => p.Length > 0).Distinct()];
        ProfileChanged?.Invoke();
    }
}
