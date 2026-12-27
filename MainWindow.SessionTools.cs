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

    /// <summary>分割按鈕：右邊再開一個連到同一台的終端機；再按一次關閉右邊窗格。</summary>
    void SplitButton_Click(object sender, RoutedEventArgs e)
    {
        if (_active.Split != null) CloseSplit(_active);
        else OpenSplit(_active);
    }

    void OpenSplit(Tab tab)
    {
        if (tab.View is not SshView main || tab.Content is not Grid host || tab.Split != null) return;
        var split = new SshView(main.Profile, main.Tunnel)
        {
            VerifyHostKey = (key, label, fp) => CheckFingerprint(key, fp, L.T("SSH 主機金鑰"), label),
            AskPassphrase = () => AskKeyPassphrase(main.Profile),
            SessionName = SessionName(tab.Number, split: true),
        };
        split.ProfileChanged += () => ServerStore.Save(_servers);
        split.CloseRequested += () => CloseSplit(tab);
        split.ReconnectRequested += () => { CloseSplit(tab); OpenSplit(tab); };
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
        tab.Split = split;
        UpdateToolbar();
        _ = split.RunAsync(tab.Pass, _tunnelManager);
    }

    void CloseSplit(Tab tab)
    {
        if (tab.Split is not { } split || tab.Content is not Grid host) return;
        tab.Split = null;
        split.Close();
        foreach (var child in host.Children.OfType<UIElement>().Where(c => c != tab.View).ToList()) host.Children.Remove(child);
        host.ColumnDefinitions.Clear();
        if (_active == tab) { UpdateToolbar(); tab.View?.FocusScreen(); }
    }

    /// <summary>記錄按鈕的選單：把目前內容存成 Markdown，或從現在開始記錄。</summary>
    void LogButton_Click(object sender, RoutedEventArgs e)
    {
        if (_active.View is not SshView ssh) return;
        var menu = new ContextMenu
        {
            FontFamily = SystemFonts.MessageFontFamily, FontSize = 14,
            PlacementTarget = LogButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        void Add(string glyph, string header, Action click)
        {
            var item = new MenuItem { Header = header, Icon = MenuIcon.Of(glyph) };
            item.Click += (_, _) => click();
            menu.Items.Add(item);
        }
        if (_active.Split is SshView right)
        {
            Add("\uE74E", L.T("把左邊窗格存成 Markdown…"), () => _ = SaveTerminalAsync(ssh));
            Add("\uE74E", L.T("把右邊窗格存成 Markdown…"), () => _ = SaveTerminalAsync(right));
        }
        else Add("\uE74E", L.T("把目前內容存成 Markdown…"), () => _ = SaveTerminalAsync(ssh));
        if (ssh.LogPath != null) Add("\uE71A", L.T("停止記錄"), () => ToggleLog(ssh));
        else Add("\uE7C8", L.T("從現在開始記錄（文字檔）"), () => ToggleLog(ssh));
        LogButton.ContextMenu = menu;
        menu.Closed += (_, _) => LogButton.ContextMenu = null; // 內容跟著目前分頁，每次重新產生
        menu.IsOpen = true;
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

    void UpdateLogButton()
    {
        string? path = (_active.View as SshView)?.LogPath;
        string tip = path != null ? L.T("記錄中：") + path : L.T("存下終端機內容");
        LogButton.ToolTip = tip;
        AutomationProperties.SetName(LogButton, path != null ? L.T("存下終端機內容（記錄中）") : L.T("存下終端機內容"));
        if (path != null) LogButton.Foreground = new SolidColorBrush(Color.FromRgb(0xE2, 0x4B, 0x4A));
        else LogButton.ClearValue(ForegroundProperty);
    }

    /// <summary>指令片段選單：點一下送出並執行；最後一項編輯清單。</summary>
    void SnippetButton_Click(object sender, RoutedEventArgs e)
    {
        if (_active.View is not SshView ssh) return;
        var menu = new ContextMenu
        {
            FontFamily = SystemFonts.MessageFontFamily, FontSize = 14,
            PlacementTarget = SnippetButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        var snippets = SnippetStore.Load();
        foreach (var cmd in snippets)
        {
            // 標題用 TextBlock，指令裡的底線才不會被當成快速鍵
            var item = new MenuItem { Header = new TextBlock { Text = cmd, MaxWidth = 420, TextTrimming = TextTrimming.CharacterEllipsis },
                                      ToolTip = cmd };
            AutomationProperties.SetName(item, cmd);
            item.Click += (_, _) =>
            {
                if (VariablesDialog.Ask(this, cmd) is not { } filled || ssh.State != SessionState.Connected) { ssh.FocusScreen(); return; }
                ssh.SendCommand(filled);
                foreach (var other in BroadcastTargets(ssh)) other.SendInput(filled + "\r");
            };
            menu.Items.Add(item);
        }
        if (snippets.Count == 0) menu.Items.Add(new MenuItem { Header = L.T("還沒有指令片段"), IsEnabled = false });
        menu.Items.Add(new Separator());
        var edit = new MenuItem { Header = L.T("編輯指令片段…"), Icon = MenuIcon.Of("\uE70F") };
        edit.Click += (_, _) => new SnippetsDialog { Owner = this }.ShowDialog();
        menu.Items.Add(edit);
        menu.IsOpen = true;
    }

    void MultiRun_Click(object sender, RoutedEventArgs e) => OpenMultiRun(null);

    void GroupMultiRun_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is GroupHeader h) OpenMultiRun(h.Name);
    }

    void OpenMultiRun(string? group) =>
        new MultiRunDialog(_servers, _tunnels, _tunnelManager, KnownHostsPath, group) { Owner = this }.ShowDialog();

    void Overview_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OverviewDialog(_servers, _tunnels, _tunnelManager, KnownHostsPath) { Owner = this };
        dlg.ShowDialog();
        if (dlg.Chosen is { } server) ConnectServer(server);
    }

    // ── 截圖（VNC、RDP）────────────────────────────────────

    void ScreenshotButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            FontFamily = SystemFonts.MessageFontFamily, FontSize = 14,
            PlacementTarget = ScreenshotButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        var copy = new MenuItem { Header = L.T("複製到剪貼簿"), Icon = MenuIcon.Of("\uE8C8") };
        copy.Click += (_, _) => _ = TakeScreenshotAsync(save: false);
        var save = new MenuItem { Header = L.T("存成圖檔…"), Icon = MenuIcon.Of("\uE74E") };
        save.Click += (_, _) => _ = TakeScreenshotAsync(save: true);
        menu.Items.Add(copy);
        menu.Items.Add(save);
        menu.IsOpen = true;
    }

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
        !_broadcast || _active.View != source || !InBroadcast(source) ? []
            : Views.OfType<SshView>().Where(v => v != source && v.State == SessionState.Connected && InBroadcast(v));

    void BroadcastButton_Click(object sender, RoutedEventArgs e)
    {
        // 打開前先列出會收到的分頁：一按就會把打的字送到每一台
        if (!_broadcast)
        {
            var tabs = _tabs.Where(t => t.View is SshView { State: SessionState.Connected }).ToList();
            var choices = tabs.Select(t => new ConfirmDialog.Choice(t.Title.Text)).ToList();
            if (ConfirmDialog.Ask(this, L.T("同步輸入"),
                    L.T("打開後，你在下面勾選的任何一個 SSH 分頁打的字、貼上的內容和指令片段，都會同時送到其他勾選的分頁："),
                    L.T("開始同步輸入"), choices: choices, minChoices: 1,
                    after: L.T("全部勾選時，之後新開的 SSH 分頁也會加入。再按一次這顆按鈕就會關閉。")) != MessageBoxResult.Yes)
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

    /// <summary>按鈕變藍色；每個 SSH 終端機上方一直顯示提示（獨立一塊，不會被其他訊息蓋掉），避免忘了關。</summary>
    void ShowBroadcastState()
    {
        var terminals = Views.OfType<SshView>().Where(v => v.State == SessionState.Connected).ToList();
        if (_broadcast) BroadcastButton.Foreground = new SolidColorBrush(Color.FromRgb(0x37, 0x8A, 0xDD));
        else BroadcastButton.ClearValue(ForegroundProperty);
        string tip = _broadcast ? L.T("同步輸入到所有 SSH 分頁（目前開啟）") : L.T("同步輸入到所有 SSH 分頁（目前關閉）");
        BroadcastButton.ToolTip = tip;
        AutomationProperties.SetName(BroadcastButton, tip);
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
