using System.IO;
using System.Windows;

namespace RemoteHub;

/// <summary>編輯 SSH 指令片段：一行一個指令。</summary>
public partial class SnippetsDialog : Window
{
    public SnippetsDialog()
    {
        InitializeComponent();
        Box.Text = string.Join(Environment.NewLine, SnippetStore.Load());
        Loaded += (_, _) => { Box.Focus(); Box.CaretIndex = Box.Text.Length; };
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        SnippetStore.Save(Box.Text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).ToList());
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
