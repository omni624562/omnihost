using System.Windows;

namespace OmniHost;

/// <summary>連線記錄視窗：全部，或只看一台伺服器。</summary>
public partial class ConnectionLogDialog : Window
{
    public sealed record Row(string Time, string Name, string Address, string Kind, string Duration, string Result); // 需為 public，繫結才讀得到

    readonly ServerProfile? _server;

    public ConnectionLogDialog(ServerProfile? server)
    {
        InitializeComponent();
        _server = server;
        if (server != null) Title = L.F($"「{server.DisplayName}」的連線記錄");
        Reload();
    }

    void Reload()
    {
        var data = ConnectionLog.Load();
        var rows = data.Entries.Where(e => _server == null || e.Server == _server.Id).OrderByDescending(e => e.Time).Select(Describe).ToList();
        List.ItemsSource = rows;
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.IsEnabled = rows.Count > 0;
        EnabledBox.IsChecked = data.Enabled;
    }

    static Row Describe(ConnectionEntry e)
    {
        string result = e.Seconds != null ? (e.Error.Length > 0 ? L.F($"中斷：{e.Error}") : L.T("已結束"))
                        : e.Error.Length > 0 ? L.F($"沒有連上：{e.Error}")
                        : ConnectionLog.IsActive(e) ? L.T("連線中") : L.T("沒有記錄到結束時間");
        return new(e.Time.ToString("yyyy/MM/dd HH:mm"), e.Name, e.Address, e.Kind, e.Seconds is { } s ? Duration(s) : "", result.ReplaceLineEndings(" "));
    }

    internal static string Duration(double seconds)
    {
        int total = (int)Math.Min(seconds, int.MaxValue), hours = total / 3600, minutes = total / 60 % 60, rest = total % 60;
        return hours > 0 ? L.F($"{hours} 小時 {minutes} 分") : minutes > 0 ? L.F($"{minutes} 分 {rest} 秒") : L.F($"{rest} 秒");
    }

    void Clear_Click(object sender, RoutedEventArgs e)
    {
        string text = _server != null ? L.F($"清除「{_server.DisplayName}」的連線記錄？清除後無法復原。") : L.T("清除全部連線記錄？清除後無法復原。");
        if (ConfirmDialog.Ask(this, L.T("清除連線記錄"), text, L.T("清除")) != MessageBoxResult.Yes) return;
        ConnectionLog.Clear(_server?.Id);
        Reload();
    }

    void Enabled_Click(object sender, RoutedEventArgs e) => ConnectionLog.SetEnabled(EnabledBox.IsChecked == true);
}
