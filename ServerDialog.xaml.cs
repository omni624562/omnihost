using System.Windows;

namespace OmniHost;

/// <summary>新增或編輯一台伺服器。按「刪除」時 Deleted = true。</summary>
public partial class ServerDialog : Window
{
    public ServerProfile Profile { get; }
    public bool Deleted { get; private set; }
    /// <summary>按的是「儲存並連線」：關掉視窗後接著連線。</summary>
    public bool ConnectAfter { get; private set; }

    public sealed record TunnelChoice(Guid? Id, string Label); // 需為 public，WPF 繫結才讀得到 Label
    public sealed record ColorChoice(string Key, string Name, System.Windows.Media.Brush Brush, double Stroke);

    public ServerDialog(ServerProfile? existing, IEnumerable<TunnelProfile> tunnels, IEnumerable<string> groups)
    {
        InitializeComponent();
        // 不超出螢幕：太高時表單會出現捲軸，按鈕列留在底部；開在主視窗中央時也不讓標題列跑到螢幕外
        MaxHeight = SystemParameters.WorkArea.Height;
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            if (Top + ActualHeight > area.Bottom) Top = area.Bottom - ActualHeight;
            if (Top < area.Top) Top = area.Top;
        };
        var choices = new List<TunnelChoice> { new(null, L.T("不使用（直接連線）")) };
        choices.AddRange(tunnels.Select(t => new TunnelChoice(t.Id, L.F($"{t.DisplayName}（{t.Address}）"))));
        TunnelBox.ItemsSource = choices;
        TunnelBox.SelectedItem = choices.FirstOrDefault(c => c.Id == existing?.TunnelId) ?? choices[0];
        Profile = existing ?? new ServerProfile();
        Title = existing == null ? L.T("新增伺服器") : L.T("編輯伺服器");
        NameBox.Text = Profile.Name;
        NoteBox.Text = Profile.Note;
        HostBox.Text = Profile.Host;
        PortBox.Text = Profile.Port.ToString();
        UserBox.Text = Profile.User;
        EncodingBox.SelectedIndex = Profile.PreferTight ? 0 : 1;
        ViewOnlyBox.IsChecked = Profile.ViewOnly;
        RdpClipboardBox.IsChecked = Profile.RdpClipboard;
        RdpFollowBox.IsChecked = Profile.RdpFollowSize;
        RdpAudioBox.IsChecked = Profile.RdpAudio;
        RdpDrivesBox.IsChecked = Profile.RdpDrives;
        SshKeyBox.Text = Profile.SshKeyFile;
        (Profile.SshKeyFile.Length > 0 ? SshKeyRadio : SshPasswordRadio).IsChecked = true;
        KindBox.SelectedIndex = (int)Profile.Kind;
        ApplyKind();
        RememberBox.IsChecked = Profile.RememberPassword;
        VmBox.Text = Profile.VmName;
        MacBox.Text = Profile.MacAddress;
        VmBox.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent,
            new System.Windows.Controls.TextChangedEventHandler((_, _) => ApplyAdvanced()));
        ApplyAdvanced();
        GroupBox.ItemsSource = groups.ToList();
        GroupBox.Text = Profile.Group;
        var colors = ServerProfile.ColorTags
            .Select(c => new ColorChoice(c.Key, c.Name, new System.Windows.Media.SolidColorBrush(c.Color), c.Key.Length == 0 ? 1 : 0)).ToList();
        ColorBox.ItemsSource = colors;
        ColorBox.SelectedItem = colors.FirstOrDefault(c => c.Key == Profile.ColorTag) ?? colors[0];
        ForwardBox.Text = Profile.Forwards;
        StartupBox.Text = Profile.StartupCommand;
        KeepSessionBox.IsChecked = Profile.KeepSession;
        AutoLogBox.IsChecked = Profile.AutoLog;
        ThemeBox.ItemsSource = ServerProfile.TerminalThemes.Select(t => t.Name).ToList();
        ThemeBox.SelectedIndex = Math.Max(0, Array.FindIndex(ServerProfile.TerminalThemes, t => t.Key == Profile.TerminalTheme));
        ShowFonts([]);
        Loaded += async (_, _) => ShowFonts(await ServerProfile.MonospaceFonts);
        Loaded += async (_, _) => // 列出這台電腦的 Hyper-V 虛擬機（查不到就維持可直接打字）
        {
            var vms = await MainWindow.GetVmStatesAsync([]);
            string typed = VmBox.Text;
            VmBox.ItemsSource = vms.Keys.Order(StringComparer.OrdinalIgnoreCase).ToList();
            VmBox.Text = typed; // 設定清單會清掉已輸入的文字
        };
        DeleteButton.Visibility = existing == null ? Visibility.Collapsed : Visibility.Visible;
        Loaded += (_, _) => (existing == null ? HostBox : NameBox).Focus();
    }

    /// <summary>終端機字型的選項：第一個是預設，其餘是等寬字型。目前選的不在清單裡（還沒查完、這台電腦沒安裝）也列出來，存檔才不會弄丟。</summary>
    void ShowFonts(List<string> installed)
    {
        string selected = FontBox.ItemsSource == null ? Profile.TerminalFont : SelectedFont;
        var fonts = installed.Where(f => f != "Cascadia Mono").ToList();
        if (selected.Length > 0 && !fonts.Contains(selected)) fonts.Insert(0, selected);
        FontBox.ItemsSource = fonts.Prepend(L.T("Cascadia Mono（預設）")).ToList();
        FontBox.SelectedIndex = selected.Length > 0 ? fonts.IndexOf(selected) + 1 : 0;
    }
    string SelectedFont => FontBox.SelectedIndex > 0 ? (string)FontBox.SelectedItem : "";

    void Save_Click(object sender, RoutedEventArgs e)
    {
        // 習慣寫成「帳號@主機」或「主機:Port」的，拆到各自的欄位
        var (host, hostUser, hostPort) = ServerProfile.SplitHost(HostBox.Text);
        if (hostUser != null && UserBox.Text.Trim().Length == 0) UserBox.Text = hostUser;
        if (hostPort != null) PortBox.Text = hostPort;
        HostBox.Text = host;
        if (host.Length == 0) { ShowError(L.T("請輸入主機位址"), Basic, HostBox); return; }
        if (!int.TryParse(PortBox.Text.Trim(), out int port) || port is < 1 or > 65535) { ShowError(L.T("Port 必須是 1～65535"), Basic, PortBox); return; }
        bool useKey = SelectedKind == ServerKind.Ssh && SshKeyRadio.IsChecked == true;
        if (useKey && !System.IO.File.Exists(SshKeyBox.Text.Trim())) { ShowError(L.T("找不到金鑰檔"), Basic, SshKeyBox); return; }
        if (UserBox.Text.Trim().Length == 0) { ShowError(L.T("請輸入帳號"), Basic, UserBox); return; }
        string forwards = SelectedKind == ServerKind.Ssh ? ForwardBox.Text.Trim() : "";
        string mac = MacBox.Text.Trim();
        if (mac.Length > 0 && WakeOnLan.ParseMac(mac) is null) { ShowError(L.T("網路卡位址格式：AA-BB-CC-DD-EE-FF"), Network, MacBox); return; }
        if (ServerProfile.ParseForwards(forwards) is null) { ShowError(L.T("Port 轉送格式：本機 8080:localhost:80、遠端 R9000:localhost:3000、SOCKS 代理 D1080，多組用逗號分開"), Network, ForwardBox); return; }

        // 主機、Port、經由的 tunnel 改了，或取消記住密碼，舊位址存的密碼就刪掉
        var tunnelId = (TunnelBox.SelectedItem as TunnelChoice)?.Id;
        if (Profile.Host.Length > 0 && (Profile.Host != host || Profile.Port != port || Profile.TunnelId != tunnelId ||
                                        RememberBox.IsChecked != true))
            CredentialStore.Delete(Profile.KeyHost, Profile.Port);

        Profile.Name = NameBox.Text.Trim();
        Profile.Note = NoteBox.Text.Trim();
        Profile.Host = host;
        Profile.Port = port;
        Profile.User = UserBox.Text.Trim();
        Profile.Kind = SelectedKind;
        Profile.PreferTight = EncodingBox.SelectedIndex == 0;
        Profile.ViewOnly = SelectedKind == ServerKind.Vnc && ViewOnlyBox.IsChecked == true;
        Profile.RdpClipboard = RdpClipboardBox.IsChecked == true;
        Profile.RdpFollowSize = RdpFollowBox.IsChecked == true;
        Profile.RdpAudio = RdpAudioBox.IsChecked == true;
        Profile.RdpDrives = RdpDrivesBox.IsChecked == true;
        Profile.SshKeyFile = useKey ? SshKeyBox.Text.Trim() : "";
        Profile.RememberPassword = RememberBox.IsChecked == true;
        Profile.TunnelId = tunnelId;
        Profile.VmName = VmBox.Text.Trim();
        Profile.Group = GroupBox.Text.Trim();
        Profile.ColorTag = (ColorBox.SelectedItem as ColorChoice)?.Key ?? "";
        Profile.MacAddress = mac.Length > 0 ? WakeOnLan.Format(WakeOnLan.ParseMac(mac)!) : "";
        Profile.Forwards = forwards;
        Profile.StartupCommand = SelectedKind == ServerKind.Ssh ? StartupBox.Text.Trim() : "";
        Profile.KeepSession = SelectedKind == ServerKind.Ssh && KeepSessionBox.IsChecked == true;
        Profile.AutoLog = SelectedKind == ServerKind.Ssh && AutoLogBox.IsChecked == true;
        Profile.TerminalTheme = ServerProfile.TerminalThemes[Math.Max(0, ThemeBox.SelectedIndex)].Key;
        Profile.TerminalFont = SelectedFont;
        DialogResult = true;
    }

    ServerKind SelectedKind => KindBox.SelectedIndex switch { 1 => ServerKind.Rdp, 2 => ServerKind.Ssh, _ => ServerKind.Vnc };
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
        bool rdp = _shownKind == ServerKind.Rdp, ssh = _shownKind == ServerKind.Ssh, vnc = !rdp && !ssh;
        EncodingLabel.Visibility = EncodingBox.Visibility = ViewOnlyBox.Visibility = vnc ? Visibility.Visible : Visibility.Collapsed;
        RdpOptions.Visibility = rdp ? Visibility.Visible : Visibility.Collapsed;
        KindHeader.Text = KindNav.Text = ssh ? L.T("終端機") : L.T("畫面");
        KindIcon.Text = ssh ? "\uE756" : "\uE7F4";
        System.Windows.Automation.AutomationProperties.SetName(KindItem, KindNav.Text);
        SshLabel.Visibility = SshOptions.Visibility = ssh ? Visibility.Visible : Visibility.Collapsed;
        ForwardLabel.Visibility = ForwardBox.Visibility = ssh ? Visibility.Visible : Visibility.Collapsed;
        StartupLabel.Visibility = StartupBox.Visibility = ssh ? Visibility.Visible : Visibility.Collapsed;
        FontLabel.Visibility = FontBox.Visibility = ThemeLabel.Visibility = ThemeBox.Visibility = AutoLogBox.Visibility = KeepSessionBox.Visibility = ssh ? Visibility.Visible : Visibility.Collapsed;
        UserBox.ToolTip = rdp ? L.T("Windows 帳號，網域帳號可填「網域\\帳號」") : null;
        ApplySshAuth();
    }

    const int Basic = 0, Network = 2; // 分區在左邊清單的順序

    /// <summary>左邊選了哪一區，右邊就只顯示那一區。</summary>
    void Sections_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (OrganizePage == null) return; // InitializeComponent 期間
        FrameworkElement[] pages = [BasicPage, KindPage, NetworkPage, OrganizePage];
        for (int i = 0; i < pages.Length; i++) pages[i].Visibility = i == Sections.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        PageScroll.ScrollToTop();
    }

    void TunnelBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => ApplyAdvanced();

    /// <summary>選了 tunnel 才顯示說明；虛擬機或經由 tunnel 用不到 Wake-on-LAN，隱藏網路卡位址。</summary>
    void ApplyAdvanced()
    {
        if (TunnelHint == null || MacBox == null || VmBox == null) return; // InitializeComponent 期間
        bool tunnel = (TunnelBox.SelectedItem as TunnelChoice)?.Id != null;
        TunnelHint.Visibility = tunnel ? Visibility.Visible : Visibility.Collapsed;
        MacLabel.Visibility = MacBox.Visibility = tunnel || VmBox.Text.Trim().Length > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void SshAuth_Changed(object sender, RoutedEventArgs e) => ApplySshAuth();

    /// <summary>SSH 用金鑰檔時顯示金鑰路徑，並隱藏「記住密碼」。</summary>
    void ApplySshAuth()
    {
        if (SshKeyPanel == null || RememberBox == null) return; // InitializeComponent 期間
        bool key = _shownKind == ServerKind.Ssh && SshKeyRadio.IsChecked == true;
        SshKeyPanel.Visibility = key ? Visibility.Visible : Visibility.Collapsed;
        RememberBox.Visibility = key ? Visibility.Collapsed : Visibility.Visible;
    }

    void BrowseKey_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.T("選擇 SSH 私鑰"),
            InitialDirectory = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh"),
        };
        if (dlg.ShowDialog(this) == true) SshKeyBox.Text = dlg.FileName;
    }

    void SaveConnect_Click(object sender, RoutedEventArgs e)
    {
        Save_Click(sender, e);
        ConnectAfter = DialogResult == true;
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (ConfirmDialog.Ask(this, L.T("刪除伺服器"), L.F($"要刪除「{Profile.DisplayName}」嗎？已儲存的密碼也會一併刪除。"),
                              L.T("刪除")) != MessageBoxResult.Yes) return;
        CredentialStore.Delete(Profile.KeyHost, Profile.Port);
        Deleted = true;
        DialogResult = true;
    }

    /// <summary>顯示錯誤，並切到有問題的那一區、把游標放進欄位。</summary>
    void ShowError(string text, int section, System.Windows.Controls.Control field)
    {
        Sections.SelectedIndex = section;
        Dispatcher.BeginInvoke(field.Focus, System.Windows.Threading.DispatcherPriority.Input); // 等那一區顯示出來
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }
}
