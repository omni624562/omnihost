using System.Windows;

namespace OmniHost;

/// <summary>匯出前選擇要不要加密，以及要不要包含已儲存的登入密碼（只有加密時可以）。</summary>
public partial class ExportDialog : Window
{
    const int MinLength = 8;

    /// <summary>檔案密碼；null = 不加密。</summary>
    public string? Password => EncryptBox.IsChecked == true ? PassBox.Password : null;
    public bool IncludePasswords => EncryptBox.IsChecked == true && PasswordsBox.IsChecked == true;

    public bool IncludeSettings => SettingsBox.IsChecked == true;

    public ExportDialog(int servers, int tunnels, int snippets, int sets)
    {
        InitializeComponent();
        Summary.Text = L.F($"匯出 {servers} 台伺服器、{tunnels} 台跳板主機的設定。") + (snippets + sets > 0 ? "\n" + L.F($"也包含 {snippets} 個指令片段、{sets} 個連線組合。") : "");
    }

    void Update(object sender, RoutedEventArgs e)
    {
        bool encrypt = EncryptBox.IsChecked == true;
        EncryptPanel.Visibility = encrypt ? Visibility.Visible : Visibility.Collapsed;
        PlainNote.Visibility = encrypt ? Visibility.Collapsed : Visibility.Visible;
        if (sender == EncryptBox && encrypt) PassBox.Focus();
        bool longEnough = PassBox.Password.Length >= MinLength, same = PassBox.Password == AgainBox.Password;
        Problem.Text = AgainBox.Password.Length == 0 ? "" : !longEnough ? L.T("密碼太短") : same ? "" : L.T("兩次輸入的密碼不一樣");
        Problem.Visibility = Problem.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ExportButton.IsEnabled = !encrypt || longEnough && same;
    }

    void Export_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
