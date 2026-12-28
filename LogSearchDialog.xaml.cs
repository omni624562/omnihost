using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace OmniHost;

/// <summary>搜尋存在這台電腦的工作階段記錄。只讀檔案，不會傳到別的地方。</summary>
public partial class LogSearchDialog : Window
{
    public sealed record Row(string Host, string When, string Count, string Path, IReadOnlyList<int> Lines); // 需為 public，繫結才讀得到

    static readonly System.Windows.Media.Brush Back = MarkedText.Solid(0xFF, 0xF2, 0xC9, 0x4C), Fore = MarkedText.Solid(0xFF, 0x1E, 0x1E, 0x1E);

    readonly List<SessionLogs.LogFile> _files;
    readonly DispatcherTimer _wait = new() { Interval = TimeSpan.FromMilliseconds(300) };
    CancellationTokenSource? _cts;
    string _text = "";
    int _current;

    /// <summary>正在搜尋或等著搜尋。</summary>
    internal bool Busy => _cts != null || _wait.IsEnabled;

    public LogSearchDialog(string folder)
    {
        InitializeComponent();
        _files = SessionLogs.List(folder);
        HostBox.Items.Add(L.T("所有主機"));
        foreach (string host in _files.Select(f => f.Host).Distinct().Order(StringComparer.CurrentCultureIgnoreCase)) HostBox.Items.Add(host);
        HostBox.SelectedIndex = 0;
        HostBox.SelectionChanged += (_, _) => _ = SearchAsync();
        _wait.Tick += (_, _) => _ = SearchAsync();
        SearchBox.TextChanged += (_, _) =>
        {
            SearchHint.Visibility = SearchBox.Text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
            _wait.Stop();
            _wait.Start(); // 打完字再找
        };
        Loaded += (_, _) => SearchBox.Focus();
        Closed += (_, _) => { _wait.Stop(); _cts?.Cancel(); };
        Clear();
    }

    List<SessionLogs.LogFile> Chosen() => HostBox.SelectedIndex <= 0 ? _files : [.. _files.Where(f => f.Host == (string)HostBox.SelectedItem)];

    /// <summary>還沒打字時的說明。</summary>
    void Clear()
    {
        Files.ItemsSource = null;
        Summary.Text = L.F($"共 {Chosen().Count} 個記錄檔，都在這台電腦上，搜尋時不會傳到別的地方。");
        Empty(_files.Count > 0 ? "" : L.T("還沒有工作階段記錄。\n在伺服器設定打開「連線後自動記錄終端機輸出」，或在 SSH 分頁的選單按「從現在開始記錄」，之後就能在這裡找。"));
    }

    void Empty(string text)
    {
        EmptyText.Text = text;
        EmptyText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    async Task SearchAsync()
    {
        _wait.Stop();
        _cts?.Cancel();
        string text = SearchBox.Text.Trim();
        if (text.Length == 0) { _cts = null; Clear(); return; }
        var cts = _cts = new CancellationTokenSource();
        var files = Chosen();
        Summary.Text = L.T("搜尋中…");
        List<SessionLogs.Hit> hits;
        try { hits = await Task.Run(() => SessionLogs.Search(files, text, cts.Token)); }
        catch (OperationCanceledException) { return; }
        if (_cts != cts) return; // 又打了別的字，或視窗關了
        _text = text;
        Summary.Text = L.F($"在 {files.Count} 個記錄檔裡找到 {hits.Sum(h => h.Lines.Count)} 處");
        Empty(hits.Count > 0 ? "" : L.F($"找不到「{text}」"));
        Files.ItemsSource = hits.Select(h => new Row(h.File.Host, When(h.File), L.F($"{h.Lines.Count} 處"), h.File.Path, h.Lines)).ToList();
        Files.SelectedIndex = hits.Count > 0 ? 0 : -1;
        _cts = null;
    }

    static string When(SessionLogs.LogFile f) => f.Start.ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture) + "–" +
        f.End.ToString(f.End.Date == f.Start.Date ? "HH:mm" : "MM/dd HH:mm", CultureInfo.InvariantCulture);

    void Files_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        Lines.ItemsSource = null;
        Actions.IsEnabled = false;
        if (Files.SelectedItem is not Row row) return;
        try { Lines.ItemsSource = SessionLogs.Read(row.Path).Select(l => new Marked(l, SessionLogs.Marks(l, _text), Back, Fore)).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Summary.Text = L.F($"無法開啟：{ex.Message}"); return; }
        Actions.IsEnabled = true;
        _current = 0;
        Go(0);
    }

    /// <summary>上一處、下一處；到頭了就換到上一個、下一個檔案。</summary>
    void Go(int step)
    {
        if (Files.SelectedItem is not Row row || Lines.Items.Count == 0) return;
        int next = _current + step;
        if (next < 0 || next >= row.Lines.Count)
        {
            Files.SelectedIndex = (Files.SelectedIndex + step + Files.Items.Count) % Files.Items.Count;
            Files.ScrollIntoView(Files.SelectedItem);
            row = (Row)Files.SelectedItem;
            next = step < 0 ? row.Lines.Count - 1 : 0;
        }
        _current = next;
        int at = Math.Min(row.Lines[next], Lines.Items.Count - 1);
        Lines.UpdateLayout();
        foreach (int i in new[] { Math.Min(at + 6, Lines.Items.Count - 1), Math.Max(at - 6, 0), at }) Lines.ScrollIntoView(Lines.Items[i]); // 前後幾行也要看得到
        Lines.SelectedIndex = at;
    }

    void Previous_Click(object sender, RoutedEventArgs e) => Go(-1);
    void Next_Click(object sender, RoutedEventArgs e) => Go(1);

    /// <summary>選取的行，照原本的順序。</summary>
    internal string SelectedText()
    {
        var picked = Lines.SelectedItems.Cast<Marked>().ToHashSet();
        return string.Join(Environment.NewLine, Lines.Items.Cast<Marked>().Where(picked.Contains).Select(l => l.Text));
    }

    void Copy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(SelectedText()); } catch (System.Runtime.InteropServices.ExternalException) { }
    }

    void Open_Click(object sender, RoutedEventArgs e)
    {
        if (Files.SelectedItem is not Row row) return;
        try { using var _ = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe")) { ArgumentList = { row.Path } }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { Summary.Text = L.F($"無法開啟：{ex.Message}"); }
    }

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F3) Go(Keyboard.Modifiers == ModifierKeys.Shift ? -1 : 1);
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && Lines.IsKeyboardFocusWithin) Copy_Click(sender, e);
        else return;
        e.Handled = true;
    }
}
