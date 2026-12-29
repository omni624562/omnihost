using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using Renci.SshNet;

namespace OmniHost;

/// <summary>在遠端的一個資料夾和子資料夾裡依名稱找檔案。只列出資料夾的內容，不讀取檔案。</summary>
public partial class FindFilesDialog : Window
{
    const int Most = 1000;

    readonly SftpClient _sftp;
    readonly string _root;
    readonly ObservableCollection<FileItem> _found = [];
    CancellationTokenSource? _cts;

    /// <summary>要到這個檔案或資料夾所在的位置。</summary>
    internal event Action<string>? Chosen;

    public FindFilesDialog(SftpClient sftp, string root, string text)
    {
        InitializeComponent();
        (_sftp, _root) = (sftp, root);
        Where.Text = L.F($"在 {root} 裡");
        Where.ToolTip = root;
        FindButton.Content = L.T("尋找");
        List.ItemsSource = _found;
        NameBox.Text = text;
        Loaded += (_, _) => { NameBox.Focus(); NameBox.SelectAll(); _ = FindAsync(); };
        Closed += (_, _) => _cts?.Cancel();
    }

    /// <summary>尋找中再按一次就停止。</summary>
    void Find_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null) _cts.Cancel();
        else if (List.IsKeyboardFocusWithin && List.SelectedItem != null) Go_Click(sender, e); // 在清單上按 Enter
        else _ = FindAsync();
    }

    async Task FindAsync()
    {
        string text = NameBox.Text.Trim();
        if (text.Length == 0 || _cts != null) return;
        var cts = _cts = new CancellationTokenSource();
        _found.Clear();
        FindButton.Content = L.T("停止");
        EmptyText.Text = L.T("尋找中…");
        int folders = 0;
        void Count() => Summary.Text = L.F($"找到 {_found.Count} 個，已經看過 {folders} 個資料夾…");
        Count();
        string end = "";
        try
        {
            int unreadable = await FolderTree.FindAsync(_sftp, _root, text, (f, path) =>
            {
                _found.Add(new() { Name = f.Name, FullPath = path, IsDir = f.IsDirectory, Size = f.Length, Modified = f.LastWriteTime });
                EmptyText.Text = "";
                return _found.Count < Most;
            }, n => { folders = n; Count(); }, cts.Token);
            end = _found.Count >= Most ? L.F($"符合的太多，只列出前 {Most} 個，請把名稱寫得更完整。")
                : L.F($"找到 {_found.Count} 個。") + (unreadable > 0 ? L.F($"有 {unreadable} 個資料夾沒有權限讀取，沒有找。") : "");
        }
        catch (Exception ex) { end = cts.IsCancellationRequested ? L.F($"已停止，找到 {_found.Count} 個。") : L.F($"沒有找完：{ex.Message}"); }
        _cts = null;
        FindButton.Content = L.T("尋找");
        EmptyText.Text = _found.Count > 0 ? "" : L.F($"沒有名稱包含「{text}」的項目");
        Summary.Text = end + (_found.Count > 0 ? L.T("按兩下會跳到它所在的資料夾。") : "");
    }

    void List_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => GoButton.IsEnabled = List.SelectedItem != null;

    void List_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && SftpView.FindAncestor<System.Windows.Controls.ListViewItem>(e.OriginalSource as DependencyObject) != null) Go_Click(sender, e);
    }

    void Go_Click(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is not FileItem item) return;
        Close();
        Chosen?.Invoke(item.FullPath);
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
