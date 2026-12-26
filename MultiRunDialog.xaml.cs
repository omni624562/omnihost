using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace OmniHost;

/// <summary>勾選幾台 SSH 主機，執行同一個指令，結果並排比較。</summary>
public partial class MultiRunDialog : Window
{
    sealed record Host(ServerProfile Server, CheckBox Box);
    sealed record Card(ServerProfile Server, Border Frame, TextBlock Status, TextBox Output, Button Zoom);

    readonly List<Host> _hosts = [];
    readonly List<(ServerProfile Server, string Status, string Output)> _done = [];
    readonly IReadOnlyList<TunnelProfile> _tunnels;
    readonly TunnelManager _manager;
    readonly Dictionary<string, string> _known;
    CancellationTokenSource? _cts;
    List<Card> _cards = [];
    Card? _zoomed; // 單獨放大的那一台

    /// <param name="group">只先勾選這個群組（null = 都不勾）。</param>
    public MultiRunDialog(IEnumerable<ServerProfile> servers, IReadOnlyList<TunnelProfile> tunnels, TunnelManager manager, string knownHosts, string? group)
    {
        InitializeComponent();
        (_tunnels, _manager, _known) = (tunnels, manager, MultiRun.KnownHosts(knownHosts));
        string? last = null;
        var ssh = servers.Where(s => s.Kind == ServerKind.Ssh).ToList();
        foreach (var s in ssh.GroupBy(s => s.Group).OrderBy(g => g.Key.Length == 0).ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase).SelectMany(g => g))
        {
            if (s.Group != last && ssh.Any(x => x.Group.Length > 0))
                Hosts.Children.Add(new TextBlock { Text = s.Group.Length > 0 ? s.Group : L.T("未分組"), FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 2) });
            last = s.Group;
            string blocked = MultiRun.Blocked(s, _known);
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = s.DisplayName, TextTrimming = TextTrimming.CharacterEllipsis });
            if (blocked.Length > 0) text.Children.Add(new TextBlock { Text = blocked, FontSize = 12, TextWrapping = TextWrapping.Wrap });
            var box = new CheckBox { Content = text, IsEnabled = blocked.Length == 0, IsChecked = blocked.Length == 0 && group != null && s.Group == group,
                                     HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, ToolTip = s.Address };
            AutomationProperties.SetName(box, s.DisplayName);
            box.Click += (_, _) => Refresh();
            Hosts.Children.Add(box);
            _hosts.Add(new(s, box));
        }
        if (ssh.Count == 0) Hosts.Children.Add(new TextBlock { Text = L.T("還沒有 SSH 伺服器"), Foreground = (Brush)FindResource("TextFillColorSecondaryBrush") });
        Refresh();
        Loaded += (_, _) => CommandBox.Focus();
    }

    List<ServerProfile> Selected => _hosts.Where(h => h.Box.IsChecked == true).Select(h => h.Server).ToList();

    void Refresh()
    {
        int usable = _hosts.Count(h => h.Box.IsEnabled), n = Selected.Count;
        AllBox.IsEnabled = usable > 0;
        AllBox.IsChecked = usable > 0 && n == usable;
        bool running = _cts != null;
        RunButton.Content = running ? L.T("停止") : n > 0 ? L.F($"執行（{n} 台）") : L.T("執行");
        RunButton.IsEnabled = running || n > 0 && CommandBox.Text.Trim().Length > 0;
        CopyButton.IsEnabled = !running && _done.Count > 0;
    }

    void All_Click(object sender, RoutedEventArgs e)
    {
        foreach (var h in _hosts.Where(h => h.Box.IsEnabled)) h.Box.IsChecked = AllBox.IsChecked == true;
        Refresh();
    }

    void Command_Changed(object sender, TextChangedEventArgs e) => Refresh();

    void Snippets_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SnippetsButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (string cmd in SnippetStore.Load())
        {
            var item = new MenuItem { Header = new TextBlock { Text = cmd, MaxWidth = 420, TextTrimming = TextTrimming.CharacterEllipsis }, ToolTip = cmd };
            item.Click += (_, _) =>
            {
                if (VariablesDialog.Ask(this, cmd) is not { } filled) return;
                CommandBox.Text = filled; // 只填進來，按「執行」才會執行
                CommandBox.Focus();
            };
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = L.T("還沒有指令片段"), IsEnabled = false });
        menu.IsOpen = true;
    }

    void Run_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null) { _cts.Cancel(); return; }
        string command = CommandBox.Text.Trim();
        var servers = Selected;
        if (command.Length == 0 || servers.Count == 0) return;
        if (!MultiRun.IsQuery(command))
        {
            string list = string.Join("\n", servers.Take(12).Select(s => "・" + L.F($"{s.DisplayName}（{s.Address}）"))) + (servers.Count > 12 ? L.F($"\n…等 {servers.Count} 台") : "");
            if (ConfirmDialog.Ask(this, L.T("確認要執行的主機"),
                    L.F($"這個指令不是單純的查詢，可能會更改主機，而且會同時在這 {servers.Count} 台執行：\n\n{list}"),
                    L.F($"在 {servers.Count} 台執行"), mono: command) != MessageBoxResult.Yes) return;
        }
        _ = RunAsync(command, servers);
    }

    async Task RunAsync(string command, List<ServerProfile> servers)
    {
        var cts = _cts = new CancellationTokenSource();
        _done.Clear();
        Results.Children.Clear();
        var cards = _cards = servers.Select(NewCard).ToList();
        Zoom(null);
        Summary.Text = L.F($"執行中：{0}/{servers.Count}");
        Refresh();
        using var gate = new SemaphoreSlim(MultiRun.AtOnce);
        int finished = 0, good = 0;
        var results = new MultiRun.Result?[cards.Count];
        await Task.WhenAll(cards.Select(async (card, i) =>
        {
            MultiRun.Result r;
            await gate.WaitAsync();
            try
            {
                if (cts.IsCancellationRequested) r = new("", null, L.T("已停止，沒有執行"), 0);
                else
                {
                    card.Status.Text = L.T("執行中…");
                    r = await MultiRun.RunAsync(card.Server, _tunnels.FirstOrDefault(t => t.Id == card.Server.TunnelId), _manager, _known, command, cts.Token);
                }
            }
            finally { gate.Release(); }
            results[i] = r;
            Show(card, r);
            if (r.ExitCode == 0) good++;
            Summary.Text = L.F($"執行中：{++finished}/{servers.Count}");
        }));
        for (int i = 0; i < cards.Count; i++) _done.Add((cards[i].Server, cards[i].Status.Text, results[i]!.Output));
        int bad = servers.Count - good;
        Summary.Text = bad == 0 ? L.F($"{good} 台都成功") : L.F($"{good} 台成功，{bad} 台沒有成功");
        _cts = null;
        cts.Dispose();
        Refresh();
    }

    Card NewCard(ServerProfile s)
    {
        var name = new TextBlock { Text = s.DisplayName, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = s.Address };
        var status = new TextBlock { Text = L.T("等待中"), FontSize = 12, Margin = new Thickness(0, 2, 0, 6), TextWrapping = TextWrapping.Wrap };
        status.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        var output = new TextBox
        {
            IsReadOnly = true, FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft JhengHei UI"), FontSize = 12, Visibility = Visibility.Collapsed,
            TextWrapping = TextWrapping.NoWrap, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top,
        };
        AutomationProperties.SetName(output, s.DisplayName);
        var zoom = new Button { FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12, Padding = new Thickness(7), VerticalAlignment = VerticalAlignment.Top };
        DockPanel.SetDock(zoom, Dock.Right);
        var head = new DockPanel { Children = { zoom, new StackPanel { Children = { name, status } } } };
        DockPanel.SetDock(head, Dock.Top);
        var frame = new Border { Child = new DockPanel { Children = { head, output } }, Margin = new Thickness(0, 0, 10, 10), Padding = new Thickness(12, 10, 12, 12),
                                 CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1) };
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
            string tip = card == null ? L.T("只看這一台") : L.T("回到並排（Esc）");
            c.Zoom.ToolTip = tip;
            AutomationProperties.SetName(c.Zoom, tip);
        }
        Arrange();
    }

    /// <summary>每台平分視窗的高度；太多台時每台至少留 260，改用捲動。</summary>
    void Arrange()
    {
        int shown = _zoomed != null ? 1 : _cards.Count;
        if (shown == 0) return;
        Results.Columns = shown == 1 ? 1 : 2;
        int rows = (shown + 1) / 2;
        Results.Height = rows * Math.Max(260, Math.Floor(Scroll.ActualHeight / rows));
    }

    void Scroll_SizeChanged(object sender, SizeChangedEventArgs e) => Arrange();

    /// <summary>放大時 Esc 先回到並排，不關視窗。</summary>
    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape && _zoomed != null) { Zoom(null); e.Handled = true; }
        base.OnPreviewKeyDown(e);
    }

    static void Show(Card card, MultiRun.Result r)
    {
        string secs = r.Seconds.ToString("0.0");
        card.Status.Text = r.ExitCode switch
        {
            0 => L.F($"✓ 成功，{secs} 秒"),
            { } code => L.F($"✕ 結束代碼 {code}，{secs} 秒"),
            null => "✕ " + r.Problem,
        };
        card.Status.SetResourceReference(TextBlock.ForegroundProperty, r.ExitCode == 0 ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush");
        card.Output.Text = r.Output.Length > 0 ? r.Output : L.T("（沒有輸出）");
        card.Output.Visibility = r.ExitCode != null ? Visibility.Visible : Visibility.Collapsed;
    }

    internal string AllText() => string.Join("\n\n", _done.Select(d => $"## {d.Server.DisplayName}\n{d.Status}" + (d.Output.Length > 0 ? "\n" + d.Output : "")));

    void Copy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(AllText()); } catch (System.Runtime.InteropServices.ExternalException) { }
    }

    void Window_Closed(object? sender, EventArgs e) => _cts?.Cancel();
}
