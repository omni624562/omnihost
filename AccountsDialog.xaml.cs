using System.Windows;
using System.Windows.Controls;

namespace OmniHost;

/// <summary>管理共用登入帳號：新增、編輯、刪除。</summary>
public partial class AccountsDialog : Window
{
    public sealed record Row(SharedAccount Account, string Title, string Detail) // 需為 public，WPF 繫結才讀得到
    {
        public override string ToString() => Title + "，" + Detail; // 螢幕朗讀
    }

    public AccountsDialog()
    {
        InitializeComponent();
        Refresh(null);
    }

    void Refresh(SharedAccount? select)
    {
        var rows = AccountStore.All.OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase).Select(a => new Row(a, a.Label,
            (AccountStore.UsedBy(a).Count is > 0 and var n ? L.F($"{n} 台使用") : L.T("還沒有主機使用")) + (AccountStore.Password(a.Id) == null ? " · " + L.T("還沒有密碼") : ""))).ToList();
        List.ItemsSource = rows;
        List.SelectedItem = rows.Find(r => r.Account == select);
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        List_SelectionChanged(this, null);
    }

    SharedAccount? Selected => (List.SelectedItem as Row)?.Account;

    void List_SelectionChanged(object sender, SelectionChangedEventArgs? e) => EditButton.IsEnabled = DeleteButton.IsEnabled = Selected != null;

    void List_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => Edit(Selected);
    void Edit_Click(object sender, RoutedEventArgs e) => Edit(Selected);

    void Add_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new AccountDialog(new SharedAccount()) { Owner = this };
        if (dlg.ShowDialog() == true) Refresh(dlg.Account);
    }

    void Edit(SharedAccount? account)
    {
        if (account != null && new AccountDialog(account) { Owner = this }.ShowDialog() == true) Refresh(account);
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } account) return;
        var used = AccountStore.UsedBy(account);
        string list = string.Join("\n", used.Take(12).Select(s => "・" + s.DisplayName)) + (used.Count > 12 ? L.F($"\n…等 {used.Count} 台") : "");
        if (ConfirmDialog.Ask(this, L.T("刪除共用帳號"), L.F($"要刪除「{account.Label}」和它的密碼嗎？") +
                              (used.Count > 0 ? "\n\n" + L.F($"這 {used.Count} 台正在使用，刪除後連線時會改成各自詢問密碼：\n\n{list}") : ""),
                              L.T("刪除")) != MessageBoxResult.Yes) return;
        AccountStore.Delete(account);
        Refresh(null);
    }
}
