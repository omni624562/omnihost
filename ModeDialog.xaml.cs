using System.Windows;
using System.Windows.Controls;

namespace OmniHost;

/// <summary>修改遠端檔案的權限：勾選或直接輸入數字（755），兩邊會同步。</summary>
public partial class ModeDialog : Window
{
    readonly CheckBox[] _boxes = new CheckBox[9]; // 擁有者讀寫執行、群組讀寫執行、其他人讀寫執行
    bool _syncing;

    public int Mode { get; private set; }

    public ModeDialog(string what, List<int> modes, bool folder)
    {
        InitializeComponent();
        What.Text = what;
        string[] who = [L.T("擁有者"), L.T("群組@@權限"), L.T("其他人")], can = [L.T("讀取"), L.T("寫入"), L.T("執行@@權限")];
        for (int i = 0; i < 9; i++)
        {
            int bit = 1 << (8 - i);
            if (i % 3 == 0) Place(new TextBlock { Text = who[i / 3], VerticalAlignment = VerticalAlignment.Center }, i / 3, 0);
            var box = _boxes[i] = new CheckBox { Content = can[i % 3], MinWidth = 0 };
            System.Windows.Automation.AutomationProperties.SetName(box, $"{who[i / 3]} {can[i % 3]}");
            box.Click += (_, _) => Show(box.IsChecked == true ? Mode | bit : Mode & ~bit);
            Place(box, i / 3, i % 3 + 1);
        }
        Hint.Text = string.Join("\n", new[]
        {
            modes.Distinct().Count() > 1 ? L.T("選取的項目目前權限不同，按「確定」會全部改成一樣。") : "",
            folder ? L.T("只改資料夾本身，裡面的檔案不變。") : "",
        }.Where(t => t.Length > 0));
        Hint.Visibility = Hint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Show(modes[0]);
    }

    void Place(UIElement e, int row, int column)
    {
        Grid.SetRow(e, row);
        Grid.SetColumn(e, column);
        Boxes.Children.Add(e);
    }

    void Show(int mode, bool number = true)
    {
        Mode = mode;
        _syncing = true;
        for (int i = 0; i < 9; i++) _boxes[i].IsChecked = (mode & 1 << (8 - i)) != 0;
        if (number) NumberBox.Text = Convert.ToString(mode, 8).PadLeft(3, '0');
        _syncing = false;
        SetValid(true);
    }

    void Number_Changed(object sender, TextChangedEventArgs e)
    {
        if (_syncing) return;
        string t = NumberBox.Text.Trim();
        if (t.Length is 3 or 4 && t.All(c => c is >= '0' and <= '7')) Show(Convert.ToInt32(t, 8), number: false);
        else SetValid(false);
    }

    void SetValid(bool valid)
    {
        OkButton.IsEnabled = valid;
        ErrorText.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
    }

    void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
