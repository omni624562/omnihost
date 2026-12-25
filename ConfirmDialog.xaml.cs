using System.Windows;

namespace OmniHost;

/// <summary>
/// 確認視窗。按鈕直接寫出動作（例如「覆寫」「略過同名項目」「取消」），
/// 不用 Windows 的「是／否」：那些按鈕跟著 Windows 的語言，而且要對照說明才知道各代表什麼。
/// </summary>
public partial class ConfirmDialog : Window
{
    MessageBoxResult _result = MessageBoxResult.Cancel;

    /// <summary>視窗裡可以勾選的一項；關掉視窗後 On 是使用者最後的選擇。</summary>
    public sealed class Choice(string text, bool on = true)
    {
        public string Text { get; } = text;
        public bool On { get; set; } = on;
    }

    ConfirmDialog() => InitializeComponent();

    /// <summary>測試用：視窗上的全部文字。</summary>
    internal string FullText => string.Join("\n", new[] { Message.Text }
        .Concat(Choices.Children.OfType<System.Windows.Controls.CheckBox>().Select(c => (c.IsChecked == true ? "☑ " : "☐ ") + c.Content))
        .Concat([Mono.Text, After.Text]).Where(s => s.Length > 0));

    /// <summary>測試用：勾選或取消第幾項。</summary>
    internal void Check(int index, bool on) => Choices.Children.OfType<System.Windows.Controls.CheckBox>().ElementAt(index).IsChecked = on;

    /// <summary>測試用：按下某顆按鈕（沒有「否」按鈕時當成取消）。</summary>
    internal void Answer(MessageBoxResult r)
    {
        _result = r == MessageBoxResult.No && NoButton.Visibility != Visibility.Visible ? MessageBoxResult.Cancel : r;
        if (r == MessageBoxResult.Yes && !YesButton.IsEnabled) _result = MessageBoxResult.Cancel; // 按不下去的按鈕
        Close();
    }

    /// <summary>
    /// 顯示確認視窗，回傳 Yes（主要動作）、No（另一個動作，有給 no 才有）或 Cancel。
    /// 預設按 Enter 是取消；不會造成損失的詢問可以用 defaultYes。mono 是要逐字核對的內容（等寬字型），after 接在它後面。
    /// choices 是可以勾選的項目（結果寫回各項的 On）；勾選的少於 minChoices 個時主要按鈕不能按。
    /// </summary>
    public static MessageBoxResult Ask(Window? owner, string title, string text, string yes, string? no = null,
                                       string? cancel = null, string? mono = null, string? after = null, bool defaultYes = false,
                                       IList<Choice>? choices = null, int minChoices = 0)
    {
        var d = new ConfirmDialog { Title = title };
        if (owner is { IsLoaded: true }) { d.Owner = owner; d.ShowActivated = owner.IsActive; } // 主視窗在背景時不搶走前景
        else d.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        d.Message.Text = text;
        if (mono != null) { d.Mono.Text = mono; d.Mono.Visibility = Visibility.Visible; }
        if (after != null) { d.After.Text = after; d.After.Visibility = Visibility.Visible; }
        if (choices != null)
        {
            d.Choices.Visibility = Visibility.Visible;
            foreach (var choice in choices)
            {
                var box = new System.Windows.Controls.CheckBox { Content = choice.Text, IsChecked = choice.On, Margin = new Thickness(0, 2, 0, 2) };
                void Changed(object s, RoutedEventArgs e)
                {
                    choice.On = box.IsChecked == true;
                    d.YesButton.IsEnabled = choices.Count(c => c.On) >= minChoices;
                }
                box.Checked += Changed;
                box.Unchecked += Changed;
                d.Choices.Children.Add(box);
            }
            d.YesButton.IsEnabled = choices.Count(c => c.On) >= minChoices;
        }
        d.YesButton.Content = yes;
        d.CancelButton.Content = cancel ?? L.T("取消");
        if (no != null) { d.NoButton.Content = no; d.NoButton.Visibility = Visibility.Visible; }
        var first = defaultYes ? d.YesButton : d.CancelButton;
        first.IsDefault = true;
        d.Loaded += (_, _) => first.Focus();
        d.ShowDialog();
        return d._result;
    }

    void Yes_Click(object sender, RoutedEventArgs e) { _result = MessageBoxResult.Yes; Close(); }
    void No_Click(object sender, RoutedEventArgs e) { _result = MessageBoxResult.No; Close(); }
    void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}
