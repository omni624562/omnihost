using System.Windows;

namespace VncPiViewer;

/// <summary>連線前詢問密碼（伺服器或 SSH tunnel 沒有記住密碼時，或金鑰檔需要密語時）。</summary>
public partial class PasswordDialog : Window
{
    public string Password => PassBox.Password;
    public bool Remember => RememberBox.IsChecked == true;

    public PasswordDialog(string prompt, bool remember, bool showRemember = true)
    {
        InitializeComponent();
        Prompt.Text = prompt;
        RememberBox.IsChecked = remember;
        RememberBox.Visibility = showRemember ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => PassBox.Focus();
    }

    void Connect_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
