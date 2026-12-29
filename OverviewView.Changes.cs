using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace OmniHost;

/// <summary>主機總覽：和上次查詢相比，哪裡變了。一台的在那一台下面展開；「最近變化」把全部主機排在同一條時間軸上。</summary>
public partial class OverviewView
{
    string _timeline = ""; // 時間軸目前列的內容：沒變就不重畫，展開的版本清單才不會收起來

    /// <summary>「最近 7 天有 3 項變化」；要確認的直接寫出來。</summary>
    TextBlock? ChangeNote(Row row)
    {
        var recent = _watch.Changes.Of(row.Server.Id).Where(c => c.At >= DateTime.UtcNow.AddDays(-HostChanges.Recent)).ToList();
        if (recent.Count == 0) return null;
        var note = new TextBlock { FontSize = 12, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
        string text = L.F($"{recent.Count} 項變化（最近 {HostChanges.Recent} 天）");
        note.Inlines.Add(Link(row.Server, "changes", text, L.T("按一下看哪裡變了"), true, b => _ = ExpandAsync(b, row.Server, "changes", L.T("最近的變化"), null, _ =>
        {
            var all = _watch.Changes.Of(row.Server.Id).Select(c => (row.Server, c)).ToList();
            return (Timeline(all, false), TimelineText(all, false));
        })));
        foreach (var c in recent.Where(c => c.Check).Take(2))
        {
            var run = new Run(" · " + ChangeText(c));
            run.SetResourceReference(TextElement.ForegroundProperty, "SystemFillColorCautionBrush");
            note.Inlines.Add(run);
        }
        Color(note, "TextFillColorSecondaryBrush");
        return note;
    }

    /// <summary>全部主機的變化，新的在前。</summary>
    void ShowTimeline(List<Row> visible)
    {
        var all = visible.SelectMany(r => _watch.Changes.Of(r.Server.Id).Select(c => (r.Server, c))).OrderByDescending(c => c.c.At).Take(300).ToList();
        var odd = HostChanges.Different(visible.Select(v => (v.Server, _watch.Changes.FactsOf(v.Server.Id)!)).Where(h => h.Item2 != null));
        string now = DateTime.Now.Date + string.Join("|", odd) + string.Join("|", all.Select(c => c.Server.Id + " " + c.c.At.Ticks + c.c.Kind));
        if (Rows.Children.Count == 1 && _timeline == now) return;
        _timeline = now;
        Rows.Children.Clear();
        var view = all.Count > 0 ? Timeline(all, true) : new StackPanel { Children = { new TextBlock { Text = L.T("還沒有變化"), FontWeight = FontWeights.SemiBold } } };
        view.Children.Add(Note(L.T("每次查詢會和上次比對：重新開機、套件、核心、能登入的帳號、管理員、其他電腦連得到的 port 和容器。從第一次查詢開始記錄，只存在這台電腦，保留 90 天。")));
        if (odd.Count > 0) view.Children.Insert(0, Section(L.T("和同一組的其他主機不一樣"),
            [.. odd.OrderByDescending(o => o.Kind == "admin+").ThenBy(o => o.Server.DisplayName, StringComparer.CurrentCultureIgnoreCase).Select(o => (o.Server.DisplayName, OddText(o), o.Kind == "admin+"))]));
        var together = HostChanges.Together(all.Where(c => c.c.At >= DateTime.UtcNow.AddDays(-HostChanges.Recent)));
        if (together.Count > 0) view.Children.Insert(0, Section(L.T("幾乎同時發生，可能是同一個原因"), [.. together.Select(s => (When(s), SharedText(s), s.Change.Check))]));
        view.Margin = new Thickness(13, 0, 13, 8);
        Rows.Children.Add(view);
        (Rows.Parent as ScrollViewer)?.ScrollToTop();
    }

    /// <summary>時間軸上面的一段，先列 6 項。</summary>
    static StackPanel Section(string title, List<(string Name, string Text, bool Check)> list)
    {
        const int shown = 6;
        string last = "";
        var view = new StackPanel { Margin = new Thickness(0, 0, 0, 16), Children = { new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 3) } } };
        Grid Line((string Name, string Text, bool Check) o)
        {
            var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            foreach (var width in Columns(true)) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            grid.ColumnDefinitions[1].MaxWidth = 220;
            var name = new TextBlock { Text = o.Name == last ? "" : o.Name, ToolTip = o.Name, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 12, 0) };
            var text = new TextBlock { Text = o.Text, FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
            if (o.Check) Color(text, "SystemFillColorCautionBrush");
            last = o.Name;
            Grid.SetColumnSpan(name, 2); // 和下面的時間加名稱一樣寬
            Grid.SetColumn(text, 2);
            grid.Children.Add(name);
            grid.Children.Add(text);
            return grid;
        }
        foreach (var o in list.Take(shown)) view.Children.Add(Line(o));
        if (list.Count > shown)
        {
            TextBlock? more = null;
            more = new TextBlock(PanelLink(L.F($"再列出其他 {list.Count - shown} 個"), () =>
            {
                view.Children.Remove(more);
                foreach (var o in list.Skip(shown)) view.Children.Add(Line(o));
            })) { FontSize = 12.5, Margin = new Thickness(0, 4, 0, 2), HorizontalAlignment = HorizontalAlignment.Left };
            view.Children.Add(more);
        }
        return view;
    }

    /// <summary>「12/29 02:10–02:14」</summary>
    static string When(HostChanges.Shared s)
    {
        DateTime from = s.From.ToLocalTime(), to = s.Change.At.ToLocalTime();
        string Text(DateTime t, string format) => t.ToString(format, CultureInfo.InvariantCulture);
        string start = Text(from, "MM/dd HH:mm"), end = Text(to, from.Date == to.Date ? "HH:mm" : "MM/dd HH:mm");
        return start.EndsWith(end, StringComparison.Ordinal) ? start : start + "–" + end;
    }

    internal static string SharedText(HostChanges.Shared s) => L.F($"{s.Servers.Count} 台都有：{L.F($"{ChangeText(s.Change)}（{string.Join(L.T("、"), s.Servers.Select(x => x.DisplayName))}）")}");

    internal static string OddText(HostChanges.Odd o)
    {
        string names = string.Join(L.T("、"), o.Value.Split('\t'));
        return o.Kind switch
        {
            "os" => L.F($"作業系統是 {o.Value}，同組有 {o.Count} 台是 {o.Common}"),
            "kernel" => L.F($"核心是 {o.Value}，同組有 {o.Count} 台是 {o.Common}"),
            "admin+" => L.F($"管理員 {names} 只有這台有，同組其他 {o.Count} 台都沒有"),
            "admin-" => L.F($"沒有管理員 {names}，同組有 {o.Count} 台有"),
            "user-" => L.F($"沒有登入帳號 {names}，同組有 {o.Count} 台有"),
            _ => L.F($"沒有開放 port {names}，同組有 {o.Count} 台有"),
        };
    }

    static string Day(DateTime day) => (day == DateTime.Today ? L.T("今天") + " " : day == DateTime.Today.AddDays(-1) ? L.T("昨天") + " " : "") + day.ToString("MM/dd", CultureInfo.InvariantCulture);

    /// <summary>時間、名稱、內容。</summary>
    static GridLength[] Columns(bool names) => [new(52), names ? new(1, GridUnitType.Star) : new(0), new(3.4, GridUnitType.Star)];

    static StackPanel Timeline(List<(ServerProfile Server, HostChange Change)> all, bool names)
    {
        var view = new StackPanel();
        foreach (var day in all.GroupBy(c => c.Change.At.ToLocalTime().Date))
        {
            view.Children.Add(new TextBlock { Text = Day(day.Key), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, view.Children.Count == 0 ? 0 : 12, 0, 3) });
            ServerProfile? last = null; // 同一台連續好幾項時，名稱只寫一次
            foreach (var (server, change) in day)
            {
                var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                foreach (var width in Columns(names)) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
                grid.ColumnDefinitions[1].MaxWidth = 220; // 視窗拉寬時，名稱和內容才不會離太遠
                var what = new StackPanel();
                var text = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Inlines = { new Run(ChangeText(change)) } };
                if (change.Check) Color(text, "SystemFillColorCautionBrush");
                if (change.Since is { } since)
                {
                    var hint = new Run("　" + SinceText(since, change.At));
                    hint.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorSecondaryBrush");
                    text.Inlines.Add(hint);
                }
                what.Children.Add(text);
                if (change.Kind is "pkg" or "pkg+" or "pkg-" or "rpm")
                {
                    text.Inlines.Add("　");
                    Hyperlink? link = null;
                    link = PanelLink(L.T("看版本"), () =>
                    {
                        text.Inlines.Remove(link);
                        what.Children.Add(PackagesView([.. change.Items.Select(i => i.Split('\t')).Where(f => f.Length == 3).Select(f => new Package(f[0], f[1], f[2], false))], "").Item1);
                    });
                    text.Inlines.Add(link);
                }
                TextBlock[] cells = [new() { Text = change.At.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture), FontSize = 12.5 }, new() { Text = names && server != last ? server.DisplayName : "", ToolTip = server.Address, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 12, 0) }];
                last = server;
                Color(cells[0], "TextFillColorSecondaryBrush");
                Grid.SetColumn(cells[1], 1);
                Grid.SetColumn(what, 2);
                foreach (UIElement e in cells.Append<UIElement>(what)) grid.Children.Add(e);
                view.Children.Add(grid);
            }
        }
        return view;
    }

    static string TimelineText(List<(ServerProfile Server, HostChange Change)> all, bool names) => string.Join("\n", all.Select(c =>
        c.Change.At.ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture) + "\t" + (names ? c.Server.DisplayName + "\t" : "") + ChangeText(c.Change) + (c.Change.Since is { } since ? " " + SinceText(since, c.Change.At) : "")));

    /// <summary>不知道確切時間的，照實寫是在哪一次查詢之後。</summary>
    static string SinceText(DateTime since, DateTime found) =>
        L.F($"在 {since.ToLocalTime().ToString(since.ToLocalTime().Date == found.ToLocalTime().Date ? "HH:mm" : "MM/dd HH:mm", CultureInfo.InvariantCulture)} 之後發生");

    internal static string ChangeText(HostChange c)
    {
        const int most = 6;
        string names = string.Join(L.T("、"), c.Items.Take(most).Select(i => i.Split('\t')[0]));
        if (c.Items.Count > most) names = L.F($"{names} 等 {c.Items.Count} 個");
        string[] first = c.Items.Count > 0 ? c.Items[0].Split('\t') : [];
        string Swap() => first.Length > 1 ? first[^2] + " → " + first[^1] : "";
        return c.Kind switch
        {
            "boot" => L.T("重新開機"),
            "kernel" => L.T("核心：") + Swap(),
            "os" => L.T("作業系統：") + Swap(),
            "port+" => L.F($"新開放的 port：{names}"),
            "port-" => L.F($"不再開放的 port：{names}"),
            "user+" => L.F($"新的登入帳號：{names}"),
            "user-" => L.F($"移除的登入帳號：{names}"),
            "admin+" => L.F($"新的管理員：{names}"),
            "admin-" => L.F($"不再是管理員：{names}"),
            "box+" => L.F($"新的容器：{names}"),
            "box-" => L.F($"移除的容器：{names}"),
            "box" => L.T("容器換了映像檔：") + string.Join(L.T("、"), c.Items.Take(most).Select(i => i.Split('\t')).Select(f => f.Length == 3 ? L.F($"{f[0]}（{f[1] + " → " + f[2]}）") : f[0])),
            "pkg" => L.F($"更新套件：{names}"),
            "pkg+" => L.F($"安裝套件：{names}"),
            "pkg-" => L.F($"移除套件：{names}"),
            _ => L.F($"安裝或更新套件：{names}"),
        };
    }
}
