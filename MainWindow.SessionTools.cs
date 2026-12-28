using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace OmniHost;

/// <summary>連線中的工具：SSH 分割窗格、工作階段記錄、指令片段、截圖、同步輸入、剪貼簿。</summary>
public partial class MainWindow
{
    // ── SSH 分割窗格 ─────────────────────────────────────

    /// <summary>「分割窗格」的子選單：右邊開同一台，或清單裡的另一台 SSH。</summary>
    void FillSplit(MenuItem menu, Tab tab)
    {
        MenuItem Item(string text, ServerProfile? other)
        {
            var item = new MenuItem { Header = text.Replace("_", "__") };
            item.Click += (_, _) => Dispatcher.BeginInvoke(() => { SelectTab(tab); if (_active == tab) OpenSplit(tab, other); }); // 等選單關好再動分頁
            menu.Items.Add(item);
            return item;
        }
        Item(L.F($"這一台（{tab.View!.Profile.DisplayName}）"), null);
        foreach (var group in _servers.Where(s => s.Kind == ServerKind.Ssh && s != tab.View.Profile).GroupBy(s => s.Group).OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
        {
            menu.Items.Add(new Separator());
            if (group.Key.Length > 0) menu.Items.Add(new MenuItem { Header = group.Key.Replace("_", "__"), IsEnabled = false, FontSize = 12 });
            foreach (var s in group) Item(s.DisplayName, s);
        }
    }

    /// <summary>右邊再開一個終端機。</summary>
    /// <param name="other">連到另一台；null = 和左邊同一台（沿用密碼）。</param>
    /// <param name="ask">密碼剛被拒絕：重新問，不用存著的。</param>
    void OpenSplit(Tab tab, ServerProfile? other = null, string? pass = null, bool ask = false)
    {
        if (tab.View is not SshView main || tab.Content is not Grid host || tab.Split != null) return;
        var profile = other ?? main.Profile;
        var tunnel = main.Tunnel;
        if (other == null) pass = tab.Pass;
        else if (SideLogin(other, ask, host, pass) is { } login) (tunnel, pass) = login;
        else return;
        var split = new SshView(profile, tunnel)
        {
            VerifyHostKey = (key, label, fp) => CheckFingerprint(key, fp, L.T("SSH 主機金鑰"), label),
            AskPassphrase = () => AskKeyPassphrase(profile),
            SessionName = other != null ? SideSessionName(other) : SessionName(tab.Number, split: true) + (main.TailPath != null ? "-tail" : ""),
        };
        split.ProfileChanged += () => ServerStore.Save(_servers);
        split.CloseRequested += () => CloseSplit(tab);
        split.ReconnectRequested += () => { CloseSplit(tab); OpenSplit(tab, other, split.LogonFailed ? null : pass, split.LogonFailed); };
        split.BuildMenu = selected => TerminalMenu(tab, split, selected);
        AlertWhenCommandEnds(tab, split);
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        // 中間的分隔線可以拖曳調整左右寬度
        var splitter = new GridSplitter { Width = 5, HorizontalAlignment = HorizontalAlignment.Stretch, Cursor = Cursors.SizeWE,
                                          ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                                          Background = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A)) };
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(split, 2);
        host.Children.Add(splitter);
        host.Children.Add(split);
        (tab.Split, tab.SplitPass) = (split, pass);
        if (other != null)
        {
            // 左右不同台：上面各自寫是哪一台，免得打錯台
            host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            host.RowDefinitions.Add(new RowDefinition());
            Grid.SetRow(main, 1);
            Grid.SetRow(split, 1);
            Grid.SetRowSpan(splitter, 2);
            host.Children.Add(PaneName(tab, main, 0));
            host.Children.Add(PaneName(tab, split, 2));
            var log = tab.SplitLog = new(other, false);
            split.LoggedIn += () =>
            {
                log.Connected();
                other.LastConnected = DateTime.Now;
                ServerStore.Save(_servers);
                if (tunnel != null) TunnelStore.Save(_tunnels); // 可能更新了 tunnel 的「記住密碼」
            };
            ShowTabName(tab);
        }
        UpdateToolbar();
        _ = RunSplitAsync(split, pass, tab.SplitLog);
    }

    /// <summary>下一個 ConnectToAsync 開的分頁，登入後右邊要開哪一台。</summary>
    Guid? _nextRight;

    /// <summary>重開的分頁登入了：把右邊也開起來。</summary>
    void OpenRight(Tab tab)
    {
        if (tab.Right is not { } id || !_tabs.Contains(tab) || tab.View is not SshView { State: SessionState.Connected } main) return;
        tab.Right = null;
        if (id == main.Profile.Id) OpenSplit(tab);
        else if (_servers.FirstOrDefault(s => s.Id == id && s.Kind == ServerKind.Ssh) is { } other) OpenSplit(tab, other);
    }

    /// <summary>在分頁裡多連一台時用的跳板主機和密碼：先用開著的分頁或記住的密碼，沒有才問。null = 不連。</summary>
    (TunnelProfile? Tunnel, string? Pass)? SideLogin(ServerProfile p, bool ask, DependencyObject from, string? pass = null)
    {
        var tunnel = _tunnels.FirstOrDefault(t => t.Id == p.TunnelId);
        if (p.TunnelId != null && tunnel == null)
        {
            SetStatus(L.F($"找不到「{p.DisplayName}」設定的跳板主機，請編輯伺服器重新選擇"), DotError);
            return null;
        }
        if (p.UsesKeyFile || pass != null) return (tunnel, pass);
        if (!ask) pass = (OpenTerminal(p) is { } open ? KnownPass(open) : null) ?? (p.RememberPassword || p.AccountId != null ? p.LoadPassword() : null);
        if (pass != null) return (tunnel, pass);
        var dlg = new PasswordDialog((ask ? L.T("帳號或密碼錯誤，請重新輸入密碼。") + "\n" : "") + L.F($"連線到「{p.DisplayName}」（{p.Address}）"), false, showRemember: false) { Owner = Window.GetWindow(from) ?? this };
        return dlg.ShowDialog() == true ? (tunnel, dlg.Password) : null;
    }

    async Task RunSplitAsync(SshView split, string? pass, ConnectionLog.Session? log)
    {
        await split.RunAsync(pass, _tunnelManager);
        log?.Ended(split.EndError?.Split('\n')[0]);
    }

    /// <summary>右邊開別台時用的 tmux 工作：和那一台自己的分頁、其他分頁的右邊都不能同名，不然會接到同一個畫面。</summary>
    string SideSessionName(ServerProfile p)
    {
        var used = _tabs.Where(t => t.Split?.Profile == p).Select(t => t.Split!.SessionName).ToHashSet();
        return Enumerable.Range(1, used.Count + 1).Select(n => "omnihost-side" + (n > 1 ? $"-{n}" : "")).First(n => !used.Contains(n));
    }

    /// <summary>窗格上面的名稱列：連線狀態、哪一台，右邊的可以關閉。</summary>
    Border PaneName(Tab tab, SshView view, int column)
    {
        var dot = new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = StateBrush(view), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        view.Changed += () => dot.Fill = StateBrush(view);
        var row = new DockPanel { Children = { dot } };
        if (view == tab.Split)
        {
            var close = new Button { Content = "\uE711", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 10, Padding = new Thickness(8, 5, 8, 5),
                                     Background = Brushes.Transparent, BorderThickness = default, ToolTip = L.T("關閉右邊窗格") };
            System.Windows.Automation.AutomationProperties.SetName(close, L.T("關閉右邊窗格"));
            close.Click += (_, _) => CloseSplit(tab);
            DockPanel.SetDock(close, Dock.Right);
            row.Children.Add(close);
        }
        row.Children.Add(new TextBlock { Text = view.Profile.DisplayName, ToolTip = view.Profile.Address, FontWeight = FontWeights.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        var bar = new Border { Child = row, Height = 30, Padding = new Thickness(12, 0, 4, 0) };
        bar.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorBaseBrush"); // 後面是黑的，不能用半透明的
        Grid.SetColumn(bar, column);
        return bar;
    }

    /// <summary>分頁的名稱；右邊開著別台時兩台都寫。</summary>
    void ShowTabName(Tab tab)
    {
        tab.Title.Text = TabTitle(tab.View!, tab.Number) + (tab.Split is { } right && right.Profile != tab.View!.Profile ? " ｜ " + right.Profile.DisplayName : "");
        tab.Window?.Refresh(tab.Title.Text, StateBrush(tab.View!));
        if (_active == tab) Title = tab.Title.Text + " - OmniHost";
    }

    void CloseSplit(Tab tab)
    {
        if (tab.Split is not { } split || tab.Content is not Grid host) return;
        EndSplit(tab);
        tab.Split = null;
        foreach (var child in host.Children.OfType<UIElement>().Where(c => c != tab.View).ToList()) host.Children.Remove(child);
        host.ColumnDefinitions.Clear();
        host.RowDefinitions.Clear();
        Grid.SetRow((UIElement)tab.View!, 0);
        ShowTabName(tab);
        if (_active == tab) { UpdateToolbar(); tab.View?.FocusScreen(); }
    }

    /// <summary>中斷右邊的連線；分頁或程式要關閉時也用這個。</summary>
    static void EndSplit(Tab tab)
    {
        tab.Split?.Close();
        tab.SplitLog?.Ended(null);
        (tab.SplitLog, tab.SplitPass) = (null, null);
    }

    /// <summary>標題列的記錄按鈕（記錄中才有）：打開和分頁選單「存下終端機內容」相同的選單。</summary>
    void LogButton_Click(object sender, RoutedEventArgs e)
    {
        if (_active.View is not SshView ssh) return;
        var menu = new ContextMenu
        {
            FontFamily = Appearance.UiFont, FontSize = 14,
            PlacementTarget = LogButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        FillLog(menu, _active, ssh);
        menu.IsOpen = true;
    }

    /// <summary>把目前內容存成 Markdown，或從現在開始記錄。</summary>
    void FillLog(ItemsControl menu, Tab tab, SshView ssh)
    {
        void Add(string glyph, string header, Action click)
        {
            var item = new MenuItem { Header = header, Icon = MenuIcon.Of(glyph) };
            item.Click += (_, _) => click();
            menu.Items.Add(item);
        }
        if (tab.Split is SshView right)
        {
            Add("\uE74E", L.T("把左邊窗格存成 Markdown…"), () => _ = SaveTerminalAsync(ssh));
            Add("\uE74E", L.T("把右邊窗格存成 Markdown…"), () => _ = SaveTerminalAsync(right));
        }
        else Add("\uE74E", L.T("把目前內容存成 Markdown…"), () => _ = SaveTerminalAsync(ssh));
        if (ssh.LogPath != null) Add("\uE71A", L.T("停止記錄"), () => ToggleLog(ssh));
        else Add("\uE7C8", L.T("從現在開始記錄（文字檔）"), () => ToggleLog(ssh));
    }

    async Task SaveTerminalAsync(SshView ssh)
    {
        string text = await ssh.ExportTextAsync(); // 先取內容，選檔名時新來的輸出不算
        string name = string.Concat(ssh.Profile.DisplayName.Split(System.IO.Path.GetInvalidFileNameChars()));
        var dlg = new Microsoft.Win32.SaveFileDialog { Title = L.T("存成 Markdown"), Filter = "Markdown (*.md)|*.md", FileName = $"{name} {DateTime.Now:yyyyMMdd-HHmm}.md" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            System.IO.File.WriteAllText(dlg.FileName, text);
            ssh.ShowNotice(L.T("已存到 ") + dlg.FileName, false);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, L.T("存成 Markdown"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>開始或停止這個終端機的工作階段記錄。</summary>
    void ToggleLog(SshView ssh)
    {
        if (ssh.LogPath is { } path)
        {
            ssh.StopLog();
            ssh.ShowNotice(L.T("記錄已存到 ") + path, false);
        }
        else if (ssh.StartLog() is { } started) ssh.ShowNotice(L.T("開始記錄終端機輸出：") + started, false);
        else ssh.ShowNotice(L.T("無法建立記錄檔（文件資料夾無法寫入）"), false);
        UpdateToolbar();
    }

    /// <summary>終端機的右鍵選單：有選取文字時處理那段文字，沒有時是終端機的功能。</summary>
    ContextMenu TerminalMenu(Tab tab, SshView ssh, string selected)
    {
        var menu = new ContextMenu { FontFamily = Appearance.UiFont, FontSize = 14 };
        TextOptions.SetTextFormattingMode(menu, TextFormattingMode.Display);
        UseOpaqueMenuWindow(menu);
        MenuItem Item(string glyph, string header, Action? click, bool enabled = true, string keys = "")
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled, InputGestureText = keys, Icon = MenuIcon.Of(glyph) };
            if (click != null) item.Click += (_, _) => Dispatcher.BeginInvoke(click); // 等選單關好再做
            menu.Items.Add(item);
            return item;
        }
        bool live = ssh.State == SessionState.Connected;
        string text = selected.Trim();
        if (text.Length > 0)
        {
            bool oneLine = !text.Contains('\n');
            Item("\uE8C8", L.T("複製"), () => ssh.CopySelection(selected), keys: "Ctrl+Shift+C");
            Item("\uE77F", L.T("貼上"), ssh.PasteClipboard, live, "Ctrl+Shift+V");
            Item("\uE751", L.T("放進輸入列"), () => ssh.PutInInput(text), live && oneLine); // 多行會立刻執行，不提供
            menu.Items.Add(new Separator());
            Item("\uE721", L.T("搜尋這段文字"), () => ssh.OpenSearch(text), oneLine);
            if (AiSettings.Current.Enabled) Item("\uE8BD", L.T("問 AI 助理"), () => ssh.AskAi(selected), live, "Ctrl+Shift+A");
            if (RemotePathIn(text) is { } path) Item("\uE8B7", L.T("在檔案（SFTP）開啟"), () => OpenCounterpart(tab, path, ssh));
            return menu;
        }
        Item("\uE77F", L.T("貼上"), ssh.PasteClipboard, live, "Ctrl+Shift+V");
        Item("\uE8B3", L.T("全選"), ssh.SelectAll);
        menu.Items.Add(new Separator());
        if (live) FillSnippets(Item("\uE943", L.T("指令片段"), null), tab, ssh);
        Item("\uE721", L.T("搜尋"), () => ssh.OpenSearch(), keys: "Ctrl+Shift+F");
        Item("\uE75C", L.T("清除畫面"), ssh.ClearScreen);
        return menu;
    }

    /// <summary>選取的文字是遠端的完整路徑（/ 或 ~ 開頭、沒有空白）時回傳路徑，不是就回傳 null。</summary>
    internal static string? RemotePathIn(string text)
    {
        text = text.Trim().Trim('"', '\'', '`', ',', ';', ':', '(', ')');
        return (text == "~" || text.StartsWith('/') || text.StartsWith("~/")) && !text.Any(char.IsWhiteSpace) ? text : null;
    }

    /// <summary>指令片段選單：點一下送出並執行；最後一項編輯清單。</summary>
    void FillSnippets(ItemsControl menu, Tab tab, SshView ssh)
    {
        SnippetMenu.Fill(menu, cmd =>
        {
            SelectTab(tab); // 同步輸入只從目前的分頁送出
            if (VariablesDialog.Ask(this, cmd) is not { } filled || ssh.State != SessionState.Connected) { ssh.FocusScreen(); return; }
            ssh.SendCommand(filled);
            foreach (var other in BroadcastTargets(ssh)) other.SendInput(filled + "\r");
        });
        menu.Items.Add(new Separator());
        var edit = new MenuItem { Header = L.T("編輯指令片段…"), Icon = MenuIcon.Of("\uE70F") };
        edit.Click += (_, _) => new SnippetsDialog { Owner = this }.ShowDialog();
        menu.Items.Add(edit);
    }

    void MultiRun_Click(object sender, RoutedEventArgs e) => OpenMultiRun(null);

    void GroupMultiRun_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is GroupHeader h) OpenMultiRun(h.Name);
    }

    /// <summary>「多台執行」分頁：只開一個，已經開著就切過去；從群組打開時改勾那一組。</summary>
    void OpenMultiRun(string? group)
    {
        if (_tabs.FirstOrDefault(t => t.Content is MultiRunView) is { } open)
        {
            SelectTab(open);
            if (group != null) ((MultiRunView)open.Content).Reopen(group);
        }
        else SelectTab(AddTab(L.T("多台執行"), new MultiRunView(_servers, _tunnels, _tunnelManager, KnownHostsPath, group), closable: true, icon: MultiRunIcon));
    }

    const string MultiRunIcon = "\uE756"; // 和選單的「對多台主機執行指令」相同

    // ── 截圖（VNC、RDP）────────────────────────────────────

    /// <param name="owner">獨立視窗截圖時的視窗與畫面；省略 = 主視窗目前的分頁。</param>
    async Task TakeScreenshotAsync(bool save, Window? owner = null, ISessionView? view = null)
    {
        owner ??= this;
        view ??= _active.View;
        if (view == null) return;
        // 選單、浮出的標題列、小按鈕都收起來再擷取（RDP 是從螢幕擷取，蓋到就會拍進去）
        TitleBarPopup.IsOpen = false;
        ShowHandle(false);
        await Task.Delay(250);
        var image = view.CaptureScreen();
        if (_titleHidden) ShowHandle(IsActive);
        if (image == null) { MessageBox.Show(owner, L.T("無法擷取遠端畫面。"), L.T("截圖"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        if (!save)
        {
            try { Clipboard.SetImage(image); SetStatus(L.T("已複製遠端畫面到剪貼簿"), DotOk); }
            catch (ExternalException) { MessageBox.Show(owner, L.T("剪貼簿被其他程式占用，請再試一次。"), L.T("截圖"), MessageBoxButton.OK, MessageBoxImage.Warning); }
            return;
        }
        var name = string.Concat(view.Profile.DisplayName.Split(System.IO.Path.GetInvalidFileNameChars()));
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = L.T("儲存截圖"),
            FileName = $"{name} {DateTime.Now:yyyyMMdd-HHmmss}.png",
            Filter = L.T("PNG 圖檔|*.png"),
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        };
        if (dlg.ShowDialog(owner) != true) return;
        try
        {
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
            using var file = File.Create(dlg.FileName);
            encoder.Save(file);
            SetStatus(L.T("已儲存截圖：") + System.IO.Path.GetFileName(dlg.FileName), DotOk);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(owner, L.T("無法儲存截圖：") + ex.Message, L.T("截圖"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ── 同步輸入（同時對多台 SSH 下指令）──────────────────

    bool _broadcast;
    /// <summary>同步輸入只限這幾台伺服器的分頁（打開時有取消勾選的）；null = 全部，之後新開的也加入。記伺服器而不是分頁，重新連線後還是算在內。</summary>
    HashSet<ServerProfile>? _broadcastOnly;

    bool InBroadcast(SshView v) => _broadcastOnly == null || _broadcastOnly.Contains(v.Profile);

    /// <summary>同步輸入打開時，從 source 打的字要轉送到的其他已連線 SSH 終端機分頁（source 自己不在同步的範圍裡就不轉送）。</summary>
    IEnumerable<SshView> BroadcastTargets(SshView source) =>
        !_broadcast || _active.View != source || source.TailPath != null || !InBroadcast(source) ? []
            : Views.OfType<SshView>().Where(v => v != source && v.State == SessionState.Connected && v.TailPath == null && InBroadcast(v));

    void ToggleBroadcast()
    {
        // 打開前先列出會收到的分頁：一按就會把打的字送到每一台
        if (!_broadcast)
        {
            var tabs = _tabs.Where(t => t.View is SshView { State: SessionState.Connected, TailPath: null }).ToList();
            var choices = tabs.Select(t => new ConfirmDialog.Choice(t.Title.Text)).ToList();
            if (ConfirmDialog.Ask(this, L.T("同步輸入"),
                    L.T("打開後，你在下面勾選的任何一個 SSH 分頁打的字、貼上的內容和指令片段，都會同時送到其他勾選的分頁："),
                    L.T("開始同步輸入"), choices: choices, minChoices: 1,
                    after: L.T("全部勾選時，之後新開的 SSH 分頁也會加入。再選一次「同步輸入」就會關閉。")) != MessageBoxResult.Yes)
            {
                _active.View?.FocusScreen();
                return;
            }
            // 同一台伺服器開了好幾個分頁、只取消其中一個時，那一台整台都不算（寧可少送，不要送到取消勾選的分頁）
            _broadcastOnly = choices.All(c => c.On) ? null
                : [.. tabs.Where((_, i) => choices[i].On).Select(t => t.View!.Profile).Except(tabs.Where((_, i) => !choices[i].On).Select(t => t.View!.Profile))];
        }
        _broadcast = !_broadcast;
        ShowBroadcastState();
        _active.View?.FocusScreen();
    }

    /// <summary>每個 SSH 終端機上方一直顯示提示（獨立一塊，不會被其他訊息蓋掉），避免忘了關。</summary>
    void ShowBroadcastState()
    {
        var terminals = Views.OfType<SshView>().Where(v => v.State == SessionState.Connected).ToList();
        int count = terminals.Count(InBroadcast);
        foreach (var v in terminals)
            v.ShowBroadcast(!_broadcast || !InBroadcast(v) ? null
                : _broadcastOnly == null ? L.F($"同步輸入中：打的字會送到全部 {count} 個 SSH 分頁") : L.F($"同步輸入中：打的字會送到選取的 {count} 個 SSH 分頁"));
    }

    // ── 剪貼簿 ───────────────────────────────────────────

    [DllImport("user32.dll")]
    static extern bool AddClipboardFormatListener(IntPtr hwnd);

    const int WM_CLIPBOARDUPDATE = 0x031D;

    /// <summary>本機複製的文字送到所有已連線的分頁，切換分頁後也能直接貼上。</summary>
    void SendLocalClipboard()
    {
        if (ClipboardSync.IsChecked != true) return;
        string? text = null;
        try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); }
        catch (ExternalException) { } // 剪貼簿被其他程式鎖住時略過
        if (text == null || text == _lastRemoteClipboard) return;
        foreach (var v in Views.OfType<VncView>()) v.SendClipboard(text); // RDP 由元件自己處理剪貼簿
    }

    void SetLocalClipboard(string text)
    {
        if (ClipboardSync.IsChecked != true) return;
        _lastRemoteClipboard = text;
        try { Clipboard.SetText(text); }
        catch (ExternalException) { }
    }
}
