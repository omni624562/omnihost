using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace OmniHost;

/// <summary>新增或編輯一條 SSH tunnel（跳板）。按「刪除」時 Deleted = true。</summary>
public partial class TunnelDialog : Window
{
    public TunnelProfile Profile { get; }
    public bool Deleted { get; private set; }
    readonly int _usedBy;

    /// <param name="usedBy">有幾台伺服器經由這條 tunnel（刪除時提醒）。</param>
    public TunnelDialog(TunnelProfile? existing, int usedBy = 0)
    {
        InitializeComponent();
        _usedBy = usedBy;
        Profile = existing ?? new TunnelProfile();
        Title = existing == null ? L.T("新增 SSH tunnel") : L.T("編輯 SSH tunnel");
        NameBox.Text = Profile.Name;
        HostBox.Text = Profile.Host;
        PortBox.Text = Profile.Port.ToString();
        UserBox.Text = Profile.User;
        (Profile.UseKeyFile ? KeyRadio : PasswordRadio).IsChecked = true;
        KeyFileBox.Text = Profile.KeyFile;
        RememberBox.IsChecked = Profile.RememberPassword;
        DeleteButton.Visibility = existing == null ? Visibility.Collapsed : Visibility.Visible;
        Loaded += (_, _) => (existing == null ? HostBox : NameBox).Focus();
    }

    void Auth_Changed(object sender, RoutedEventArgs e)
    {
        if (KeyPanel == null) return; // InitializeComponent 期間
        bool key = KeyRadio.IsChecked == true;
        KeyPanel.Visibility = key ? Visibility.Visible : Visibility.Collapsed;
        RememberBox.Visibility = key ? Visibility.Collapsed : Visibility.Visible;
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = L.T("選擇 SSH 私鑰"),
            InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh"),
        };
        if (dlg.ShowDialog(this) == true) KeyFileBox.Text = dlg.FileName;
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        var (host, hostUser, hostPort) = ServerProfile.SplitHost(HostBox.Text);
        if (hostUser != null && UserBox.Text.Trim().Length == 0) UserBox.Text = hostUser;
        if (hostPort != null) PortBox.Text = hostPort;
        HostBox.Text = host;
        string user = UserBox.Text.Trim();
        bool useKey = KeyRadio.IsChecked == true;
        if (host.Length == 0) { ShowError(L.T("請輸入主機位址")); return; }
        if (!int.TryParse(PortBox.Text.Trim(), out int port) || port is < 1 or > 65535) { ShowError(L.T("Port 必須是 1～65535")); return; }
        if (user.Length == 0) { ShowError(L.T("請輸入帳號")); return; }
        if (useKey && !File.Exists(KeyFileBox.Text.Trim())) { ShowError(L.T("找不到金鑰檔")); return; }

        // 主機或 Port 改了、改用金鑰、或取消記住密碼，舊位址存的密碼就刪掉
        bool keepPassword = !useKey && RememberBox.IsChecked == true;
        if (Profile.Host.Length > 0 && (Profile.Host != host || Profile.Port != port || !keepPassword))
            CredentialStore.Delete(Profile.Host, Profile.Port);

        Profile.Name = NameBox.Text.Trim();
        Profile.Host = host;
        Profile.Port = port;
        Profile.User = user;
        Profile.UseKeyFile = useKey;
        Profile.KeyFile = useKey ? KeyFileBox.Text.Trim() : "";
        Profile.RememberPassword = keepPassword;
        DialogResult = true;
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        string extra = _usedBy > 0 ? L.F($"\n\n有 {_usedBy} 台伺服器經由這條 tunnel，刪除後會改為直接連線。") : "";
        if (ConfirmDialog.Ask(this, L.T("刪除 SSH tunnel"), L.F($"要刪除 SSH tunnel「{Profile.DisplayName}」嗎？已儲存的密碼也會一併刪除。{extra}"),
                              L.T("刪除")) != MessageBoxResult.Yes) return;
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
