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
        RdpClipboardBox.IsChecked = Profile.RdpClipboard;
        RdpFollowBox.IsChecked = Profile.RdpFollowSize;
        RdpAudioBox.IsChecked = Profile.RdpAudio;
        RdpDrivesBox.IsChecked = Profile.RdpDrives;
        KindBox.SelectedIndex = Profile.Kind == ServerKind.Rdp ? 1 : 0;
        ApplyKind();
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
        Profile.Kind = SelectedKind;
        Profile.PreferTight = EncodingBox.SelectedIndex == 0;
        Profile.RdpClipboard = RdpClipboardBox.IsChecked == true;
        Profile.RdpFollowSize = RdpFollowBox.IsChecked == true;
        Profile.RdpAudio = RdpAudioBox.IsChecked == true;
        Profile.RdpDrives = RdpDrivesBox.IsChecked == true;
        Profile.RememberPassword = RememberBox.IsChecked == true;
        Profile.TunnelId = tunnelId;
        DialogResult = true;
    }

    ServerKind SelectedKind => KindBox.SelectedIndex == 1 ? ServerKind.Rdp : ServerKind.Vnc;
    ServerKind _shownKind = ServerKind.Vnc;

    void KindBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (RdpOptions == null) return; // InitializeComponent 期間
        // Port 還是另一種類型的預設值時，跟著換成這個類型的預設值
        if (PortBox.Text.Trim() == ServerProfile.DefaultPort(_shownKind).ToString())
            PortBox.Text = ServerProfile.DefaultPort(SelectedKind).ToString();
        ApplyKind();
    }

    /// <summary>依類型顯示對應的欄位：VNC 顯示編碼，RDP 顯示本機資源選項。</summary>
    void ApplyKind()
    {
        _shownKind = SelectedKind;
        bool rdp = _shownKind == ServerKind.Rdp;
        EncodingLabel.Visibility = EncodingBox.Visibility = rdp ? Visibility.Collapsed : Visibility.Visible;
        RdpLabel.Visibility = RdpOptions.Visibility = rdp ? Visibility.Visible : Visibility.Collapsed;
        UserBox.ToolTip = rdp ? "Windows 帳號，網域帳號可填「網域\\帳號」" : null;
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
