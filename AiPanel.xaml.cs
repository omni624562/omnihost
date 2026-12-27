using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace OmniHost;

/// <summary>
/// 終端機右側的 AI 助理。只送使用者選取的文字和問題；送到雲端前先顯示實際內容讓使用者確認。
/// 回答裡的指令只會放進終端機的輸入列，不會自動執行；有勾選時，AI 可以自己執行查詢指令（見 AiQuery）。對話只在這個分頁，不存檔。
/// </summary>
public partial class AiPanel : UserControl
{
    readonly List<AiClient.Message> _history = [];
    CancellationTokenSource? _asking;
    string _attached = "";
    bool _dontAsk, _filling;

    /// <summary>把指令放進終端機的輸入列。</summary>
    public event Action<string>? InsertRequested;
    public event Action? CloseRequested;

    readonly Task<string> _system;

    /// <param name="system">正在查的遠端作業系統版本；查不到是空字串。</param>
    public AiPanel(Task<string> system)
    {
        InitializeComponent();
        _system = system;
        _ = ShowSystemAsync();
        SetWidth(AiSettings.Current.PanelWidth);
        QueryBox.IsChecked = AiSettings.Current.AllowQueries;
        UpdateSendButton();
        Loaded += (_, _) => { AiSettings.Changed -= ShowProviders; AiSettings.Changed += ShowProviders; ShowProviders(); };
        Unloaded += (_, _) => AiSettings.Changed -= ShowProviders;
        ShowProviders();
        AddSuggestion("\uEDA2", L.T("磁碟空間夠不夠？什麼東西最占空間？"));
        AddSuggestion("\uE7BA", L.T("有沒有服務啟動失敗？"));
        AddSuggestion("\uE9D9", L.T("最近的系統記錄有沒有錯誤？"));
    }

    async Task ShowSystemAsync()
    {
        string system = await _system;
        SystemText.Text = system;
        SystemText.Visibility = system.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ── 配色 ─────────────

    /// <summary>依終端機的底色調配面板：同一個色調，稍微亮一點（淺色時暗一點）看得出分界。</summary>
    public void SetTerminalColor(Color back)
    {
        bool dark = back.R + back.G + back.B < 384;
        var source = new Uri($"pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.{(dark ? "Dark" : "Light")}.xaml");
        var merged = Resources.MergedDictionaries;
        if (merged[0].Source != source) merged[0] = new ResourceDictionary { Source = source };
        while (merged.Count > 1) merged.RemoveAt(1);
        if (Appearance.Overrides(merged[0], dark) is { } palette) merged.Add(palette);

        void Set(string key, double amount)
        {
            var brush = new SolidColorBrush(Palettes.Mix(dark ? Colors.White : Colors.Black, back, amount));
            brush.Freeze();
            Resources[key] = brush;
        }
        Set("AiTerminalBrush", 0);
        Set("AiPanelBrush", 0.05);
        Set("AiCardBrush", 0.09);
        Set("AiLineBrush", 0.15);
        Set("AiHoverBrush", 0.17);
        Set("AiStrongLineBrush", 0.3);
    }

    /// <summary>常用的問題：按了填進輸入框，可以先修改，不會直接送出。</summary>
    void AddSuggestion(string glyph, string question)
    {
        var icon = new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 14, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        DockPanel.SetDock(icon, Dock.Left);
        var text = new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap, FontSize = 14 };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        var b = FlatButton(new DockPanel { Children = { icon, text } }, () =>
        {
            InputBox.Text = question;
            InputBox.CaretIndex = question.Length;
            FocusInput();
        });
        b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        b.Padding = new Thickness(12, 9, 12, 9);
        b.Margin = new Thickness(0, 0, 0, 8);
        System.Windows.Automation.AutomationProperties.SetName(b, question);
        b.SetResourceReference(BackgroundProperty, "AiCardBrush");
        Suggestions.Children.Add(b);
    }

    // ── 寬度 ─────────────

    const double MinPanel = 260, MinTerminal = 240;
    double _available = double.PositiveInfinity;

    /// <summary>終端機分頁的寬度變了：視窗縮小時面板跟著縮，至少留一點給終端機；放大後恢復原本選的寬度。</summary>
    public void Fit(double available)
    {
        _available = available;
        SetWidth(AiSettings.Current.PanelWidth);
    }

    void SetWidth(double width) => Width = Math.Clamp(width, MinPanel, Math.Max(MinPanel, _available - MinTerminal));

    void Edge_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e) => SetWidth(Width - e.HorizontalChange);
    void Edge_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) => SaveWidth(Width);
    void Edge_DoubleClick(object sender, MouseButtonEventArgs e) { SetWidth(AiSettings.DefaultPanelWidth); SaveWidth(AiSettings.DefaultPanelWidth); }

    static void SaveWidth(double width)
    {
        AiSettings.Current.PanelWidth = width;
        AiSettings.Current.Save();
    }

    bool Local => ProviderBox.SelectedItem is ComboBoxItem { Tag: true };

    /// <summary>依設定列出可以用的模型；兩種都開啟時才需要選。</summary>
    void ShowProviders()
    {
        var s = AiSettings.Current;
        bool? before = ProviderBox.SelectedItem is ComboBoxItem { Tag: bool b } ? b : null;
        _filling = true;
        ProviderBox.Items.Clear();
        if (s.ClaudeOn) ProviderBox.Items.Add(new ComboBoxItem { Content = (AiClient.Models.FirstOrDefault(m => m.Id == s.ClaudeModel) ?? AiClient.Models[0]).Name, Tag = false });
        if (s.LocalOn) ProviderBox.Items.Add(new ComboBoxItem { Content = L.T("地端：") + s.LocalModel, Tag = true });
        ProviderBox.SelectedItem = ProviderBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (bool)i.Tag == s.UseLocal) ?? ProviderBox.Items.OfType<ComboBoxItem>().FirstOrDefault();
        _filling = false;
        if (before != null && before != Local) NewChat();
        ShowUsage();
    }

    void ProviderBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_filling) return;
        AiSettings.Current.UseLocal = Local;
        AiSettings.Current.Save();
        NewChat(); // 問地端模型時沒有遮住密碼，之前的對話不能跟著送到雲端
        ShowUsage();
    }

    void ShowUsage()
    {
        var s = AiSettings.Current;
        string server = Uri.TryCreate(s.LocalUrl, UriKind.Absolute, out var u) ? u.Authority : s.LocalUrl;
        string used = s.UsedThisMonth.ToString("0.00"), limit = s.MonthlyLimit.ToString("0.##");
        bool none = ProviderBox.Items.Count == 0;
        UsageText.Visibility = none ? Visibility.Collapsed : Visibility.Visible;
        UsageText.Text = Local ? L.F($"只送到 {server}，不計費") : $"US${used} / {limit}";
        UsageText.ToolTip = Local ? UsageText.Text : L.F($"本月約 US${used}／上限 US${limit}");
        SafetyText.Text = none ? L.T("還沒有開啟任何 AI，請按上面的齒輪設定。")
            : QueryBox.IsChecked == true ? L.T("查詢會自動執行，其他指令要自己按 Enter；AI 可能會答錯，請先看過")
            : L.T("指令要自己按 Enter 才會執行；AI 可能會答錯，請先看過");
    }

    /// <summary>附上終端機選取的文字，等使用者按送出。</summary>
    public void Attach(string text)
    {
        _attached = text.Trim().Length > 0 ? text.Trim('\r', '\n') : "";
        int lines = _attached.Split('\n').Length;
        AttachedText.Text = L.F($"已附上選取的 {lines} 行");
        AttachedText.ToolTip = _attached.Length > 1000 ? _attached[..1000] + "…" : _attached;
        AttachedBar.Visibility = _attached.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowHint();
        _ = OfferFilesAsync(_attached);
    }

    // ── 附上檔案內容 ─────────────

    sealed class FileItem(RemoteFile file)
    {
        public RemoteFile File => file;
        public string? Text; // null = 還沒附上
        public bool Cut;
    }
    List<FileItem> _files = [];
    bool _reading;
    object _search = new();

    /// <summary>到遠端找出文字裡的檔案；讀取檔案內容。</summary>
    public Func<string, Task<List<RemoteFile>>>? FindFiles;
    public Func<RemoteFile, Task<(string Text, bool Cut)>>? ReadFile;

    /// <summary>選取的文字裡有檔名時列出來讓使用者選；已經附上的留著，可以分次附上多個檔案。</summary>
    async Task OfferFilesAsync(string text)
    {
        object search = _search = new();
        _files.RemoveAll(f => f.Text == null);
        FileNote.Visibility = Visibility.Collapsed;
        ShowFiles();
        if (text.Length == 0 || FindFiles == null) return;
        var found = await FindFiles(text);
        if (_search != search) return; // 又選了別的
        _files.AddRange(found.Where(f => _files.All(x => x.File != f)).Select(f => new FileItem(f)));
        ShowFiles();
    }

    void ShowFiles()
    {
        FileBar.Children.Clear();
        FileLabel.Visibility = _files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in _files)
        {
            var b = SmallButton((item.Text != null ? "✓ " : "") + item.File.Name.Replace("_", "__"), () => _ = ToggleFileAsync(item));
            b.Margin = new Thickness(0, 0, 6, 6);
            b.IsEnabled = !_reading;
            b.ToolTip = item.Text == null ? L.T("讀取這個檔案，跟問題一起送出")
                : item.Cut ? L.F($"已附上前 {item.Text.Length} 個字（檔案太長），再按一次取消") : L.F($"已附上 {item.Text.Length} 個字，再按一次取消");
            if (item.Text != null) b.SetResourceReference(StyleProperty, "AccentButtonStyle");
            FileBar.Children.Add(b);
        }
        ShowHint();
    }

    async Task ToggleFileAsync(FileItem item)
    {
        if (_reading || ReadFile == null) return;
        FileNote.Visibility = Visibility.Collapsed;
        if (item.Text != null) (item.Text, item.Cut) = (null, false);
        else
        {
            _reading = true;
            ShowFiles();
            try { (item.Text, item.Cut) = await ReadFile(item.File); }
            catch (AiException ex) { (FileNote.Text, FileNote.Visibility) = (ex.Message, Visibility.Visible); }
            finally { _reading = false; }
        }
        ShowFiles();
        FocusInput();
    }

    // ── AI 自己查詢 ─────────────

    /// <summary>在遠端執行檢查過的查詢，回傳輸出。</summary>
    public Func<AiQueryCommand, CancellationToken, Task<string>>? RunQuery;
    bool _queryAgreed; // 這個分頁已經同意查詢結果直接送到雲端

    void QueryBox_Click(object sender, RoutedEventArgs e)
    {
        AiSettings.Current.AllowQueries = QueryBox.IsChecked == true;
        AiSettings.Current.Save();
        ShowUsage();
    }

    /// <summary>執行 AI 要求的查詢，一個一個列在對話裡（按一下看輸出），回傳要交給 AI 的結果。</summary>
    async Task<string> RunQueriesAsync(List<string> lines, StackPanel box, bool local, CancellationToken ct)
    {
        var results = new StringBuilder();
        foreach (string line in lines.Take(AiQuery.MaxPerRound))
        {
            string shown = local ? line : AiClient.Mask(line), output, refused = "";
            var step = new StackPanel { Margin = new Thickness(0, 1, 0, 1) };
            box.Children.Add(step);
            Scroll.ScrollToEnd();
            if (AiQuery.Parse(line) is not { } query)
            {
                step.Children.Add(Note("✕ " + (refused = L.F($"不是允許的查詢，沒有執行：{shown}"))));
                output = "（拒絕執行：不在允許的查詢清單上）";
            }
            else if (query.Reads && !await AllowReadAsync(step, shown, ct))
            {
                step.Children.Add(Note("✕ " + (refused = L.F($"沒有讀取：{shown}"))));
                output = "（使用者不同意讀取）";
            }
            else
            {
                step.Children.Add(Note(L.F($"查詢中：{shown}")));
                output = await RunQuery!(query, ct);
                if (!local) output = AiClient.Mask(output);
                step.Children.Clear();
                var text = Selectable(output);
                text.SetResourceReference(TextBlock.FontFamilyProperty, "CodeFont");
                text.FontSize = 12;
                var outputCard = Card(text);
                outputCard.Visibility = Visibility.Collapsed;
                step.Children.Add(QueryHeader(shown, outputCard));
                step.Children.Add(outputCard);
            }
            _turn.Append(refused.Length > 0 ? $"- ✕ {refused}\n\n" : Fence($"$ {shown}\n{output}"));
            results.Append($"<query_result command=\"{shown.Replace('"', '\'')}\">\n{Data(output)}\n</query_result>\n\n");
        }
        if (lines.Count > AiQuery.MaxPerRound) results.Append($"（一次最多 {AiQuery.MaxPerRound} 個，其他的沒有執行）");
        return results.ToString().TrimEnd();
    }

    /// <summary>一個查詢一行：打勾、指令、箭頭，按一下顯示或收起輸出。</summary>
    Button QueryHeader(string command, Border output)
    {
        var check = new TextBlock { Text = "\uE73E", FontFamily = Icons, FontSize = 11, Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
        check.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        var arrow = new TextBlock { Text = "\uE70D", FontFamily = Icons, FontSize = 10, Margin = new Thickness(9, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(check, Dock.Left);
        DockPanel.SetDock(arrow, Dock.Right);
        var text = new TextBlock { Text = command, TextTrimming = TextTrimming.CharacterEllipsis };
        text.SetResourceReference(TextBlock.FontFamilyProperty, "CodeFont");
        var b = FlatButton(new DockPanel { Children = { check, arrow, text } }, () =>
        {
            bool open = output.Visibility != Visibility.Visible;
            output.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            arrow.Text = open ? "\uE70E" : "\uE70D";
        });
        b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        b.Margin = new Thickness(-8, 0, -8, 0); // 文字跟回答對齊，底色往外多一點
        b.ToolTip = command + "\n" + L.T("按一下顯示或收起輸出");
        System.Windows.Automation.AutomationProperties.SetName(b, command);
        return b;
    }

    /// <summary>查詢會讀到檔案內容時，先問使用者。</summary>
    async Task<bool> AllowReadAsync(StackPanel step, string command, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<bool>();
        var text = Selectable(command);
        text.SetResourceReference(TextBlock.FontFamilyProperty, "CodeFont");
        text.Margin = new Thickness(-2, 2, -2, 8);
        var buttons = new WrapPanel();
        buttons.Children.Add(SmallButton(L.T("允許"), () => answer.TrySetResult(true)));
        buttons.Children.Add(SmallButton(L.T("不允許"), () => answer.TrySetResult(false)));
        step.Children.Add(Card(new StackPanel { Children = { Note(L.T("AI 想讀取檔案內容：")), text, buttons } }));
        Scroll.ScrollToEnd();
        try
        {
            using (ct.Register(() => answer.TrySetCanceled(ct))) return await answer.Task;
        }
        finally { step.Children.Clear(); }
    }

    /// <summary>遠端來的內容放進標記前，讓裡面的結尾標記失效。</summary>
    static string Data(string text) => DataEnd().Replace(text, "<\\/");
    [System.Text.RegularExpressions.GeneratedRegex("</(?=terminal_output|file|query_result)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex DataEnd();

    public void FocusInput() => Dispatcher.BeginInvoke(() => { InputBox.Focus(); Keyboard.Focus(InputBox); }, System.Windows.Threading.DispatcherPriority.Input);

    void ShowHint()
    {
        Hint.Text = _attached.Length > 0 || _files.Any(f => f.Text != null) ? L.T("按 Enter 解釋，或輸入問題") : L.T("提問，或描述想做的事");
        Hint.Visibility = InputBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void InputBox_TextChanged(object sender, TextChangedEventArgs e) => ShowHint();
    void InputCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => FocusInput(); // 輸入框周圍的空白也能點
    void Detach_Click(object sender, RoutedEventArgs e) => Attach("");
    void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
    void New_Click(object sender, RoutedEventArgs e) { NewChat(); FocusInput(); }
    void Settings_Click(object sender, RoutedEventArgs e) => AiSettingsDialog.Open(Window.GetWindow(this));

    void Panel_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && InputBox.IsKeyboardFocusWithin && _asking == null) { e.Handled = true; _ = SendAsync(); }
        else if (e.Key == Key.Escape && !ProviderBox.IsDropDownOpen) { e.Handled = true; if (_asking != null) Stop(); else CloseRequested?.Invoke(); }
        else if (e.Key == Key.A && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) { e.Handled = true; CloseRequested?.Invoke(); }
    }

    void Send_Click(object sender, RoutedEventArgs e)
    {
        if (_asking != null) Stop();
        else _ = SendAsync();
    }

    // ── 匯出對話 ─────────────

    readonly StringBuilder _record = new(); // 已經回答完的問題，Markdown 格式
    StringBuilder _turn = new();            // 進行中的這一題

    /// <summary>這個終端機的伺服器名稱（匯出的標題與檔名用）。</summary>
    public string HostName { get; init; } = "";

    /// <summary>程式碼區塊；內容裡有連續的反引號時，外框要比它長。</summary>
    internal static string Fence(string text)
    {
        int longest = 0, run = 0;
        foreach (char c in text) longest = Math.Max(longest, run = c == '`' ? run + 1 : 0);
        string fence = new('`', Math.Max(3, longest + 1));
        return $"{fence}\n{text.TrimEnd()}\n{fence}\n\n";
    }

    void RecordAnswer(string answer)
    {
        foreach (var part in AiClient.Split(answer))
            if (!part.Query) _turn.Append(part.Code ? Fence(part.Text) : part.Text + "\n\n");
    }

    /// <summary>整段對話的 Markdown。地端模型的對話沒有遮過密碼，寫進檔案前一律再遮一次。</summary>
    internal string ExportText()
    {
        string model = (ProviderBox.SelectedItem as ComboBoxItem)?.Content as string ?? "";
        var head = new StringBuilder(L.F($"# AI 對話：{HostName}")).Append("\n\n");
        head.Append("- ").Append(DateTime.Now.ToString("yyyy/MM/dd HH:mm")).Append('\n').Append("- ").Append(model).Append('\n');
        if (SystemText.Text.Length > 0) head.Append("- ").Append(SystemText.Text).Append('\n');
        return head.Append('\n').Append(AiClient.Mask(_record.ToString()).TrimEnd()).Append('\n').ToString();
    }

    void Export_Click(object sender, RoutedEventArgs e)
    {
        string name = string.Concat(HostName.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var dlg = new Microsoft.Win32.SaveFileDialog { Title = L.T("匯出對話"), Filter = "Markdown (*.md)|*.md", FileName = $"AI {name} {DateTime.Now:yyyyMMdd-HHmm}.md" };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        try { System.IO.File.WriteAllText(dlg.FileName, ExportText()); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(Window.GetWindow(this)!, ex.Message, L.T("匯出對話"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>停止正在進行的回答（關閉分頁時也會呼叫）。</summary>
    public void Stop() => _asking?.Cancel();

    void NewChat()
    {
        Stop();
        _asking = null;
        _history.Clear();
        Messages.Children.Clear();
        _record.Clear();
        ExportButton.Visibility = Visibility.Collapsed;
        EmptyView.Visibility = Visibility.Visible;
        UpdateSendButton();
    }

    void UpdateSendButton()
    {
        string name = _asking != null ? L.T("停止") : L.T("送出@@AI");
        SendButton.Content = _asking != null ? "\uE71A" : "\uE74A";
        SendButton.ToolTip = name;
        System.Windows.Automation.AutomationProperties.SetName(SendButton, name);
    }

    async Task SendAsync()
    {
        string question = InputBox.Text.Trim();
        var files = _files.Where(f => f.Text != null).ToList();
        if (_asking != null || _reading || question.Length == 0 && _attached.Length == 0 && files.Count == 0) return;
        if (ProviderBox.Items.Count == 0) { AiSettingsDialog.Open(Window.GetWindow(this)); return; }
        if (question.Length == 0) question = files.Count > 0 ? L.T("說明附上的檔案是做什麼的，有沒有需要注意的地方。") : L.T("解釋這段文字，如果是錯誤，說明原因和怎麼處理。");
        bool local = Local, queries = QueryBox.IsChecked == true && RunQuery != null;
        if (queries && !local && !_queryAgreed)
        {
            if (ConfirmDialog.Ask(Window.GetWindow(this), L.T("讓 AI 查詢這台主機"),
                    L.T("AI 會自己執行查詢指令，結果直接送到 Anthropic 的 Claude，不再逐次詢問。\n\n・只能查詢，不能更改或刪除任何東西\n・讀取檔案內容前會先問你\n・看起來像密碼或金鑰的部分會遮住，但不一定能全部認出來\n\n一個問題可能來回好幾次，費用會比較高，仍受每月上限控制。這個分頁只問這一次。"),
                    L.T("開始"), defaultYes: true) != MessageBoxResult.Yes) return;
            _queryAgreed = true;
        }
        string attached = _attached;
        var contents = files.Select(f => (f.File.Name, Text: f.Text!, f.Cut)).ToList();
        if (!local)
        {
            (question, attached) = (AiClient.Mask(question), AiClient.Mask(attached));
            contents = contents.Select(f => (f.Name, AiClient.Mask(f.Text), f.Cut)).ToList();
            string secret = string.Join(L.T("、"), contents.Where(f => AiFiles.Sensitive(f.Name)).Select(f => f.Name));
            if (attached.Length + contents.Count > 0 && (!_dontAsk || secret.Length > 0)) // 可能放著密碼的檔案每次都問
            {
                string all = string.Join("\n\n", contents.Select(f => $"── {f.Name}{(f.Cut ? L.T("（太長，只附前面）") : "")} ──\n{f.Text}").Prepend(attached).Where(x => x.Length > 0));
                var skip = new ConfirmDialog.Choice(L.T("這個分頁不再詢問"), false);
                if (ConfirmDialog.Ask(Window.GetWindow(this), L.T("送到 Claude"),
                        (secret.Length > 0 ? L.F($"注意：「{secret}」通常放著密碼或金鑰，建議不要送出。") + "\n\n" : "") + L.T("這段文字會送到 Anthropic 的 Claude。看起來像密碼或金鑰的部分已經遮住，但不一定能全部認出來，請先看過："),
                        L.T("送出@@AI"), mono: all, after: L.T("問題：") + question + (SystemText.Text.Length > 0 ? "\n" + L.T("遠端系統：") + SystemText.Text : ""), defaultYes: true, choices: [skip]) != MessageBoxResult.Yes) return;
                _dontAsk = skip.On;
            }
        }
        string prompt = (attached.Length > 0 ? $"<terminal_output>\n{Data(attached)}\n</terminal_output>\n\n" : "")
            + string.Concat(contents.Select(f => $"<file name=\"{string.Concat(f.Name.Where(c => c is not ('<' or '>' or '"')))}\"{(f.Cut ? " truncated=\"true\"" : "")}>\n{Data(f.Text)}\n</file>\n\n")) + question;

        if (_history.Count == 0) Messages.Children.Clear();
        EmptyView.Visibility = Visibility.Collapsed;
        AddQuestion(question, attached, contents.Select(f => f.Name));
        ExportButton.Visibility = Visibility.Collapsed;
        _turn = new StringBuilder();
        _turn.Append($"## {question.ReplaceLineEndings(" ")}\n\n");
        if (attached.Length > 0) _turn.Append(Fence(attached));
        if (contents.Count > 0) _turn.Append(string.Join(L.T("、"), contents.Select(f => f.Name))).Append("\n\n");
        InputBox.Clear();
        _files = [];
        Attach("");
        var turn = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        Messages.Children.Add(turn);
        StackPanel answerBox = null!;
        void NextAnswer()
        {
            turn.Children.Add(answerBox = new StackPanel());
            answerBox.Children.Add(Note(L.T("思考中…")));
        }
        NextAnswer();
        Scroll.ScrollToEnd();

        var asking = _asking = new CancellationTokenSource();
        UpdateSendButton();
        var answer = new StringBuilder();
        var sinceDrawn = Stopwatch.StartNew();
        var messages = new List<AiClient.Message>(_history) { new(true, prompt) };
        string? note;
        bool failed = false;
        try
        {
            await Task.WhenAny(_system, Task.Delay(3000, asking.Token)); // 剛打開就送出時，稍等系統版本查完
            asking.Token.ThrowIfCancellationRequested();
            for (int round = 0; ; round++)
            {
                // 查太多次或內容快到上限時，最後一次不再讓它查，直接回答
                bool more = queries && round < AiQuery.MaxRounds && messages.Sum(m => m.Text.Length) < AiClient.MaxChars * 2 / 3;
                if (queries && !more && round > 0) messages[^1] = new(true, messages[^1].Text + "\n\n（不能再查詢了，請用現有的結果回答）");
                note = await AiClient.AskAsync(local, _system.IsCompletedSuccessfully ? _system.Result : "", messages, text =>
                {
                    answer.Append(text);
                    if (sinceDrawn.ElapsedMilliseconds < 100) return; // 逐字送來時不必每個字都重畫
                    sinceDrawn.Restart();
                    Draw(answerBox, answer.ToString(), null, false);
                }, asking.Token, more);
                asking.Token.ThrowIfCancellationRequested();
                if (!more || note != null || AiQuery.Find(answer.ToString()) is not { Count: > 0 } lines) break;
                Draw(answerBox, answer.ToString(), "", true);
                RecordAnswer(answer.ToString());
                messages.Add(new(false, answer.ToString()));
                answer.Clear();
                messages.Add(new(true, await RunQueriesAsync(lines, turn, local, asking.Token)));
                ShowUsage();
                NextAnswer();
                Scroll.ScrollToEnd();
            }
        }
        catch (OperationCanceledException) { note = L.T("已停止"); failed = answer.Length == 0; }
        catch (AiException ex) { note = ex.Message; failed = true; }
        if (_asking != asking) return; // 已經開了新的對話
        _asking = null;
        UpdateSendButton();
        ShowUsage();
        Draw(answerBox, answer.ToString(), note, true);
        ExportButton.Visibility = _record.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        // 失敗的那一題不留在對話裡，問題放回輸入框，可以直接再送一次
        if (failed || answer.ToString().Trim().Length == 0)
        {
            if (InputBox.Text.Length == 0) InputBox.Text = question;
            if (_attached.Length == 0 && !_files.Any(f => f.Text != null)) { _files = files; Attach(attached); }
            return;
        }
        _history.Clear();
        _history.AddRange(messages);
        _history.Add(new(false, answer.ToString()));
        RecordAnswer(answer.ToString());
        if (note?.Length > 0) _turn.Append(note).Append("\n\n");
        _record.Append(_turn);
        ExportButton.Visibility = Visibility.Visible;
    }

    void AddQuestion(string question, string attached, IEnumerable<string> files)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        text.Inlines.Add(question);
        if (attached.Length > 0)
        {
            int lines = attached.Split('\n').Length;
            text.Inlines.Add(new System.Windows.Documents.LineBreak());
            text.Inlines.Add(new System.Windows.Documents.Run(L.F($"（附上選取的 {lines} 行）")) { FontSize = 12 });
        }
        if (string.Join(L.T("、"), files) is { Length: > 0 } names)
        {
            text.Inlines.Add(new System.Windows.Documents.LineBreak());
            text.Inlines.Add(new System.Windows.Documents.Run(L.F($"（附上檔案 {names}）")) { FontSize = 12 });
        }
        // 自己的問題靠右，跟 AI 的回答分得出來
        var bubble = new Border
        {
            Child = text, CornerRadius = new CornerRadius(12, 12, 3, 12), HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(13, 8, 13, 8), Margin = new Thickness(48, 0, 0, 12),
        };
        bubble.SetResourceReference(Border.BackgroundProperty, "AiCardBrush");
        Messages.Children.Add(bubble);
    }

    /// <summary>畫出回答：說明文字，以及每個程式碼區塊下面的按鈕（回答完才出現，避免放進只寫到一半的指令）。</summary>
    void Draw(StackPanel box, string answer, string? note, bool done)
    {
        bool atEnd = Scroll.VerticalOffset >= Scroll.ScrollableHeight - 20;
        box.Children.Clear();
        var parts = AiClient.Split(answer);
        foreach (var part in parts)
        {
            if (part.Query) continue; // 查詢另外一個一個列出來
            if (!part.Code)
            {
                var plain = Selectable(part.Text);
                plain.Margin = new Thickness(-2, 4, -2, 4); // 文字框內側有 2 的空隙，往外移才會跟其他行對齊
                box.Children.Add(plain);
                continue;
            }
            var code = Selectable(part.Text);
            code.SetResourceReference(TextBlock.FontFamilyProperty, "CodeFont");
            var content = new StackPanel();
            code.Margin = new Thickness(-2, 0, -2, 0);
            content.Children.Add(code);
            if (done)
            {
                var buttons = new WrapPanel();
                if (part.Command)
                {
                    var insert = FlatButton(L.T("放進輸入列"), () => InsertRequested?.Invoke(AiClient.CleanCommand(part.Text)));
                    insert.FontWeight = FontWeights.SemiBold;
                    insert.SetResourceReference(ForegroundProperty, "AccentTextFillColorPrimaryBrush");
                    buttons.Children.Add(insert);
                }
                buttons.Children.Add(FlatButton(L.T("複製"), () => { try { Clipboard.SetText(part.Text); } catch (ExternalException) { } }));
                var line = new Border { Child = buttons, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(-12, 10, -12, -10), Padding = new Thickness(4) };
                line.SetResourceReference(Border.BorderBrushProperty, "AiLineBrush");
                content.Children.Add(line);
            }
            box.Children.Add(Card(content));
        }
        if (note?.Length > 0) box.Children.Add(Note(note));
        else if (note == null && parts.All(x => x.Query)) box.Children.Add(Note(done ? L.T("沒有回答內容") : L.T("思考中…")));
        if (atEnd) Scroll.ScrollToEnd();
    }

    static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    static TextBlock Note(string text)
    {
        var note = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 4, 0, 4) };
        note.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return note;
    }

    /// <summary>跟終端機同底色的卡片（指令、查詢的輸出）。</summary>
    static Border Card(UIElement content)
    {
        var card = new Border { Child = content, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 6, 0, 6) };
        card.SetResourceReference(Border.BackgroundProperty, "AiTerminalBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "AiLineBrush");
        return card;
    }

    Button FlatButton(object content, Action click)
    {
        var b = new Button { Content = content, Style = (Style)FindResource("FlatButton") };
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>可以選取複製的文字。</summary>
    static TextBox Selectable(string text)
    {
        var box = new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Template = PlainTemplate, Padding = new Thickness(0), MinHeight = 0 };
        return box;
    }

    /// <summary>沒有外框與底色的文字框。</summary>
    static readonly ControlTemplate PlainTemplate = MakePlainTemplate();
    static ControlTemplate MakePlainTemplate()
    {
        var host = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost");
        host.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled); // 滾輪交給整個對話
        host.SetValue(FocusableProperty, false);
        return new ControlTemplate(typeof(TextBox)) { VisualTree = host };
    }

    static Button SmallButton(string text, Action click)
    {
        var b = new Button { Content = text, FontSize = 12, Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 6, 0) };
        b.Click += (_, _) => click();
        return b;
    }
}
