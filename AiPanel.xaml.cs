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
        ShowEmpty();
    }

    async Task ShowSystemAsync()
    {
        string system = await _system;
        SystemText.Text = L.T("遠端系統：") + system;
        SystemText.Visibility = system.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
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
        if (s.ClaudeOn) ProviderBox.Items.Add(new ComboBoxItem { Content = L.T("雲端：") + (AiClient.Models.FirstOrDefault(m => m.Id == s.ClaudeModel) ?? AiClient.Models[0]).Name, Tag = false });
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
        UsageText.Text = ProviderBox.Items.Count == 0 ? L.T("還沒有開啟任何 AI，請按上面的齒輪設定。")
            : Local ? L.F($"只送到 {server}，不計費")
            : L.F($"本月約 US${used}／上限 US${limit}");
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
    }

    /// <summary>執行 AI 要求的查詢，一個一個列在對話裡（按一下看輸出），回傳要交給 AI 的結果。</summary>
    async Task<string> RunQueriesAsync(List<string> lines, StackPanel box, bool local, CancellationToken ct)
    {
        var results = new StringBuilder();
        foreach (string line in lines.Take(AiQuery.MaxPerRound))
        {
            string shown = local ? line : AiClient.Mask(line), output;
            var step = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
            box.Children.Add(step);
            Scroll.ScrollToEnd();
            if (AiQuery.Parse(line) is not { } query)
            {
                step.Children.Add(Note("✕ " + L.F($"不是允許的查詢，沒有執行：{shown}")));
                output = "（拒絕執行：不在允許的查詢清單上）";
            }
            else if (query.Reads && !await AllowReadAsync(step, shown, ct))
            {
                step.Children.Add(Note("✕ " + L.F($"沒有讀取：{shown}")));
                output = "（使用者不同意讀取）";
            }
            else
            {
                step.Children.Add(Note(L.F($"查詢中：{shown}")));
                output = await RunQuery!(query, ct);
                if (!local) output = AiClient.Mask(output);
                step.Children.Clear();
                var text = Selectable(output);
                text.FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft JhengHei UI");
                text.FontSize = 12;
                text.Margin = new Thickness(8, 6, 0, 0);
                text.Visibility = Visibility.Collapsed;
                var header = SmallButton("✓ " + shown.Replace("_", "__"), () => text.Visibility = text.IsVisible ? Visibility.Collapsed : Visibility.Visible);
                header.HorizontalAlignment = HorizontalAlignment.Left;
                header.ToolTip = L.T("按一下顯示或收起輸出");
                step.Children.Add(header);
                step.Children.Add(text);
            }
            results.Append($"<query_result command=\"{shown.Replace('"', '\'')}\">\n{Data(output)}\n</query_result>\n\n");
        }
        if (lines.Count > AiQuery.MaxPerRound) results.Append($"（一次最多 {AiQuery.MaxPerRound} 個，其他的沒有執行）");
        return results.ToString().TrimEnd();
    }

    /// <summary>查詢會讀到檔案內容時，先問使用者。</summary>
    async Task<bool> AllowReadAsync(StackPanel step, string command, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<bool>();
        var text = Selectable(command);
        text.FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft JhengHei UI");
        text.Margin = new Thickness(0, 4, 0, 8);
        var buttons = new WrapPanel();
        buttons.Children.Add(SmallButton(L.T("允許"), () => answer.TrySetResult(true)));
        buttons.Children.Add(SmallButton(L.T("不允許"), () => answer.TrySetResult(false)));
        step.Children.Add(new Border
        {
            Child = new StackPanel { Children = { Note(L.T("AI 想讀取檔案內容：")), text, buttons } }, BorderBrush = Brush("ControlStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(8),
        });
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

    /// <summary>停止正在進行的回答（關閉分頁時也會呼叫）。</summary>
    public void Stop() => _asking?.Cancel();

    void NewChat()
    {
        Stop();
        _asking = null;
        _history.Clear();
        Messages.Children.Clear();
        ShowEmpty();
        UpdateSendButton();
    }

    void ShowEmpty() => Messages.Children.Add(new TextBlock
    {
        Text = L.T("用滑鼠在終端機選取文字，就會附到這裡，按送出請 AI 解釋；也可以直接描述想做的事，讓它寫出指令。\n\n勾選「讓 AI 自己查詢這台主機」後，它會自己執行查詢指令來找答案。會更改東西的指令只會放進輸入列，要自己按 Enter 才會執行。AI 可能會答錯，執行前請先看過。"),
        TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextFillColorSecondaryBrush"),
    });

    void UpdateSendButton() => SendButton.Content = _asking != null ? L.T("停止") : L.T("送出@@AI");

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
                        L.T("送出@@AI"), mono: all, after: L.T("問題：") + question + (SystemText.IsVisible ? "\n" + SystemText.Text : ""), defaultYes: true, choices: [skip]) != MessageBoxResult.Yes) return;
                _dontAsk = skip.On;
            }
        }
        string prompt = (attached.Length > 0 ? $"<terminal_output>\n{Data(attached)}\n</terminal_output>\n\n" : "")
            + string.Concat(contents.Select(f => $"<file name=\"{string.Concat(f.Name.Where(c => c is not ('<' or '>' or '"')))}\"{(f.Cut ? " truncated=\"true\"" : "")}>\n{Data(f.Text)}\n</file>\n\n")) + question;

        if (_history.Count == 0) Messages.Children.Clear();
        AddQuestion(question, attached, contents.Select(f => f.Name));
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
    }

    void AddQuestion(string question, string attached, IEnumerable<string> files)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        text.Inlines.Add(question);
        if (attached.Length > 0)
        {
            int lines = attached.Split('\n').Length;
            text.Inlines.Add(new System.Windows.Documents.LineBreak());
            text.Inlines.Add(new System.Windows.Documents.Run(L.F($"（附上選取的 {lines} 行）")) { Foreground = Brush("TextFillColorSecondaryBrush"), FontSize = 12 });
        }
        if (string.Join(L.T("、"), files) is { Length: > 0 } names)
        {
            text.Inlines.Add(new System.Windows.Documents.LineBreak());
            text.Inlines.Add(new System.Windows.Documents.Run(L.F($"（附上檔案 {names}）")) { Foreground = Brush("TextFillColorSecondaryBrush"), FontSize = 12 });
        }
        Messages.Children.Add(new Border
        {
            Child = text, Background = Brush("SubtleFillColorSecondaryBrush"), CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 0, 8),
        });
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
            if (!part.Code) { box.Children.Add(Selectable(part.Text)); continue; }
            var code = Selectable(part.Text);
            code.FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft JhengHei UI");
            var content = new StackPanel();
            content.Children.Add(code);
            if (done)
            {
                var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
                if (part.Command) buttons.Children.Add(SmallButton(L.T("放進輸入列"), () => InsertRequested?.Invoke(AiClient.CleanCommand(part.Text))));
                buttons.Children.Add(SmallButton(L.T("複製"), () => { try { Clipboard.SetText(part.Text); } catch (ExternalException) { } }));
                content.Children.Add(buttons);
            }
            box.Children.Add(new Border
            {
                Child = content, BorderBrush = Brush("ControlStrokeColorDefaultBrush"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4), Padding = new Thickness(8), Margin = new Thickness(0, 6, 0, 6),
            });
        }
        if (note?.Length > 0) box.Children.Add(Note(note));
        else if (note == null && parts.All(x => x.Query)) box.Children.Add(Note(done ? L.T("沒有回答內容") : L.T("思考中…")));
        if (atEnd) Scroll.ScrollToEnd();
    }

    Brush Brush(string key) => TryFindResource(key) as Brush ?? Brushes.Gray;

    TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 4, 0, 0), Foreground = Brush("TextFillColorSecondaryBrush") };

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
