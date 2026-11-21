using System.Windows;

namespace VncPiViewer;

/// <summary>新增或編輯一台伺服器。按「刪除」時 Deleted = true。</summary>
public partial class ServerDialog : Window
{
    public ServerProfile Profile { get; }
    public bool Deleted { get; private set; }

    public sealed record TunnelChoice(Guid? Id, string Label); // 需為 public，WPF 繫結才讀得到 Label

    public ServerDialog(ServerProfile? existing, IEnumerable<TunnelProfile> tunnels)
    {
        InitializeComponent();
        var choices = new List<TunnelChoice> { new(null, "直接連線") };
        choices.AddRange(tunnels.Select(t => new TunnelChoice(t.Id, $"{t.DisplayName}（{t.Address}）")));
        TunnelBox.ItemsSource = choices;
        TunnelBox.SelectedItem = choices.FirstOrDefault(c => c.Id == existing?.TunnelId) ?? choices[0];
        Profile = existing ?? new ServerProfile();
        Title = existing == null ? "新增伺服器" : "編輯伺服器";
        NameBox.Text = Profile.Name;
        HostBox.Text = Profile.Host;
        PortBox.Text = Profile.Port.ToString();
        UserBox.Text = Profile.User;
        EncodingBox.SelectedIndex = Profile.PreferTight ? 0 : 1;
        RememberBox.IsChecked = Profile.RememberPassword;
        DeleteButton.Visibility = existing == null ? Visibility.Collapsed : Visibility.Visible;
        Loaded += (_, _) => (existing == null ? HostBox : NameBox).Focus();
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        string host = HostBox.Text.Trim();
        if (host.Length == 0) { ShowError("請輸入主機位址"); return; }
        if (!int.TryParse(PortBox.Text.Trim(), out int port) || port is < 1 or > 65535) { ShowError("Port 必須是 1～65535"); return; }

        // 主機、Port、經由的 tunnel 改了，或取消記住密碼，舊位址存的密碼就刪掉
        var tunnelId = (TunnelBox.SelectedItem as TunnelChoice)?.Id;
        if (Profile.Host.Length > 0 && (Profile.Host != host || Profile.Port != port || Profile.TunnelId != tunnelId ||
                                        RememberBox.IsChecked != true))
            CredentialStore.Delete(Profile.KeyHost, Profile.Port);

        Profile.Name = NameBox.Text.Trim();
        Profile.Host = host;
        Profile.Port = port;
        Profile.User = UserBox.Text.Trim();
        Profile.PreferTight = EncodingBox.SelectedIndex == 0;
        Profile.RememberPassword = RememberBox.IsChecked == true;
        Profile.TunnelId = tunnelId;
        DialogResult = true;
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, $"要刪除「{Profile.DisplayName}」嗎？已儲存的密碼也會一併刪除。", "刪除伺服器",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        CredentialStore.Delete(Profile.KeyHost, Profile.Port);
        Deleted = true;
        DialogResult = true;
    }

    void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }
}
