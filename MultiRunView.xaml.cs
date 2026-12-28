using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace OmniHost;

/// <summary>勾選幾台 SSH 主機，執行同一個指令，結果並排比較（放在分頁裡）；或把同一批檔案傳過去（放在 MultiRunDialog 裡）。</summary>
public partial class MultiRunView : UserControl
{
    sealed record HostRow(ServerProfile Server, CheckBox Box, Border Row, TextBlock Mark);
    sealed record Card(ServerProfile Server, Border Frame, TextBlock Status, TextBox Output, Button Zoom);

    readonly List<HostRow> _hosts = [];
    readonly List<(ServerProfile Server, string Status, string Output, int? Code)> _done = [];
    readonly IReadOnlyList<TunnelProfile> _tunnels;
    readonly TunnelManager _manager;
    readonly IEnumerable<ServerProfile> _servers;
    readonly string _knownHosts;
    Dictionary<string, string> _known = [];
    CancellationTokenSource? _cts;
    List<Card> _cards = [];
    Card? _zoomed; // 單獨放大的那一台
    readonly IReadOnlyList<string>? _files; // 要上傳的檔案；null = 執行指令
    static bool _side; // 結果並排（false = 上下），程式結束前記住
    static readonly List<string> _used = []; // 用過的指令，新的在後面；可能含密碼，只留在記憶體
    int _recall = -1;     // 正在看第幾個用過的指令（-1 = 自己打的）
    string _typed = "";   // 按 ↑ 之前打到一半的字

    /// <param name="group">只先勾選這個群組（null = 都不勾）。</param>
    /// <param name="files">改成上傳這些檔案；target 是先填好的遠端資料夾。</param>
    public MultiRunView(IEnumerable<ServerProfile> servers, IReadOnlyList<TunnelProfile> tunnels, TunnelManager manager, string knownHosts, string? group,
                          IReadOnlyList<string>? files = null, string target = "")
    {
        InitializeComponent();
        _files = files;
        if (files != null)
        {
            Prompt.Text = L.T("傳到");
            Prompt.ClearValue(TextBlock.FontFamilyProperty);
            SnippetsButton.Visibility = CompareButton.Visibility = ExportButton.Visibility = Visibility.Collapsed;
            AutomationProperties.SetName(CommandBox, L.T("遠端資料夾"));
            CommandBox.Text = target;
            FilesText.Text = L.T("要傳的項目：") + string.Join(L.T("、"), files.Select(System.IO.Path.GetFileName));
            FilesText.ToolTip = string.Join("\n", files);
            FilesText.Visibility = Visibility.Visible;
            Hint.Text = L.T("每台都要有這個資料夾。已經有同名的項目時會先問你，不會直接覆寫。");
        }
        (_servers, _tunnels, _manager, _knownHosts) = (servers, tunnels, manager, knownHosts);
        ListHosts(s => group != null && s.Group == group);
        Loaded += (_, _) => CommandBox.Focus();
    }

    /// <summary>對話框要在所在的視窗上面。</summary>
    Window Host => Window.GetWindow(this)!;

    public bool Running => _cts != null;
    public void Stop() => _cts?.Cancel();

    /// <summary>切到這個分頁：分頁開著的時候，伺服器清單或信任的主機可能改過，重新列出主機並保留勾選（執行中不動）。</summary>
    /// <param name="group">改成只勾這個群組。</param>
    public void Reopen(string? group = null)
    {
        if (!Running)
        {
            var on = Selected;
            ListHosts(s => group != null ? s.Group == group : on.Contains(s));
            foreach (var d in _done) Mark(d.Server, d.Code);
        }
        CommandBox.Focus();
    }

    void ListHosts(Func<ServerProfile, bool> on)
    {
        _known = MultiRun.KnownHosts(_knownHosts);
        _hosts.Clear();
        Hosts.Children.Clear();
        string? last = null;
        var ssh = _servers.Where(s => s.Kind == ServerKind.Ssh).ToList();
        foreach (var s in ssh.GroupBy(s => s.Group).OrderBy(g => g.Key.Length == 0).ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase).SelectMany(g => g))
        {
            if (s.Group != last && ssh.Any(x => x.Group.Length > 0))
                Hosts.Children.Add(new TextBlock { Text = s.Group.Length > 0 ? s.Group : L.T("未分組"), FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, 10, 0, 4) });
            last = s.Group;
            string blocked = MultiRun.Blocked(s, _known, _files != null);
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = s.DisplayName, TextTrimming = TextTrimming.CharacterEllipsis });
            if (blocked.Length > 0) text.Children.Add(new TextBlock { Text = blocked, FontSize = 12, TextWrapping = TextWrapping.Wrap });
            var box = new CheckBox { Content = text, IsEnabled = blocked.Length == 0, IsChecked = blocked.Length == 0 && on(s),
                                     HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, ToolTip = s.Address };
            AutomationProperties.SetName(box, s.DisplayName);
            box.Click += (_, _) => Refresh();
            // 右邊的記號：這一次執行成功或沒有成功
            var mark = new TextBlock { FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(mark, Dock.Right);
            var row = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 0, 10, 0), Margin = new Thickness(0, 0, 0, 3), Child = new DockPanel { Children = { mark, box } } };
            Hosts.Children.Add(row);
            _hosts.Add(new(s, box, row, mark));
        }
        if (ssh.Count == 0) Hosts.Children.Add(new TextBlock { Text = L.T("還沒有 SSH 伺服器"), Foreground = (Brush)FindResource("TextFillColorSecondaryBrush") });
        Refresh();
    }

    List<ServerProfile> Selected => _hosts.Where(h => h.Box.IsChecked == true).Select(h => h.Server).ToList();

    void Refresh()
    {
        int usable = _hosts.Count(h => h.Box.IsEnabled), n = Selected.Count;
        AllButton.IsEnabled = usable > 0;
        AllButton.Content = usable > 0 && n == usable ? L.T("全部取消") : L.T("全部選取");
        HostCount.Text = L.F($"已選 {n} / {usable} 台");
        foreach (var h in _hosts)
            if (h.Box.IsChecked == true) h.Row.SetResourceReference(Border.BackgroundProperty, "MenuCurrentBrush");
            else h.Row.Background = Brushes.Transparent;
        bool running = _cts != null;
        RunButton.Content = running ? L.T("停止") : _files != null ? (n > 0 ? L.F($"上傳（{n} 台）") : L.T("上傳")) : n > 0 ? L.F($"執行（{n} 台）") : L.T("執行");
        string text = CommandBox.Text.Trim();
        RunButton.IsEnabled = running || n > 0 && (_files != null ? text.StartsWith('/') : text.Length > 0); // SFTP 不認得 ~，要完整路徑
        CopyButton.IsEnabled = ExportButton.IsEnabled = !running && _done.Count > 0;
        CompareButton.IsEnabled = !running && _done.Count > 1;
    }

    void All_Click(object sender, RoutedEventArgs e)
    {
        var usable = _hosts.Where(h => h.Box.IsEnabled).ToList();
        bool on = usable.Any(h => h.Box.IsChecked != true);
        foreach (var h in usable) h.Box.IsChecked = on;
        Refresh();
    }

    void Command_Changed(object sender, TextChangedEventArgs e) => Refresh();

    /// <summary>↑↓ 找回用過的指令，和終端機一樣；↓ 到底回到原本打的字。</summary>
    void Command_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_files != null || e.Key is not (System.Windows.Input.Key.Up or System.Windows.Input.Key.Down)) return;
        e.Handled = true;
        int at = _recall < 0 ? _used.Count : _recall;
        int next = e.Key == System.Windows.Input.Key.Up ? at - 1 : at + 1;
        if (next < 0 || at == _used.Count && next > at) return;
        if (_recall < 0) _typed = CommandBox.Text;
        _recall = next == _used.Count ? -1 : next;
        CommandBox.Text = _recall < 0 ? _typed : _used[_recall];
        CommandBox.CaretIndex = CommandBox.Text.Length;
    }

    void Snippets_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SnippetsButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        SnippetMenu.Fill(menu, cmd =>
        {
            if (VariablesDialog.Ask(Host, cmd) is not { } filled) return;
            CommandBox.Text = filled; // 只填進來，按「執行」才會執行
            CommandBox.Focus();
        });
        menu.IsOpen = true;
    }

    void Run_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null) { _cts.Cancel(); return; }
        string command = CommandBox.Text.Trim();
        var servers = Selected;
        if (command.Length == 0 || servers.Count == 0) return;
        if (_files == null && !MultiRun.IsQuery(command))
        {
            string list = string.Join("\n", servers.Take(12).Select(s => "・" + L.F($"{s.DisplayName}（{s.Address}）"))) + (servers.Count > 12 ? L.F($"\n…等 {servers.Count} 台") : "");
            if (ConfirmDialog.Ask(Host, L.T("確認要執行的主機"),
                    L.F($"這個指令不是單純的查詢，可能會更改主機，而且會同時在這 {servers.Count} 台執行：\n\n{list}"),
                    L.F($"在 {servers.Count} 台執行"), mono: command) != MessageBoxResult.Yes) return;
        }
        if (_files == null)
        {
            _used.Remove(command);
            _used.Add(command);
            _recall = -1;
        }
        _ = RunAsync(command, servers);
    }

    async Task RunAsync(string command, List<ServerProfile> servers)
    {
        var cts = _cts = new CancellationTokenSource();
        (_command, _ranAt) = (command, DateTime.Now);
        _done.Clear();
        Results.Children.Clear();
        foreach (var h in _hosts) h.Mark.Text = "";
        Hint.Visibility = Visibility.Collapsed;
        ResultBar.Visibility = Visibility.Visible;
        var cards = _cards = servers.Select(NewCard).ToList();
        Zoom(null);
        Summary.Text = L.F($"執行中：{0}/{servers.Count}");
        Refresh();
        using var gate = new SemaphoreSlim(MultiRun.AtOnce);
        int finished = 0, good = 0;
        var results = new MultiRun.Result?[cards.Count];
        void Finish(int i, MultiRun.Result r)
        {
            results[i] = r;
            Show(cards[i], r);
            if (r.ExitCode == 0) good++;
            Summary.Text = L.F($"執行中：{++finished}/{servers.Count}");
        }
        // 還沒有結果的每一台各做一次；keep = false 時成功的先不算結果，後面還有下一步
        Task Each(string doing, bool keep, Func<int, Card, TunnelProfile?, Task<MultiRun.Result>> work) => Task.WhenAll(cards.Select(async (card, i) =>
        {
            if (results[i] != null) return;
            MultiRun.Result r;
            await gate.WaitAsync();
            try
            {
                if (cts.IsCancellationRequested) r = new("", null, _files != null ? L.T("已停止，沒有上傳") : L.T("已停止，沒有執行"), 0);
                else
                {
                    card.Status.Text = doing;
                    r = await work(i, card, _tunnels.FirstOrDefault(t => t.Id == card.Server.TunnelId));
                }
            }
            finally { gate.Release(); }
            if (keep || r.ExitCode != 0) Finish(i, r);
        }));
        if (_files == null) await Each(L.T("執行中…"), true, (_, card, tunnel) => MultiRun.RunAsync(card.Server, tunnel, _manager, _known, command, cts.Token));
        else
        {
            var existing = cards.Select(_ => new List<string>()).ToList();
            await Each(L.T("檢查中…"), false, (i, card, tunnel) => MultiRun.CheckAsync(card.Server, tunnel, _manager, _known, _files, command, existing[i], cts.Token));
            var found = Enumerable.Range(0, cards.Count).Where(i => results[i] == null && existing[i].Count > 0).ToList();
            var answer = MessageBoxResult.Yes;
            if (found.Count > 0)
            {
                string list = string.Join("\n", found.Take(12).Select(i => "・" + cards[i].Server.DisplayName + L.T("：") + string.Join(L.T("、"), existing[i]))) + (found.Count > 12 ? L.F($"\n…等 {found.Count} 台") : "");
                answer = ConfirmDialog.Ask(Host, L.T("已經有同名的項目"), L.F($"這幾台的「{command}」已經有同名的項目：\n\n{list}\n\n覆寫後無法復原；資料夾會合併，裡面同名的檔案會被覆寫。"),
                                           L.T("覆寫"), L.T("略過同名項目"));
            }
            long total = _files.Sum(SizeOf);
            await Each(L.T("上傳中…"), true, async (i, card, tunnel) =>
            {
                if (answer == MessageBoxResult.Cancel) return new("", null, L.T("已取消，沒有上傳"), 0);
                var files = answer == MessageBoxResult.No ? _files.Where(f => !existing[i].Contains(System.IO.Path.GetFileName(f))).ToList() : _files;
                string skipped = files.Count < _files.Count ? L.T("略過已經有的：") + string.Join(L.T("、"), existing[i]) : "";
                if (files.Count == 0) return new(skipped, 0, "", 0);
                long size = files.Count < _files.Count ? files.Sum(SizeOf) : total;
                var progress = new Progress<long>(n => { if (results[i] == null && size > 0) card.Status.Text = L.F($"上傳中… {n * 100 / size}%"); });
                var r = await MultiRun.UploadAsync(card.Server, tunnel, _manager, _known, files, command, progress, cts.Token);
                return skipped.Length > 0 && r.ExitCode == 0 ? r with { Output = r.Output + "\n" + skipped } : r;
            });
        }
        for (int i = 0; i < cards.Count; i++) _done.Add((cards[i].Server, cards[i].Status.Text, results[i]!.ExitCode == null ? results[i]!.Problem : results[i]!.Output, results[i]!.ExitCode));
        int bad = servers.Count - good;
        Summary.Text = _summary = bad == 0 ? L.F($"{good} 台都成功") : L.F($"{good} 台成功，{bad} 台沒有成功");
        _cts = null;
        cts.Dispose();
        Refresh();
        if (Comparing) { Arrange(); ShowGroups(); }
    }

    static long SizeOf(string path)
    {
        try
        {
            return System.IO.Directory.Exists(path) ? new System.IO.DirectoryInfo(path).EnumerateFiles("*", System.IO.SearchOption.AllDirectories).Sum(f => f.Length)
                                                    : new System.IO.FileInfo(path).Length;
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { return 0; } // 只用來算百分比；讀不到的上傳時會說明
    }

    /// <summary>一台一張：上面一列是名稱、結果與放大，下面直接接輸出，只有一層外框。</summary>
    Card NewCard(ServerProfile s)
    {
        var name = new TextBlock { Text = s.DisplayName, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = s.Address, VerticalAlignment = VerticalAlignment.Center };
        var status = new TextBlock { Text = L.T("等待中"), FontSize = 12, Margin = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        status.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        var output = new TextBox
        {
            Style = (Style)FindResource("PlainText"), IsReadOnly = true, FontSize = 12, Padding = new Thickness(12, 8, 4, 4),
            TextWrapping = _files != null ? TextWrapping.Wrap : TextWrapping.NoWrap, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        AutomationProperties.SetName(output, s.DisplayName);
        var zoom = new Button { Style = (Style)FindResource("FlatButton"), FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), Padding = new Thickness(7) };
        DockPanel.SetDock(zoom, Dock.Right);
        DockPanel.SetDock(status, Dock.Right);
        var head = new Border { Height = 36, Padding = new Thickness(12, 0, 4, 0), CornerRadius = new CornerRadius(7, 7, 0, 0), Child = new DockPanel { Children = { zoom, status, name } } };
        head.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
        DockPanel.SetDock(head, Dock.Top);
        var frame = new Border { Child = new DockPanel { Children = { head, output } }, Margin = new Thickness(0, 0, 10, 10), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
        frame.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
        frame.SetResourceReference(Border.BackgroundProperty, "ControlFillColorDefaultBrush");
        Results.Children.Add(frame);
        var card = new Card(s, frame, status, output, zoom);
        zoom.Click += (_, _) => Zoom(_zoomed == null ? card : null);
        return card;
    }

    /// <summary>只看一台（其他先藏起來）；null = 回到並排。</summary>
    void Zoom(Card? card)
    {
        _zoomed = card;
        foreach (var c in _cards)
        {
            c.Frame.Visibility = card == null || c == card ? Visibility.Visible : Visibility.Collapsed;
            c.Zoom.Visibility = _cards.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            c.Zoom.Content = card == null ? "\uE740" : "\uE73F";
            string tip = card == null ? L.T("只看這一台") : L.T("回到全部（Esc）");
            c.Zoom.ToolTip = tip;
            AutomationProperties.SetName(c.Zoom, tip);
        }
        Arrange();
    }

    /// <summary>每台平分視窗的高度；太多台時每台保留看得清楚的高度，改用捲動。</summary>
    void Arrange()
    {
        LayoutButtons.Visibility = _cards.Count > 1 && _zoomed == null ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (button, on) in new[] { (StackButton, !_compare && !_side), (SideButton, !_compare && _side), (CompareButton, _compare) })
            if (on) button.SetResourceReference(BackgroundProperty, "MenuCurrentBrush");
            else button.Background = Brushes.Transparent;
        Results.Visibility = Comparing ? Visibility.Collapsed : Visibility.Visible;
        Groups.Visibility = Comparing ? Visibility.Visible : Visibility.Collapsed;
        if (Comparing) return;
        int shown = _zoomed != null ? 1 : _cards.Count;
        if (shown == 0) return;
        Results.Columns = _side && shown > 1 ? 2 : 1;
        int rows = (shown + Results.Columns - 1) / Results.Columns;
        Results.Height = rows * Math.Max(_side ? 260 : 200, Math.Floor(Scroll.ActualHeight / rows));
    }

    void Layout_Click(object sender, RoutedEventArgs e)
    {
        _compare = sender == CompareButton;
        if (!_compare) _side = sender == SideButton;
        Arrange();
        if (Comparing) ShowGroups(); else Summary.Text = _summary;
        Scroll.ScrollToTop();
    }

    void Scroll_SizeChanged(object sender, SizeChangedEventArgs e) => Arrange();

    /// <summary>放大時按 Esc 回到全部的結果。</summary>
    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape && _zoomed != null)
        {
            Zoom(null);
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    void Show(Card card, MultiRun.Result r)
    {
        string secs = r.Seconds.ToString("0.0");
        card.Status.Text = r.ExitCode switch
        {
            0 => L.F($"✓ 成功，{secs} 秒"),
            { } code => L.F($"✕ 結束代碼 {code}，{secs} 秒"),
            null => L.T("✕ 沒有成功"),
        };
        card.Status.SetResourceReference(TextBlock.ForegroundProperty, r.ExitCode == 0 ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush");
        card.Output.Text = r.ExitCode == null ? r.Problem : r.Output.Length > 0 ? r.Output : L.T("（沒有輸出）");
        Mark(card.Server, r.ExitCode);
    }

    /// <summary>主機右邊的記號：成功或沒有成功。</summary>
    void Mark(ServerProfile server, int? code)
    {
        if (_hosts.FirstOrDefault(h => h.Server == server)?.Mark is not { } mark) return; // 已經從清單刪除
        mark.Text = code == 0 ? "\uE73E" : "\uE711";
        mark.SetResourceReference(TextBlock.ForegroundProperty, code == 0 ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush");
    }

    internal string AllText() => string.Join("\n\n", _done.Select(d => $"## {d.Server.DisplayName}\n{d.Status}" + (d.Output.Length > 0 ? "\n" + d.Output : "")));

    void Copy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(AllText()); } catch (System.Runtime.InteropServices.ExternalException) { }
    }
}
