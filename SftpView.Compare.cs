using System.Windows;
using System.Windows.Controls;

namespace OmniHost;

/// <summary>和另一邊同名項目比較的結果。</summary>
public enum Difference
{
    None,
    /// <summary>大小和時間都一樣。</summary>
    Same,
    /// <summary>另一邊沒有。</summary>
    Only,
    /// <summary>大小不同，這邊的修改時間比較新。</summary>
    Newer,
    /// <summary>大小不同，這邊的修改時間比較舊。</summary>
    Older,
    /// <summary>大小不同，修改時間相同。</summary>
    Size,
    /// <summary>大小相同，只有時間不同：可能只是重新存檔，或主機不讓程式改時間，但也可能真的改過。</summary>
    Time,
    /// <summary>一邊是檔案，一邊是資料夾。</summary>
    Kind,
    /// <summary>兩邊都有的資料夾：裡面沒有比。</summary>
    Folder,
}

/// <summary>比較兩邊目前的資料夾：只看檔名、大小與修改時間，不讀內容，也不會自己傳檔或刪除。</summary>
public partial class SftpView
{
    HashSet<string> _localHidden = []; // 本機清單沒有列出的隱藏檔名稱
    bool Comparing => CompareToggle.IsChecked == true && _localPath.Length > 0;

    /// <param name="hidden">另一邊有、但是沒有列出來的名稱：不能說成「只有這邊」。</param>
    internal static Difference Compare(FileItem item, FileItem? other, bool hidden = false)
    {
        if (other == null) return hidden ? Difference.None : Difference.Only;
        if (item.IsDir != other.IsDir) return Difference.Kind;
        if (item.IsDir) return Difference.Folder;
        double later = ((item.Modified ?? default) - (other.Modified ?? default)).TotalSeconds;
        bool sameTime = Math.Abs(later) <= 2; // SFTP 的時間只到秒，有些檔案系統是 2 秒
        return item.Size == other.Size ? sameTime ? Difference.Same : Difference.Time
            : sameTime ? Difference.Size : later > 0 ? Difference.Newer : Difference.Older;
    }

    void Mark(bool compare)
    {
        // 遠端的檔名分大小寫，照原樣比
        static Dictionary<string, FileItem> ByName(List<FileItem> items) => items.DistinctBy(i => i.Name).ToDictionary(i => i.Name);
        var (local, remote) = (ByName(_localItems), ByName(_remoteItems));
        foreach (var i in _localItems) i.SetDifference(compare ? Compare(i, remote.GetValueOrDefault(i.Name)) : Difference.None);
        foreach (var i in _remoteItems) i.SetDifference(compare ? Compare(i, local.GetValueOrDefault(i.Name), _localHidden.Contains(i.Name)) : Difference.None);
    }

    bool Wanted(FileItem i) => !Comparing || OnlyDifferent.IsChecked != true || i.Difference != Difference.Same;

    void Compare_Changed(object sender, RoutedEventArgs e)
    {
        CompareBar.Visibility = Show(CompareToggle.IsChecked == true);
        ApplyFilters();
    }

    void ApplyFilters()
    {
        Mark(Comparing);
        FillLocal();
        FillRemote();
        if (CompareToggle.IsChecked == true) ShowCompared();
    }

    static bool ToSend(FileItem i) => i.Difference is Difference.Only or Difference.Newer;

    void ShowCompared()
    {
        var (local, remote) = (LocalList.Items.Cast<FileItem>().ToList(), RemoteList.Items.Cast<FileItem>().ToList());
        // 兩邊都有的只算一次：從本機這邊算，再加上只有遠端有的
        var all = local.Concat(remote.Where(i => i.Difference == Difference.Only)).ToList();
        int different = all.Count(i => i.Difference is Difference.Only or Difference.Newer or Difference.Older or Difference.Size or Difference.Kind), time = all.Count(i => i.Difference == Difference.Time);
        CompareText.Text = !Comparing ? L.T("請先在左邊打開要比較的資料夾")
            : (different > 0 ? L.F($"{different} 項不同") : L.T("沒有不同的項目")) + (time > 0 ? L.T("，") + L.F($"{time} 項只有時間不同") : "");
        void Set(Button b, List<FileItem> items, Func<int, string> text)
        {
            int n = items.Count(ToSend);
            b.Content = text(n);
            b.IsEnabled = n > 0;
        }
        CompareFolders.IsEnabled = Comparing;
        Set(PickUpload, local, n => _side != null ? L.F($"選取要傳到右邊的（{n}）") : L.F($"選取要上傳的（{n}）"));
        Set(PickDownload, remote, n => _side != null ? L.F($"選取要傳到左邊的（{n}）") : L.F($"選取要下載的（{n}）"));
    }

    void PickUpload_Click(object sender, RoutedEventArgs e) => Pick(LocalList, RemoteList);
    void PickDownload_Click(object sender, RoutedEventArgs e) => Pick(RemoteList, LocalList);

    static void Pick(ListView list, ListView other)
    {
        other.UnselectAll();
        list.UnselectAll();
        foreach (var i in list.Items.Cast<FileItem>().Where(ToSend)) list.SelectedItems.Add(i);
        if (list.SelectedItem != null) list.ScrollIntoView(list.SelectedItem);
        list.Focus();
    }
}
