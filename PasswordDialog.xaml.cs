using System.Windows;

namespace VncPiViewer;

/// <summary>連線前詢問密碼（伺服器沒有記住密碼時）。</summary>
public partial class PasswordDialog : Window
{
    public string Password => PassBox.Password;
    public bool Remember => RememberBox.IsChecked == true;

    public PasswordDialog(ServerProfile profile)
    {
        InitializeComponent();
        Prompt.Text = $"連線到「{profile.DisplayName}」（{profile.Address}）";
        RememberBox.IsChecked = profile.RememberPassword;
        Loaded += (_, _) => PassBox.Focus();
    }

    void Connect_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
