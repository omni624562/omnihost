using System.Windows;

namespace RemoteHub;

/// <summary>輸入一個名稱（例如新資料夾），不可空白或含路徑分隔符號。</summary>
public partial class NameDialog : Window
{
    public string Value => NameBox.Text.Trim();

    public NameDialog(string title, string prompt, string initial = "")
    {
        InitializeComponent();
        Title = title;
        Prompt.Text = prompt;
        NameBox.Text = initial;
        // 重新命名時先選取主檔名（不含副檔名），方便直接輸入
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            int dot = initial.LastIndexOf('.');
            NameBox.Select(0, dot > 0 ? dot : initial.Length);
        };
    }

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (Value.Length == 0 || Value.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
        {
            ErrorText.Text = L.T("名稱不可空白，也不能包含 / \\ : * ? \" < > |");
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        DialogResult = true;
    }
}
