using System.Windows;

namespace OmniHost;

/// <summary>新增或編輯一個共用登入帳號；按「儲存」就存檔。</summary>
public partial class AccountDialog : Window
{
    public SharedAccount Account { get; }

    public AccountDialog(SharedAccount account)
    {
        InitializeComponent();
        Account = account;
        bool existing = AccountStore.All.Contains(account);
        Title = existing ? L.T("編輯共用帳號") : L.T("新增共用帳號");
        (NameBox.Text, UserBox.Text) = (account.Name, account.User);
        PassHint.Text = existing && AccountStore.Password(account.Id) != null ? L.T("已經有密碼；留白就不變更") : L.T("留白的話，第一次連線時再輸入");
        Loaded += (_, _) => (existing ? PassBox : (UIElement)NameBox).Focus();
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        string user = UserBox.Text.Trim();
        if (user.Length == 0) { ShowError(L.T("請輸入帳號")); UserBox.Focus(); return; }
        (Account.Name, Account.User) = (NameBox.Text.Trim(), user);
        AccountStore.Save(Account);
        if (PassBox.Password.Length > 0 && !AccountStore.SavePassword(Account, PassBox.Password)) { ShowError(L.T("無法把密碼存進 Windows 認證管理員")); return; }
        DialogResult = true;
    }

    void ShowError(string text) => (ErrorText.Text, ErrorText.Visibility) = (text, Visibility.Visible);
}
