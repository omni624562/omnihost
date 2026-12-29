using System.Windows;
using System.Windows.Input;

namespace OmniHost;

/// <summary>比較左右兩個資料夾和裡面所有的子資料夾，勾選後交給檔案分頁傳。比檔名、大小和修改時間，不比內容。</summary>
public partial class FolderDiffDialog : Window
{
    /// <summary>左右各列出一邊；第一個參數回報目前找到幾個檔案。</summary>
    public required Func<IProgress<int>, CancellationToken, Task<(FolderTree Left, FolderTree Right)>> Scan { get; init; }
    /// <summary>開始傳：往右、勾選的檔案。不能傳時回傳原因。</summary>
    public required Func<bool, List<FolderTree.Pair>, string?> Send { get; init; }

    readonly CancellationTokenSource _cts = new();
    readonly bool _hosts, _hidden;
    List<FolderTree.Pair> _pairs = [];

    /// <param name="hosts">左邊是另一台主機，不是這台電腦。</param>
    /// <param name="hidden">有沒有比隱藏檔。</param>
    public FolderDiffDialog(string left, string right, bool hosts, bool hidden)
    {
        InitializeComponent();
        (_hosts, _hidden) = (hosts, hidden);
        LeftHeader.Text = L.F($"左邊：{left}");
        RightHeader.Text = L.F($"右邊：{right}");
        EmptyText.Text = L.T("比較中…");
        Refresh();
        Loaded += (_, _) => _ = ScanAsync();
        Closed += (_, _) => _cts.Cancel();
    }

    async Task ScanAsync()
    {
        var progress = new Progress<int>(n => { if (List.ItemsSource == null) Summary.Text = L.F($"已經列出 {n} 個檔案"); });
        try
        {
            var (left, right) = await Scan(progress, _cts.Token);
            _pairs = await Task.Run(() => FolderTree.Compare(left, right));
            if (_cts.IsCancellationRequested) return;
            foreach (var p in _pairs) p.PropertyChanged += (_, _) => Refresh();
            int time = _pairs.Count(p => p.Difference == Difference.Time), all = left.Files.Keys.Union(right.Files.Keys).Count();
            Summary.Text = L.F($"比了 {all} 個檔案") + " · " + (_pairs.Count > time ? L.F($"{_pairs.Count - time} 個不同") : L.T("沒有不同的檔案"));
            ShowTime.Content = L.F($"也列出只有時間不同的（{time}）");
            ShowTime.Visibility = time > 0 ? Visibility.Visible : Visibility.Collapsed;
            int unreadable = left.Unreadable + right.Unreadable, links = left.Links + right.Links;
            Footnote.Text = L.T("只比檔名、大小和修改時間。覆寫前會先問，不會刪除任何檔案。") + (_hidden ? "" : L.T("沒有比隱藏檔。")) +
                            (unreadable > 0 ? L.F($"有 {unreadable} 個資料夾沒有權限讀取，沒有比。") : "") + (links > 0 ? L.F($"有 {links} 個連結或特殊檔案沒有比。") : "");
            Picks.IsEnabled = true;
            Fill();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_cts.IsCancellationRequested) { Summary.Text = ""; EmptyText.Text = L.F($"無法比較：{ex.Message}"); }
        catch (OperationCanceledException) { }
    }

    void Fill()
    {
        var shown = _pairs.Where(p => p.Difference != Difference.Time || ShowTime.IsChecked == true).ToList();
        foreach (var p in _pairs.Except(shown)) p.Picked = false; // 看不見的不留著勾選
        List.ItemsSource = shown;
        EmptyText.Text = shown.Count > 0 ? "" : L.T("沒有不同的檔案");
        Refresh();
    }

    void Refresh()
    {
        if (_filling) return;
        int right = _pairs.Count(p => p.Picked && p.Left != null), left = _pairs.Count(p => p.Picked && p.Right != null);
        ToRight.Content = _hosts ? L.F($"把勾選的傳到右邊（{right}）→") : L.F($"上傳勾選的（{right}）→");
        ToLeft.Content = _hosts ? L.F($"← 把勾選的傳到左邊（{left}）") : L.F($"← 下載勾選的（{left}）");
        (ToRight.IsEnabled, ToLeft.IsEnabled) = (right > 0, left > 0);
    }

    bool _filling; // 一次改很多個勾選時，最後才更新一次

    void Pick(Func<FolderTree.Pair, bool> wanted)
    {
        _filling = true;
        foreach (var p in List.Items.Cast<FolderTree.Pair>()) p.Picked = p.CanSend && wanted(p);
        _filling = false;
        Refresh();
    }

    void PickLeft_Click(object sender, RoutedEventArgs e) => Pick(p => p.ToRight);
    void PickRight_Click(object sender, RoutedEventArgs e) => Pick(p => p.ToLeft);
    void ShowTime_Click(object sender, RoutedEventArgs e) => Fill();
    void ToRight_Click(object sender, RoutedEventArgs e) => Go(true);
    void ToLeft_Click(object sender, RoutedEventArgs e) => Go(false);
    void Close_Click(object sender, RoutedEventArgs e) => Close();

    void Go(bool toRight)
    {
        if (Send(toRight, [.. _pairs.Where(p => p.Picked && (toRight ? p.Left : p.Right) != null)]) is { } problem) Footnote.Text = problem;
        else Close();
    }

    /// <summary>空白鍵：選取的一起勾選或取消。</summary>
    void List_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space) return;
        e.Handled = true;
        var picked = List.SelectedItems.Cast<FolderTree.Pair>().Where(p => p.CanSend).ToList();
        bool on = picked.Any(p => !p.Picked);
        _filling = true;
        foreach (var p in picked) p.Picked = on;
        _filling = false;
        Refresh();
    }
}
