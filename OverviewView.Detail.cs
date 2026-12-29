using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace OmniHost;

/// <summary>主機總覽：點磁碟或失敗的服務，在那一台下面展開原因。只查詢，不更改主機。</summary>
public partial class OverviewView
{
    /// <summary>展開中的一塊，一台最多一塊。Key 是哪個磁碟或服務。</summary>
    sealed class Detail(string key)
    {
        public readonly string Key = key;
        public readonly CancellationTokenSource Cts = new();
        public Run? Arrow;
        public required Border Panel;
    }

    readonly Dictionary<ServerProfile, Detail> _details = [];
    const string Down = "\uE70D", Up = "\uE70E";

    /// <summary>
    /// 一個磁碟裡最大的 60 個資料夾（往下三層，不跨到別的磁碟）。第一行是 du 的結束代碼（137 = 時間到，只算了一部分）和讀不到的資料夾數。
    /// 掛載位置是主機回報的，放在單引號裡當參數，不會被當成指令。
    /// </summary>
    internal static string FoldersCommand(string mount) =>
        "sh -c 'o=$(LC_ALL=C timeout -s KILL 40 du -x -k -d 3 \"$1\" 2>&1); r=$?; echo \"omnihost-du $r $(echo \"$o\" | grep -c denied)\"; echo \"$o\" | grep \"^[0-9]\" | sort -rn | head -n 60' sh " + Quote(mount);

    /// <summary>服務的狀態和最近 20 行記錄。第一行是停下來時和現在各是開機後多久，相減就不必管時區。</summary>
    internal static string ServiceCommand(string name) =>
        "sh -c 'echo \"omnihost-since $(timeout -s KILL 5 systemctl show -p InactiveEnterTimestampMonotonic \"$1\" 2>/dev/null) $(cat /proc/uptime)\"; timeout -s KILL 20 systemctl status --no-pager --full --lines=20 \"$1\"' sh " + Quote(name + ".service");

    // omnihost-since InactiveEnterTimestampMonotonic=600000000 1200.55 4000.10
    [GeneratedRegex(@"^omnihost-since InactiveEnterTimestampMonotonic=([1-9]\d*) (\d+)\S* \S+\r?\n")] private static partial Regex SinceLine();
    [GeneratedRegex(@"^omnihost-since[^\n]*\n?")] private static partial Regex FirstLine();

    static string Quote(string text) => "'" + text.Replace("'", "'\\''") + "'";

    /// <summary>服務名稱是主機回報的：不是 systemd 允許的字就不能點。</summary>
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9:_.@\\-]*$")] private static partial Regex ServiceName();

    /// <summary>可以點的文字，點了展開或收起。</summary>
    Hyperlink Link(ServerProfile server, string key, string text, string tip, bool underline, Action<Button> open)
    {
        bool on = _details.TryGetValue(server, out var now) && now.Key == key;
        var arrow = new Run(on ? Up : Down) { FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 9 };
        if (on) now!.Arrow = arrow;
        var link = new Hyperlink { Inlines = { new Run(text + " "), arrow }, ToolTip = tip, TextDecorations = underline ? TextDecorations.Underline : null };
        link.SetBinding(TextElement.ForegroundProperty, new System.Windows.Data.Binding("Foreground") { RelativeSource = new(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(TextBlock), 1) });
        AutomationProperties.SetName(link, text);
        link.Click += (_, e) =>
        {
            e.Handled = true;
            var button = Rows.Children.OfType<Button>().First(b => b.Tag == server);
            bool same = _details.TryGetValue(server, out var old) && old.Key == key;
            Collapse(server);
            if (same) return;
            open(button);
            _details[server].Arrow = arrow;
            arrow.Text = Up;
        };
        return link;
    }

    /// <summary>儲存格的文字，不含箭頭（有連結時 Text 屬性不完整）。</summary>
    internal static string Shown(TextBlock t)
    {
        static string Of(InlineCollection inlines) => string.Concat(inlines.Select(i => i switch { Run r => r.Text, Span s => Of(s.Inlines), _ => "" }));
        return Of(t.Inlines).Replace(" " + Down, "").Replace(" " + Up, "");
    }

    void Collapse(ServerProfile server)
    {
        if (!_details.Remove(server, out var d)) return;
        d.Cts.Cancel();
        if (d.Arrow != null) d.Arrow.Text = Down;
        Rows.Children.Remove(d.Panel);
    }

    void OpenFolders(Button button, ServerProfile server, string mount) =>
        _ = ExpandAsync(button, server, "disk:" + mount, L.F($"{mount} 最佔空間的資料夾"), FoldersCommand(mount), r => FoldersView(mount, r.Output), Trend(server, mount));

    /// <summary>最近 30 天的用量；還沒有記錄（讀不到大小）時是 null。</summary>
    UIElement? Trend(ServerProfile server, string mount)
    {
        var points = _watch.History.Of(server.Id, mount);
        if (points.Count == 0) return null;
        string forecast = DiskHistory.Forecast(points);
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 6), Inlines = { new Run(L.F($"{mount} 最近 30 天")) { FontWeight = FontWeights.SemiBold }, new Run("　") } };
        var note = new Run(forecast);
        note.SetResourceReference(TextElement.ForegroundProperty, DiskHistory.DaysLeft(points) is <= 30 ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush");
        text.Inlines.Add(note);
        var view = new StackPanel { Margin = new Thickness(0, 0, 0, 10), Children = { text } };
        if (points.Count > 1)
        {
            var chart = new DiskChart(points, DateOnly.FromDateTime(DateTime.Now));
            AutomationProperties.SetName(chart, L.F($"{mount} 從 {DiskHistory.Date(points[0].Day)} 的 {points[0].Percent:0}% 到現在的 {points[^1].Percent:0}%"));
            view.Children.Add(chart);
        }
        return view;
    }

    void OpenService(Button button, ServerProfile server, string name) =>
        _ = ExpandAsync(button, server, "service:" + name, L.F($"{name} 最近的記錄"), ServiceCommand(name), r => ServiceView(server, r.Output));

    /// <summary>服務的記錄；上面先列出它停下來之前，這台主機改過什麼。</summary>
    (UIElement, string) ServiceView(ServerProfile server, string output)
    {
        string log = FirstLine().Replace(output, "");
        var text = Mono(log.Length > 0 ? log : L.T("（沒有輸出）"));
        if (_watch.Changes.FactsOf(server.Id) == null || SinceLine().Match(output) is not { Success: true } m || !long.TryParse(m.Groups[1].Value, out long stopped) || !long.TryParse(m.Groups[2].Value, out long now)) return (text, log);
        var time = DateTime.UtcNow.AddSeconds(Math.Min(0, stopped / 1_000_000.0 - now));
        var changes = _watch.Changes.Before(server.Id, time).Select(c => (server, c)).ToList();
        var local = time.ToLocalTime();
        string title = L.F($"{local.ToString("MM/dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)} 失敗，之前 24 小時內的變化");
        var view = new StackPanel { Children = { new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) } } };
        string note = changes.Count > 0 ? L.T("時間接近，不一定就是原因。") : L.T("沒有查到變化。");
        if (changes.Count > 0) view.Children.Add(Timeline(changes, false));
        view.Children.Add(Note(note));
        text.Margin = new Thickness(0, 10, 0, 0);
        view.Children.Add(text);
        return (view, title + "\n" + (changes.Count > 0 ? TimelineText(changes, false) + "\n" : "") + note + "\n\n" + log);
    }

    async Task ExpandAsync(Button button, ServerProfile server, string key, string title, string? command, Func<MultiRun.Result, (UIElement View, string Text)> show, UIElement? above = null)
    {
        var body = new ContentControl { Content = Note(L.T("查詢中…")), Margin = new Thickness(0, 6, 0, 0), Focusable = false };
        var copy = new Button { Content = L.T("複製"), Padding = new Thickness(12, 3, 12, 3), FontSize = 12, Visibility = Visibility.Collapsed };
        DockPanel.SetDock(copy, Dock.Right);
        var head = new DockPanel { MinHeight = 26, Children = { copy, new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis } } };
        var content = new StackPanel { Children = { head, body } };
        if (above != null) content.Children.Insert(0, above);
        var panel = new Border { Child = content, Padding = new Thickness(13, 8, 9, 10), Margin = new Thickness(12, 0, 0, 8), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4) };
        panel.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        panel.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        AutomationProperties.SetName(panel, title);
        var detail = _details[server] = new Detail(key) { Panel = panel };
        Rows.Children.Insert(Rows.Children.IndexOf(button) + 1, panel);
        panel.BringIntoView();

        // 已經查過的（command 是 null）直接顯示，不用再登入一次
        var r = command == null ? new("", 0, "", 0) : await MultiRun.RunAsync(server, _tunnels.FirstOrDefault(t => t.Id == server.TunnelId), _manager, MultiRun.KnownHosts(_knownHosts), command, detail.Cts.Token);
        if (detail.Cts.IsCancellationRequested) return;
        if (r.ExitCode == null) { body.Content = Note(r.Problem); return; }
        var (view, text) = show(r);
        body.Content = view;
        copy.Visibility = Visibility.Visible;
        copy.Click += (_, _) => { try { Clipboard.SetText(title + "\n" + text); } catch (System.Runtime.InteropServices.ExternalException) { } };
        _ = panel.Dispatcher.InvokeAsync(panel.BringIntoView, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    (UIElement, string) FoldersView(string mount, string output)
    {
        var lines = output.Split('\n');
        var info = lines[0].Split(' ');
        var folders = Biggest(mount, lines.Skip(1));
        if (folders.Count == 0 || info is not ["omnihost-du", _, _]) return (Mono(L.T("讀不到資料夾的大小") + (output.Length > 0 ? "\n" + output : "")), output);
        var view = new StackPanel();
        foreach (var (path, kb) in folders)
        {
            var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            foreach (var width in new[] { new GridLength(1.3, GridUnitType.Star), new GridLength(76), new GridLength(1.6, GridUnitType.Star) }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            var name = new TextBlock { Text = path, ToolTip = path, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
            name.SetResourceReference(TextBlock.FontFamilyProperty, "CodeFont");
            var size = new TextBlock { Text = HostStatus.Size(kb), FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Right };
            var bar = new ProgressBar { Value = kb * 100.0 / folders[0].Kb, Height = 6, Margin = new Thickness(14, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(bar, path + " " + size.Text);
            Grid.SetColumn(size, 1);
            Grid.SetColumn(bar, 2);
            grid.Children.Add(name);
            grid.Children.Add(size);
            grid.Children.Add(bar);
            view.Children.Add(grid);
        }
        if (info[1] == "137") view.Children.Add(Note(L.T("40 秒內沒有算完，以上只是已經算好的部分。")));
        if (int.TryParse(info[2], out int denied) && denied > 0) view.Children.Add(Note(L.F($"有 {denied} 個資料夾沒有權限讀取，沒有算進去。")));
        return (view, string.Join("\n", folders.Select(f => HostStatus.Size(f.Kb) + "\t" + f.Path)));
    }

    /// <summary>
    /// 挑出要列的資料夾：從掛載位置往下，大小幾乎都在某幾個子資料夾裡時就改列子資料夾，所以同一份空間不會列兩次。
    /// </summary>
    internal static List<(string Path, long Kb)> Biggest(string mount, IEnumerable<string> lines)
    {
        var sizes = new Dictionary<string, long>();
        foreach (string line in lines)
            if (line.Split('\t', 2) is [var kb, ['/', ..] path] && long.TryParse(kb, out long n)) sizes[path] = n;
        static string Parent(string path) => path.LastIndexOf('/') is > 0 and var i ? path[..i] : "/";
        // 沒算完時上層沒有數字：用已經算好的子資料夾相加
        foreach (string path in sizes.Keys.ToList())
            for (string up = path; up != mount && up.Length > 1;)
                sizes.TryAdd(up = Parent(up), -1);
        var children = sizes.Keys.Where(p => p != mount).ToLookup(Parent);
        foreach (string path in sizes.Where(s => s.Value < 0).Select(s => s.Key).OrderByDescending(p => p.Length).ToList()) // 下層的路徑一定比較長
            sizes[path] = children[path].Sum(c => sizes[c]);
        long total = sizes.GetValueOrDefault(mount);
        List<(string, long)> Expand(string path)
        {
            var big = children[path].Where(c => sizes[c] >= total * 0.03 && sizes[c] > 0).ToList();
            return big.Count > 0 && big.Sum(c => sizes[c]) >= sizes[path] * 0.7 ? [.. big.SelectMany(Expand)] : [(path, sizes[path])];
        }
        return total <= 0 ? [] : [.. Expand(mount).OrderByDescending(f => f.Item2).Take(8)];
    }

    static TextBlock Note(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        Color(t, "TextFillColorSecondaryBrush");
        return t;
    }

    /// <summary>可以選取的等寬文字，太長時自己捲動。</summary>
    static TextBox Mono(string text)
    {
        var box = new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, MaxHeight = 240, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        box.SetResourceReference(FontFamilyProperty, "CodeFont");
        return box;
    }
}
