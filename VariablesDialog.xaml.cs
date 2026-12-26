using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace OmniHost;

/// <summary>指令片段裡有「{服務}」這種變數時，執行前先問要填什麼，並顯示填好後的完整指令。</summary>
public partial class VariablesDialog : Window
{
    static readonly Dictionary<string, string> Last = []; // 上次填的內容（只在這次執行期間）
    readonly string _command;
    readonly List<(string Name, TextBox Box)> _boxes = [];

    /// <summary>填好變數的指令。</summary>
    public string Result => Fill(_command, _boxes.ToDictionary(b => b.Name, b => b.Box.Text.Trim()));

    public VariablesDialog(string command)
    {
        InitializeComponent();
        _command = command;
        foreach (string name in Names(command))
        {
            var box = new TextBox { Text = Last.GetValueOrDefault(name, ""), Margin = new Thickness(0, 0, 0, 12) };
            System.Windows.Automation.AutomationProperties.SetName(box, name);
            box.TextChanged += (_, _) => Refresh();
            box.GotKeyboardFocus += (_, _) => box.SelectAll();
            Fields.Children.Add(new TextBlock { Text = name, Margin = new Thickness(0, 0, 0, 4) });
            Fields.Children.Add(box);
            _boxes.Add((name, box));
        }
        Refresh();
        Loaded += (_, _) => _boxes[0].Box.Focus();
    }

    void Refresh()
    {
        Preview.Text = Result;
        RunButton.IsEnabled = _boxes.All(b => b.Box.Text.Trim().Length > 0);
    }

    void Run_Click(object sender, RoutedEventArgs e)
    {
        foreach (var (name, box) in _boxes) Last[name] = box.Text.Trim();
        DialogResult = true;
    }

    /// <summary>
    /// 變數是大括號包住的一個名稱（文字、數字、底線、減號，不含空白）。shell 與其他工具也用大括號，這些不算變數：
    /// ${名稱}、{{.名稱}}、{a,b}、{1..5}、{}，以及 awk 的 {print}、{next}、{exit}、{getline}。
    /// </summary>
    [GeneratedRegex(@"(?<![${])\{(?!(?:print|next|exit|getline)\})([\p{L}_][\p{L}\p{N}_-]*)\}(?!\})")]
    private static partial Regex Variable();

    public static List<string> Names(string command) => Variable().Matches(command).Select(m => m.Groups[1].Value).Distinct().ToList();

    /// <summary>一次換完：填的內容裡就算有大括號，也不會再被當成變數。沒填的保留原樣。</summary>
    public static string Fill(string command, IReadOnlyDictionary<string, string> values) =>
        Variable().Replace(command, m => values.TryGetValue(m.Groups[1].Value, out var v) && v.Length > 0 ? v : m.Value);

    /// <summary>有變數就先問；沒有變數直接回傳原本的指令，取消回傳 null。</summary>
    public static string? Ask(Window owner, string command)
    {
        if (Names(command).Count == 0) return command;
        var d = new VariablesDialog(command) { Owner = owner };
        return d.ShowDialog() == true ? d.Result : null;
    }
}
