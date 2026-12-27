using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace OmniHost;

/// <summary>SSH 指令片段。名稱與群組可以是空的；沒有名稱時顯示指令本身。</summary>
public sealed class Snippet
{
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    public string Command { get; set; } = "";

    /// <summary>照顯示的順序：群組依第一次出現的順序，未分組的在最後；同一群組裡照原本的順序。</summary>
    public static List<Snippet> InOrder(IEnumerable<Snippet> snippets) =>
        [.. snippets.GroupBy(s => s.Group).OrderBy(g => g.Key.Length == 0).SelectMany(g => g)];
}

/// <summary>指令片段存在設定資料夾的 snippets.json。1.11 以前是 snippets.txt（一行一個指令），還沒有新檔案時從那裡讀。</summary>
static class SnippetStore
{
    static readonly string FilePath = AppPaths.File("snippets.json"), OldPath = AppPaths.File("snippets.txt");
    static readonly JsonSerializerOptions Options = new() { WriteIndented = true, RespectNullableAnnotations = true };

    public static List<Snippet> Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<List<Snippet>>(File.ReadAllText(FilePath), Options) ?? [];
            return File.Exists(OldPath) ? [.. File.ReadAllLines(OldPath).Where(l => l.Trim().Length > 0).Select(l => new Snippet { Command = l })] : [];
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    public static void Save(IEnumerable<Snippet> snippets)
    {
        try { AppPaths.Write(FilePath, JsonSerializer.Serialize(Snippet.InOrder(snippets), Options)); }
        catch (IOException) { }
    }
}

static class SnippetMenu
{
    /// <summary>把指令片段加進選單：群組是子選單，未分組的直接列在下面；一個都沒有時顯示一行說明。</summary>
    public static void Fill(ItemsControl menu, Action<string> pick)
    {
        var snippets = Snippet.InOrder(SnippetStore.Load());
        foreach (var group in snippets.Where(s => s.Group.Length > 0).GroupBy(s => s.Group))
        {
            var sub = new MenuItem { Header = Line(group.Key) };
            AutomationProperties.SetName(sub, group.Key);
            foreach (var s in group) sub.Items.Add(Item(s, pick));
            menu.Items.Add(sub);
        }
        var loose = snippets.Where(s => s.Group.Length == 0).ToList();
        if (loose.Count > 0 && loose.Count < snippets.Count) menu.Items.Add(new Separator());
        foreach (var s in loose) menu.Items.Add(Item(s, pick));
        if (snippets.Count == 0) menu.Items.Add(new MenuItem { Header = L.T("還沒有指令片段"), IsEnabled = false });
    }

    static MenuItem Item(Snippet s, Action<string> pick)
    {
        var command = Line(s.Command);
        command.SetResourceReference(TextBlock.FontFamilyProperty, "CodeFont");
        object header = command;
        if (s.Name.Length > 0)
        {
            command.FontSize = 12;
            command.Opacity = 0.7;
            header = new StackPanel { Children = { Line(s.Name), command } };
        }
        var item = new MenuItem { Header = header, ToolTip = s.Command };
        AutomationProperties.SetName(item, s.Name.Length > 0 ? s.Name + "，" + s.Command : s.Command);
        item.Click += (_, _) => pick(s.Command);
        return item;
    }

    /// <summary>用 TextBlock，文字裡的底線才不會被當成快速鍵。</summary>
    static TextBlock Line(string text) => new() { Text = text, MaxWidth = 420, TextTrimming = TextTrimming.CharacterEllipsis };
}
