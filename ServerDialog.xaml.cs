using System.Windows;

namespace VncPiViewer;

/// <summary>新增或編輯一台伺服器。按「刪除」時 Deleted = true。</summary>
public partial class ServerDialog : Window
{
    public ServerProfile Profile { get; }
    public bool Deleted { get; private set; }

    public ServerDialog(ServerProfile? existing)
    {
        InitializeComponent();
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

        // 主機或 Port 改了、或取消記住密碼，舊位址存的密碼就刪掉
        if (Profile.Host.Length > 0 && (Profile.Host != host || Profile.Port != port || RememberBox.IsChecked != true))
            CredentialStore.Delete(Profile.Host, Profile.Port);

        Profile.Name = NameBox.Text.Trim();
        Profile.Host = host;
        Profile.Port = port;
        Profile.User = UserBox.Text.Trim();
        Profile.PreferTight = EncodingBox.SelectedIndex == 0;
        Profile.RememberPassword = RememberBox.IsChecked == true;
        DialogResult = true;
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, $"要刪除「{Profile.DisplayName}」嗎？已儲存的密碼也會一併刪除。", "刪除伺服器",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        CredentialStore.Delete(Profile.Host, Profile.Port);
        Deleted = true;
        DialogResult = true;
    }

    void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }
}
