using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace OmniHost;

/// <summary>選擇編輯遠端檔案用的程式：列出找得到的編輯程式，也可以自己指定執行檔。</summary>
public partial class EditorDialog : Window
{
    public string? Value => Choices.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string;

    public EditorDialog()
    {
        InitializeComponent();
        foreach (var (name, path) in EditorStore.Installed()) AddChoice(name, path);
        if (EditorStore.Load() is { } current) Select(current);
        else if (Choices.Children.Count > 0) ((RadioButton)Choices.Children[0]).IsChecked = true;
    }

    RadioButton AddChoice(string name, string path)
    {
        var r = new RadioButton { Content = name, Tag = path, ToolTip = path, GroupName = "Editor" };
        Choices.Children.Add(r);
        return r;
    }

    /// <summary>選取這個執行檔；不在清單上就加進去。</summary>
    void Select(string path) =>
        (Choices.Children.OfType<RadioButton>().FirstOrDefault(r => string.Equals((string)r.Tag, path, StringComparison.OrdinalIgnoreCase))
            ?? AddChoice(Path.GetFileNameWithoutExtension(path), path)).IsChecked = true;

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = L.T("選擇編輯程式"), Filter = L.T("程式") + " (*.exe)|*.exe" };
        if (dlg.ShowDialog(this) == true) Select(dlg.FileName);
    }

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (Value is not { } path) return;
        EditorStore.Save(path);
        DialogResult = true;
    }
}
