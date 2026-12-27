using System.Windows;

namespace OmniHost;

/// <summary>編輯一行一個的清單（SFTP 的常用路徑）：按「儲存」後由呼叫的人從 Lines 取出來存。</summary>
public partial class LinesDialog : Window
{
    internal LinesDialog(string title, string hint, List<string> lines)
    {
        InitializeComponent();
        (Title, Hint.Text) = (title, hint);
        System.Windows.Automation.AutomationProperties.SetName(Box, title);
        Box.Text = string.Join(Environment.NewLine, lines);
        Loaded += (_, _) => { Box.Focus(); Box.CaretIndex = Box.Text.Length; };
    }

    internal List<string> Lines => Box.Text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).ToList();

    void Save_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
