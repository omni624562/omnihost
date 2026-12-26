using System.IO;
using System.Windows;

namespace OmniHost;

/// <summary>編輯 SSH 指令片段：一行一個指令。SFTP 的常用路徑也用同一個視窗。</summary>
public partial class SnippetsDialog : Window
{
    readonly bool _snippets = true;

    public SnippetsDialog() : this(SnippetStore.Load()) { }

    /// <summary>編輯別的清單：按「儲存」後由呼叫的人從 Lines 取出來存。</summary>
    internal SnippetsDialog(string title, string hint, List<string> lines) : this(lines)
    {
        _snippets = false;
        (Title, Hint.Text) = (title, hint);
        System.Windows.Automation.AutomationProperties.SetName(Box, title);
    }

    SnippetsDialog(List<string> lines)
    {
        InitializeComponent();
        Box.Text = string.Join(Environment.NewLine, lines);
        Loaded += (_, _) => { Box.Focus(); Box.CaretIndex = Box.Text.Length; };
    }

    internal List<string> Lines => Box.Text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).ToList();

    void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_snippets) SnippetStore.Save(Lines);
        DialogResult = true;
    }
}

/// <summary>SSH 指令片段存在設定資料夾的 snippets.txt，一行一個。</summary>
static class SnippetStore
{
    static readonly string FilePath = AppPaths.File("snippets.txt");

    public static List<string> Load()
    {
        try { return File.Exists(FilePath) ? File.ReadAllLines(FilePath).Where(l => l.Trim().Length > 0).ToList() : []; }
        catch (IOException) { return []; }
    }

    public static void Save(List<string> lines)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllLines(FilePath, lines);
        }
        catch (IOException) { }
    }
}
