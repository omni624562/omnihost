using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace RemoteHub;

/// <summary>
/// 管理已信任的主機金鑰（known_hosts.txt，每行「鍵 指紋」）：列出並刪除。
/// 鍵的格式：SSH 是「ssh:主機:Port」，VNC 憑證是「主機:Port」；經由 tunnel 的主機後面加「~tunnel 識別碼」。
/// </summary>
public partial class KnownHostsDialog : Window
{
    public sealed record Entry(string Key, string Server, string Host, string Fingerprint); // 需為 public，繫結才讀得到

    readonly string _path;
    readonly IReadOnlyList<ServerProfile> _servers;
    readonly IReadOnlyList<TunnelProfile> _tunnels;

    public KnownHostsDialog(string path, IReadOnlyList<ServerProfile> servers, IReadOnlyList<TunnelProfile> tunnels)
    {
        InitializeComponent();
        (_path, _servers, _tunnels) = (path, servers, tunnels);
        Reload();
    }

    void Reload()
    {
        var entries = new List<Entry>();
        try
        {
            if (File.Exists(_path))
                foreach (var line in File.ReadAllLines(_path))
                {
                    var f = line.Split(' ', 2);
                    if (f.Length == 2) entries.Add(Describe(f[0], f[1]));
                }
        }
        catch (IOException) { }
        List.ItemsSource = entries;
        EmptyText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DeleteButton.IsEnabled = false;
    }

    /// <summary>從鍵找出是哪台伺服器（或 tunnel），顯示名稱與好讀的主機位址。</summary>
    Entry Describe(string key, string fp)
    {
        bool ssh = key.StartsWith("ssh:");
        string rest = ssh ? key[4..] : key;
        var names = _servers.Where(s => rest == $"{s.KeyHost}:{s.Port}" && (ssh ? s.Kind == ServerKind.Ssh : s.Kind == ServerKind.Vnc))
                            .Select(s => s.DisplayName)
                            .Concat(ssh ? _tunnels.Where(t => rest == $"{t.Host}:{t.Port}").Select(t => t.DisplayName + L.T("（tunnel）")) : [])
                            .ToList();
        int tilde = rest.IndexOf('~');
        string host = tilde < 0 ? rest : rest[..tilde] + (rest.LastIndexOf(':') is int c && c > tilde ? rest[c..] : "") + L.T("（經由 tunnel）");
        return new Entry(key, names.Count > 0 ? string.Join(L.T("、"), names) : L.T("（已刪除或不明）"),
                         (ssh ? "SSH " : "VNC ") + host, fp);
    }

    void List_SelectionChanged(object sender, SelectionChangedEventArgs e) => DeleteButton.IsEnabled = List.SelectedItems.Count > 0;

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        var keys = List.SelectedItems.Cast<Entry>().Select(x => x.Key).ToHashSet();
        if (keys.Count == 0) return;
        if (MessageBox.Show(this, L.F($"刪除 {keys.Count} 筆記錄？\n\n下次連線到這些主機時，會再顯示指紋請你確認。"),
                            L.T("刪除已信任的主機金鑰"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            File.WriteAllLines(_path, File.ReadAllLines(_path).Where(l => !keys.Contains(l.Split(' ', 2)[0])));
        }
        catch (IOException ex)
        {
            MessageBox.Show(this, L.T("無法寫入：") + ex.Message, L.T("刪除失敗"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        Reload();
    }
}
