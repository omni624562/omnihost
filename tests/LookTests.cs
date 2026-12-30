using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using OmniHost;

/// <summary>選單細節、強調色、設定視窗、圓角內容區。</summary>
static class LookTests
{
    static async Task ShotMenu(ContextMenu menu, string name)
    {
        // 測試時別的視窗搶走焦點，選單會自己關掉：再開一次
        for (int i = 0; i < 5 && !menu.IsOpen; i++) { menu.IsOpen = true; await Task.Delay(300); }
        if (PresentationSource.FromVisual(menu) is HwndSource shown) T.Shot(shown.Handle, name);
        menu.IsOpen = false;
        await Task.Delay(100);
    }

    static Color Of(object brush) => ((SolidColorBrush)brush).Color;

    public static async Task Run(MainWindow w)
    {
        w.Width = 1000;
        await Menus(w);
        await Home(w);
        await Accents(w);
        await Frame(w);
        await Settings(w); // 最後會鎖定，放在最後
    }

    /// <summary>滑鼠移到分頁上的樣子。不動使用者的滑鼠，直接改控制項的「滑鼠在上面」狀態。</summary>
    static async Task TabHover(MainWindow w)
    {
        T.Section("滑鼠移到分頁上");
        var key = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        static IEnumerable<DependencyObject> Tree(DependencyObject o) => Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(o)).Select(i => VisualTreeHelper.GetChild(o, i)).SelectMany(c => Tree(c).Prepend(c));
        object home = T.Tabs(w)[0], tab = T.Tabs(w).Last();
        var header = (Border)T.Fld(tab, "Header")!;
        var pill = (Border)T.Fld(tab, "Hover")!;
        var close = Tree(header).OfType<Button>().Last();
        var circle = Tree(close).OfType<System.Windows.Shapes.Ellipse>().Single();
        T.Ok(!pill.IsVisible, "正在看的分頁不加底色");
        T.Inv(w, "SelectTab", home);
        w.UpdateLayout();
        T.Ok(pill.IsVisible && pill.Opacity == 0, "滑鼠不在上面：沒有底色");
        header.SetValue(key, true);
        T.Ok(pill.Opacity > 0 && circle.Opacity == 0, "滑鼠在分頁上：有底色，× 沒有圓形");
        var at = close.TransformToAncestor(header).TransformBounds(new Rect(close.RenderSize));
        var around = pill.TransformToAncestor(header).TransformBounds(new Rect(pill.RenderSize));
        T.Ok(around.Contains(at) && pill.CornerRadius.TopLeft == 8 && around.Top >= 2 && around.Bottom <= header.ActualHeight - 2, "底色包住 ×，四角是圓的，上下留空隙");
        T.Ok(System.Windows.Shell.WindowChrome.GetIsHitTestVisibleInChrome(header), "整個分頁都收得到滑鼠");
        await Task.Delay(100);
        T.Shot(w, "tab-hover");
        close.SetValue(key, true);
        T.Ok(pill.Opacity > 0 && circle.Opacity > 0 && circle.ActualWidth == circle.ActualHeight, "滑鼠在 × 上：分頁底色還在，× 多一個圓形");
        await Task.Delay(100);
        T.Shot(w, "tab-hover-close");
        header.SetValue(key, false);
        close.SetValue(key, false);
        T.Ok(pill.Opacity == 0 && circle.Opacity == 0, "滑鼠離開：都不見");
        header.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        T.Ok(T.Fld(w, "_active") == tab, "按 × 旁邊的空隙也會切到這個分頁");
    }

    static async Task Frame(MainWindow w)
    {
        T.Section("分頁和外框連成一區");
        var frame = (ContentFrame)T.Fld(w, "Frame")!;
        var host = (Grid)T.Fld(w, "ContentHost")!;
        var root = (FrameworkElement)T.Fld(w, "Root")!;
        Rect Place(FrameworkElement e) => e.TransformToAncestor(root).TransformBounds(new Rect(e.RenderSize));
        T.Ok(frame.Margin == new Thickness(0) && Math.Abs(Place(frame).Top - 40) < 1, "首頁：內容直接接在分頁下面");
        if (await UiTests.ConnectSsh(w) is not SshView ssh) return;
        await Task.Delay(500);
        var content = (FrameworkElement)T.Fld(T.Tabs(w).Last(), "Content")!;
        var header = (Border)T.Fld(T.Tabs(w).Last(), "Header")!;
        T.Ok(content.Margin == new Thickness(3) && Of(frame.Background) == ssh.TerminalColor, "終端機往內縮 3，四個角是終端機的底色");
        T.Ok(Math.Abs(Place(frame).Top - 46) < 1 && Math.Abs(Place(header).Bottom - 40) < 0.6, "沒有工具列：畫面直接接在分頁下面，只留 6 的外圍");
        T.Ok(Of(header.Background) == Of(((Panel)root).Background), "分頁和外圍同一個顏色");
        T.Ok(Math.Abs(Place(frame).Right - root.ActualWidth + 6) < 1, "畫面四周留 6");
        T.Ok(host.Clip is RectangleGeometry { RadiusX: 7 } clip && Math.Abs(clip.Rect.Width - host.ActualWidth) < 1, "內容照圓角切");
        w.Width = 900;
        await Task.Delay(200);
        T.Ok(Math.Abs(((RectangleGeometry)host.Clip).Rect.Width - host.ActualWidth) < 1, "改變視窗大小後重新切");
        await TabHover(w);
        await TabMenus(w, ssh);
        // SSH 圖示：黑底的 >_，不是 Windows 的 C:\
        static IEnumerable<DependencyObject> Tree(DependencyObject o) => Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(o)).Select(i => VisualTreeHelper.GetChild(o, i)).SelectMany(c => Tree(c).Prepend(c));
        bool Terminal(DependencyObject o) => Tree(o).OfType<SshIcon>().Any(i => i.IsVisible) && !Tree(o).OfType<TextBlock>().Any(b => b.IsVisible && b.Text == "\uE756");
        T.Ok(Terminal(header), "分頁的 SSH 圖示是終端機符號");
        T.Inv(w, "SelectTab", T.Tabs(w)[0]);
        await Task.Delay(300);
        T.Ok(Terminal((DependencyObject)T.Fld(T.Tabs(w)[0], "Content")!), "首頁磚的 SSH 圖示是終端機符號");
        T.Eq(ssh.Profile.TileText, T.Tr("已連線 · ") + "SSH", "已連線的磚：寫法和其他磚一樣，不列「終端機」");
        T.Shot(w, "icon-home");
        T.Inv(w, "SelectTab", T.Tabs(w).Last());
        await Task.Delay(200);
        var dialog = new ServerDialog(ssh.Profile, [], []) { Owner = w, ShowActivated = false };
        dialog.Show();
        await Task.Delay(300);
        T.Shot(dialog, "icon-dialog");
        // 顏色標籤：整列都點得到，不是只有圓點和字
        ((ListBox)T.Fld(dialog, "Sections")!).SelectedIndex = 3;
        var colors = (ComboBox)T.Fld(dialog, "ColorBox")!;
        for (int i = 0; i < 3 && colors.ItemContainerGenerator.ContainerFromIndex(6) is not ComboBoxItem { IsVisible: true }; i++) { colors.IsDropDownOpen = true; await Task.Delay(400); }
        var missed = new List<string>();
        for (int i = 0; i < colors.Items.Count; i++)
        {
            var item = (ComboBoxItem)colors.ItemContainerGenerator.ContainerFromIndex(i);
            var popup = (UIElement)PresentationSource.FromVisual(item).RootVisual;
            foreach (double y in new[] { 0.15, 0.5, 0.85 })
            foreach (double x in new[] { 0.04, 0.5, 0.95 })
                if (popup.InputHitTest(item.TranslatePoint(new Point(item.ActualWidth * x, item.ActualHeight * y), popup)) is not Visual hit || !(hit == item || item.IsAncestorOf(hit))) missed.Add($"{i}@{x},{y}");
        }
        T.Eq(string.Join(" ", missed), "", "顏色標籤整列都能用滑鼠點");
        T.Shot(((System.Windows.Interop.HwndSource)PresentationSource.FromVisual((Visual)colors.ItemContainerGenerator.ContainerFromIndex(0))).Handle, "color-list");
        colors.IsDropDownOpen = false;
        dialog.Close();
        // RDP、VNC：外圍是視窗的底色，沒有黑邊
        foreach (var kind in new[] { ServerKind.Vnc, ServerKind.Rdp })
        {
            var p = new ServerProfile { Name = kind.ToString(), Kind = kind, Host = "127.0.0.1" };
            ISessionView view = kind == ServerKind.Vnc ? new VncView(p, null) : new RdpView(p, null);
            var box = new Grid { Background = Brushes.White };
            frame.Show(view, box, full: false);
            T.Ok(Of(frame.Background) == Of(((Panel)root).Background) && box.Margin == new Thickness(0) && frame.CornerRadius.TopLeft == (kind == ServerKind.Vnc ? 8 : 0), kind + "：外圍是視窗的底色，沒有黑邊");
        }
        T.Inv(w, "UpdateFrame");
        foreach (var (name, s) in new[] { ("default", new Appearance.Settings("light")), ("dark", new("dark")), ("forest", new("light", Palette: "forest")), ("purple", new("light", Accent: "#7A4FC4")) })
        {
            Appearance.Set(s);
            foreach (object tab in new[] { T.Tabs(w)[0], T.Tabs(w).Last() })
            {
                T.Inv(w, "SelectTab", tab);
                await Task.Delay(250);
                T.Shot(w, $"frame-{name}-{(tab == T.Tabs(w)[0] ? "home" : "ssh")}");
            }
        }
        T.Inv(w, "SelectTab", T.Tabs(w)[0]);
        T.Ok(Of(frame.Background) == Appearance.TerminalBack, "回到首頁：底色是視窗底色");
        foreach (var p in Palettes.All)
            foreach (var c in new[] { p.Light, p.Dark })
                T.Ok(Palettes.Contrast(Appearance.Strip(c)!.Value, c.Back) >= 1.2, $"{p.Key}：標題列和目前的分頁分得出來（{Palettes.Contrast(Appearance.Strip(c)!.Value, c.Back):0.00}）");
        ContextMenu round = null!;
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler((m, _) => round = (ContextMenu)m));
        var handle = (System.Windows.Controls.Primitives.Popup)T.Fld(w, "HandlePopup")!;
        handle.IsOpen = true; // 選單從圓鈕旁邊打開，圓鈕要先在畫面上
        await Task.Delay(100);
        T.Inv(w, "OpenHandleMenu");
        await T.Until(() => round != null, 5);
        var settings = round.Items.OfType<MenuItem>().Single(m => m.Items.Count > 0);
        T.Ok(settings.Items.OfType<MenuItem>().Select(m => m.Header is TextBlock t ? t.Text : (string)m.Header).SequenceEqual(((Button)T.Fld(w, "SettingsButton")!).ContextMenu!.Items.OfType<MenuItem>().Where(m => !m.IsCheckable).Select(m => (string)m.Header)), "圓鈕選單的「設定」和齒輪面板的項目相同（開關磚除外）");
        T.Ok(settings.Items[0] is MenuItem && settings.Items.OfType<Separator>().Count() == 1, "子選單沒有多出來的分隔線");
        // 分頁名稱和其他項目對齊、目前分頁的標記、分組與順序
        double X(MenuItem m) => ((FrameworkElement)m.Header).TranslatePoint(new Point(), round).X;
        var rows = round.Items.OfType<MenuItem>().ToList();
        T.Ok(rows.Max(X) - rows.Min(X) < 1, $"圓鈕選單的文字全部對齊（{rows.Min(X):0.#}～{rows.Max(X):0.#}）");
        T.Eq(string.Join(",", rows.Select(m => m.FontSize).Distinct()), "14", "字一樣大");
        T.Eq(rows.Count(m => m.Icon is Grid { Children.Count: 2 } && Of(m.Background) == Of((Brush)w.FindResource("AccentFillColorDefaultBrush"))), 1, "只有目前的分頁有短線和強調色底");
        T.Ok(rows[^1].Header is TextBlock last && last.Text == T.Tr("最小化") || T.Fld(T.Fld(w, "_active")!, "View") != null, "首頁沒有「中斷連線」，最後是最小化");
        foreach (string theme in new[] { "light", "dark" })
            foreach (string palette in new[] { "", "forest" })
            {
                Appearance.Set(new(theme, Palette: palette));
                T.Inv(w, "SelectTab", T.Tabs(w).Last());
                round.IsOpen = false;
                handle.IsOpen = true; // 測試時別的視窗搶走焦點，圓鈕與選單會自己關掉
                T.Inv(w, "OpenHandleMenu");
                for (int i = 0; i < 5; i++) { await Task.Delay(200); if (round.IsOpen) break; handle.IsOpen = round.IsOpen = true; }
                if (PresentationSource.FromVisual(round) is HwndSource shown) T.Shot(shown.Handle, $"round-{theme}{palette}");
                if (PresentationSource.FromVisual((Visual)handle.Child) is HwndSource pill) T.Shot(pill.Handle, $"pill-{theme}{palette}");
                T.Has(string.Join("|", round.Items.OfType<MenuItem>().TakeLast(2).Select(m => ((TextBlock)m.Header).Text)), T.Tr("最小化") + "|" + T.Tr("中斷連線"), "最後兩項是最小化、中斷連線");
            }
        settings = round.Items.OfType<MenuItem>().Single(m => m.Items.Count > 0);
        settings.Items.OfType<MenuItem>().Single(m => ((TextBlock)m.Header).Text == T.Tr("所有設定…")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Task.Delay(200);
        T.Ok(T.Fld(w, "_settings") is SettingsWindow { IsVisible: true }, "從圓鈕選單也能打開設定視窗");
        round.IsOpen = handle.IsOpen = false;
        ((SettingsWindow)T.Fld(w, "_settings")!).Close();
        // 全螢幕：不真的放大視窗，只看框的樣子
        frame.Show(ssh, content, full: true);
        T.Ok(frame.Margin == new Thickness(0) && frame.BorderThickness == new Thickness(0) && host.Clip == null && content.Margin == new Thickness(0), "全螢幕：不留框，畫面用滿整個螢幕");
        T.Inv(w, "SelectTab", T.Tabs(w).Last());
        T.Eq(frame.Margin, new Thickness(6), "離開全螢幕：框回來");
        Appearance.Set(new());
    }

    /// <summary>連線的功能都在分頁的右鍵選單裡。</summary>
    static async Task TabMenus(MainWindow w, SshView ssh)
    {
        T.Section("分頁的右鍵選單");
        object tab = T.Tabs(w).Last();
        var header = (FrameworkElement)T.Fld(tab, "Header")!;
        string Names(object t) => string.Join("|", T.TabMenu(w, t).Select(m => (string)m.Header));
        string Want(params string[] zh) => string.Join("|", zh.Select(z => T.Tr(z)));
        string[] common = ["重新連線", "再開一個分頁", "移到獨立視窗", "關閉其他分頁", "關閉右邊的分頁", "中斷連線並關閉分頁"];
        T.Eq(Names(tab), Want(["搜尋", "指令片段", "分割窗格", "同步輸入", "存下終端機內容", "開啟這台的檔案（SFTP）", "全螢幕", .. common]), "SSH 分頁的功能");
        T.Eq(Of(T.TabMenu(w, tab)[^1].Foreground), Of(Application.Current.FindResource("SystemFillColorCriticalBrush")), "中斷連線是紅字，在最後");
        foreach (string theme in new[] { "light", "dark" })
        {
            Appearance.Set(new(theme));
            T.Inv(w, "FillTabMenu", tab);
            await ShotMenu(header.ContextMenu!, "menu-tab-" + theme);
        }
        Appearance.Set(new());

        var web = (Microsoft.Web.WebView2.Wpf.WebView2)T.Fld(ssh, "Web")!;
        async Task<string> Js(string code) => await web.CoreWebView2.ExecuteScriptAsync(code);
        await Js("term.write('\\r\\nneedle one needle\\r\\n\u4e2d\u6587needle\\r\\n')");
        T.PickTab(w, tab, "搜尋");
        await Task.Delay(500);
        T.Eq(await Js("search.style.display"), "\"flex\"", "選單打開搜尋框");
        await Js("q.value = 'needle'; q.dispatchEvent(new Event('input'))");
        await Task.Delay(300);
        T.Eq(await Js("count.textContent"), "\"3 / 3\"", "找到三個，從最下面開始");
        T.Eq(await Js("marks.filter(m => m.color === '#6b5200').map(m => m.x + ':' + m.width).join()"), "\"0:6,11:6,4:6\"", "每一個都加底色，全形字的位置也對");
        T.Shot(w, "search");
        await Js("closeSearch()");
        await Task.Delay(300);
        T.Eq(await Js("marks.filter(m => m.color === '#6b5200').length"), "0", "關閉搜尋後底色拿掉");

        T.PickSplit(w, tab);
        T.Ok(await T.Until(() => T.Fld(tab, "Split") is SshView, 5), "可以分割窗格");
        T.Ok(Names(tab).Contains(T.Tr("關閉右邊窗格")), "分割後變成「關閉右邊窗格」");
        T.PickTab(w, tab, "關閉右邊窗格");
        T.Ok(await T.Until(() => T.Fld(tab, "Split") == null, 5), "關閉右邊窗格");

        // 右鍵點的不是目前的分頁：先切過去再做
        var log = (Button)T.Fld(w, "LogButton")!;
        T.Eq(log.Visibility, Visibility.Collapsed, "沒有記錄時，標題列沒有記錄按鈕");
        T.Inv(w, "SelectTab", T.Tabs(w)[0]);
        T.PickSplit(w, tab);
        T.Ok(await T.Until(() => T.Fld(w, "_active") == tab && T.Fld(tab, "Split") != null, 5), "在別的分頁上按右鍵選功能，會先切到那個分頁");
        T.Inv(w, "CloseSplit", tab);

        // 只設定路徑，不真的開始記錄：記錄檔會寫進使用者的「文件」資料夾
        void Logging(string? path) { typeof(SshView).GetProperty("LogPath")!.SetValue(ssh, path); T.Inv(w, "UpdateToolbar"); }
        Logging("C:\\log.txt");
        await Task.Delay(500);
        T.Ok(log.IsVisible && ((string)log.ToolTip).Contains(ssh.LogPath!), "記錄中：標題列出現紅色的記錄按鈕");
        T.Shot(w, "tab-logging");
        Logging(null);
        T.Eq(log.Visibility, Visibility.Collapsed, "停止記錄後按鈕收起來");
    }

    /// <summary>畫面上看得到的設定（名稱）。</summary>
    static List<string> Shown(SettingsWindow d)
    {
        d.UpdateLayout();
        var found = new List<string>();
        void Walk(DependencyObject o)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++)
            {
                var c = VisualTreeHelper.GetChild(o, i);
                if (c is HeaderedContentControl { IsVisible: true } row) found.Add((string)row.Header);
                else Walk(c);
            }
        }
        Walk(d.Pages);
        return found;
    }

    static async Task Search(SettingsWindow d, Action<System.Windows.Controls.Primitives.ButtonBase> click, Func<string[]> saved)
    {
        T.Section("搜尋設定");
        Appearance.Set(new("light", Palette: "forest"));
        d.Sections.SelectedIndex = 3;
        var before = Shown(d);
        void Type(string text) { d.SearchBox.Text = text; d.UpdateLayout(); }
        List<string> Paths() => [.. d.Pages.Children.Cast<Panel>().Where(p => p.IsVisible).Select(p => p.Children.OfType<TextBlock>().First()).Select(OverviewView.Shown)];
        Type(T.Lang == "en" ? "notif" : "通知");
        T.Ok(Shown(d).Contains(T.Tr("主機有狀況時通知")) && !Shown(d).Contains(T.Tr("字級")) && d.Sections.SelectedIndex == -1, "只列出符合的設定");
        T.Eq(d.Found.Text, T.Tr("找到 {0} 項").Split("||")[^1].Replace("{0}", Shown(d).Count.ToString()), "寫出找到幾項");
        T.Ok(Paths().Contains($"{T.Tr("程式@@分區")} › {T.Tr("通知與監看")}"), "依分區列出：" + string.Join("、", Paths()));
        await Task.Delay(300);
        T.Shot(d, "settings-search");
        // 中英文的同義詞都找得到，不分介面語言
        foreach (var (word, name) in new[] { ("滑鼠", "按右鍵跳出選單"), ("Font", "字級"), ("字體", "介面字型"), ("dark", "程式外觀"), ("palette", "強調色"), ("斷線", "背景分頁提醒"), ("tray", "關閉視窗時縮到通知區"), ("clipboard", "同步剪貼簿（VNC）"),
                                             ("notepad", "編輯遠端檔案的程式"), ("密碼", "共用登入帳號"), ("備份", "匯出伺服器清單"), ("ollama", "AI 助理"), ("ＸＸ", ""), ("ssh copy", "按右鍵跳出選單") })
        {
            Type(word);
            var shown = Shown(d);
            if (name == "") T.Ok(shown.Count == 0 && d.Found.Text == T.Tr("找不到「{0}」").Replace("{0}", word), "找不到時說明");
            else if (word != "palette") T.Ok(shown.Contains(T.Tr(name)), $"「{word}」找得到「{T.Tr(name)}」（共 {shown.Count} 項）");
            else T.Ok(d.PaletteCards.IsVisible && !shown.Contains(T.Tr(name)), "配色卡片也找得到，沒有名稱的區塊不會漏");
        }
        T.Eq(string.Join(",", SettingSearch.Marks("SSH ssh sshd", ["ssh", "SSHD"])), "(0, 3),(4, 3),(8, 4)", "標出每一處，取最長的詞");
        Type(T.Tr("剪貼簿"));
        bool was = saved()[1] == "1";
        click(d.ClipboardSync);
        T.Ok(d.ClipboardSync.IsVisible && saved()[1] == (was ? "0" : "1"), "開關可以直接在結果裡改");
        click(d.ClipboardSync);
        Appearance.Set(new("dark", Palette: "forest"));
        Type("ssh");
        await Task.Delay(300);
        T.Shot(d, "settings-search-dark");
        Type("ai");
        T.Ok(Shown(d).Contains(T.Tr("AI 助理")) && !d.AiForm.IsVisible && !d.SaveAi.IsVisible, "AI 助理要按儲存：結果只列一項，帶你過去");
        T.Inv(d, "GoAi_Click", null, null);
        T.Ok(d.AiForm.IsVisible && d.SaveAi.IsVisible && d.SearchBox.Text == "" && !d.Found.IsVisible && d.Sections.SelectedIndex == 7, "按「前往」到 AI 助理，並清掉搜尋");
        T.Eq(Shown(d).Count, 0, "只在搜尋結果出現的那一項藏起來");
        d.Sections.SelectedIndex = 3;
        Type("vnc");
        Type("");
        T.Ok(Shown(d).SequenceEqual(before) && d.Sections.SelectedIndex == 3 && d.Pages.Children.OfType<FrameworkElement>().Count(p => p.IsVisible) == 1, "清掉搜尋文字：回到原本那一頁，設定都在");
        d.Width = d.MinWidth;
        d.Height = d.MinHeight;
        await Task.Delay(200);
        foreach (int i in new[] { 3, 7 }) { d.Sections.SelectedIndex = i; await Task.Delay(150); T.Shot(d, "settings-small-" + i); T.Ok(((FrameworkElement)d.Pages.Children[i]).ActualWidth <= d.PageScroll.ViewportWidth, $"最小的視窗，第 {i + 1} 頁寬度放得下"); }
        (d.Width, d.Height) = (840, 680);
        Appearance.Set(new());
    }

    static async Task Panel(MainWindow w, SettingsWindow d, ContextMenu menu, Func<string[]> saved)
    {
        T.Section("主機總覽的設定兩邊同步");
        var watch = (HostWatch)T.Fld(w, "_watch")!;
        var view = new OverviewView([], [], (TunnelManager)T.Fld(w, "_tunnelManager")!, "", watch);
        var (interval, notify) = ((ComboBox)T.Fld(view, "Interval")!, (System.Windows.Controls.Primitives.ToggleButton)T.Fld(view, "Notify")!);
        T.Ok(d.WatchInterval.SelectedIndex == 0 && !d.WatchNotifyRow.IsEnabled && d.WatchNotify.IsChecked == true, "一開始不自動更新，通知的開關不能按");
        d.WatchInterval.SelectedIndex = 2;
        T.Ok(watch.Minutes == 5 && interval.SelectedIndex == 2 && d.WatchNotifyRow.IsEnabled && notify.IsEnabled, "在設定改間隔：立刻生效，總覽分頁跟著變");
        typeof(System.Windows.Controls.Primitives.ButtonBase).GetMethod("OnClick", T.F, [])!.Invoke(d.WatchNotify, null);
        T.Ok(!watch.Notify && notify.IsChecked == false && watch.Minutes == 5, "在設定關掉通知：總覽分頁跟著變，間隔不動");
        interval.SelectedIndex = 0;
        T.Ok(watch.Minutes == 0 && d.WatchInterval.SelectedIndex == 0 && !watch.Notify, "在總覽分頁改：設定視窗跟著變");
        T.Inv(view, "Stop");
        watch.Set(0, true);
        T.Ok(notify.IsChecked == false && d.WatchNotify.IsChecked == true, "關掉的總覽分頁不再跟著變");
        T.Section("齒輪快速面板");
        Task Press(MenuItem m) { typeof(MenuItem).GetMethod("OnClick", T.F, [])!.Invoke(m, null); return Task.Delay(100); } // 選單項目的 Click 在畫面更新之後才送出
        MenuItem Tile(string name) => (MenuItem)T.Fld(w, name)!;
        foreach (var (name, line, toggle) in new[] { ("QuickClipboard", 1, d.ClipboardSync), ("QuickFollow", 2, d.FollowWindowSize), ("QuickStatus", 13, d.ShowHostStatus), ("QuickAlerts", 14, d.TabAlerts) })
        {
            bool before = saved()[line] == "1";
            T.Ok(Tile(name).IsChecked == before, name + "：顯示目前的設定");
            await Press(Tile(name));
            T.Ok(saved()[line] == (before ? "0" : "1") && toggle.IsChecked == !before, name + "：立刻存檔，開著的設定視窗跟著變");
            await Press(Tile(name));
            T.Ok(saved()[line] == (before ? "1" : "0") && Tile(name).IsChecked == before, name + "：再按一次還原");
        }
        ((Option)T.Fld(w, "IdleLock")!).IsChecked = true;
        T.Ok(Tile("QuickLock").IsChecked, "閒置自動鎖定：跟著設定");
        await Press(Tile("QuickLock"));
        T.Ok(!Tile("QuickLock").IsChecked && saved()[10] == "0", "關掉閒置自動鎖定");
        foreach (string theme in new[] { "light", "dark" })
        {
            Appearance.Set(new(theme, Palette: theme == "dark" ? "" : "forest"));
            await ShotMenu(menu, "panel-" + theme);
            T.Eq(Tile("QuickDark").IsChecked, theme == "dark", "深色磚顯示目前的外觀：" + theme);
        }
        menu.PlacementTarget = (Button)T.Fld(w, "SettingsButton")!;
        for (int i = 0; i < 5 && !menu.IsOpen; i++) { menu.IsOpen = true; await Task.Delay(300); }
        var tiles = menu.Items.OfType<MenuItem>().Where(m => m.IsCheckable).ToList();
        T.Ok(tiles.Select(m => Math.Round(m.TranslatePoint(new Point(), menu).Y)).Distinct().Count() == 2 && tiles.All(m => m.ActualWidth == 110), "六個開關排成兩列、每列三個");
        foreach (var t in tiles.Select(m => (Tile: m, Text: Inside(m).OfType<TextBlock>().Last())))
        {
            var need = new TextBlock { Text = t.Text.Text, FontSize = 12, FontFamily = t.Text.FontFamily, TextWrapping = TextWrapping.Wrap };
            need.Measure(new Size(t.Text.ActualWidth + 0.5, double.PositiveInfinity));
            T.Ok(need.DesiredSize.Height <= 34, $"磚的文字最多兩行（{t.Text.Text}：{need.DesiredSize.Height:0}）");
        }
        await Press(Tile("QuickDark"));
        T.Ok(Appearance.Current.Theme == "light" && !Appearance.IsDark && (string)((ComboBoxItem)d.Themes.SelectedItem).Tag == "light", "按深色磚：換成淺色，設定視窗跟著變");
        await Press(Tile("QuickDark"));
        T.Ok(Appearance.Current.Theme == "dark" && Appearance.IsDark, "再按一次換成深色");
        T.Eq(menu.Items.OfType<MenuItem>().Last().InputGestureText, AboutDialog.Version, "「關於」右邊是版本號");
        menu.IsOpen = false;
        Appearance.Set(new());
    }

    static IEnumerable<DependencyObject> Inside(DependencyObject o)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++)
        {
            var c = VisualTreeHelper.GetChild(o, i);
            yield return c;
            foreach (var x in Inside(c)) yield return x;
        }
    }

    static async Task Settings(MainWindow w)
    {
        T.Section("設定視窗");
        SettingsWindow? Window() => (SettingsWindow?)T.Fld(w, "_settings");
        void Click(System.Windows.Controls.Primitives.ButtonBase b)
        {
            // 和使用者按一下相同：開關先切換再觸發 Click
            typeof(System.Windows.Controls.Primitives.ButtonBase).GetMethod("OnClick", T.F, [])!.Invoke(b, null);
        }
        string[] Saved() => System.IO.File.ReadAllLines(System.IO.Path.Combine(T.Data, "settings.txt"));
        var menu = ((Button)T.Fld(w, "SettingsButton")!).ContextMenu!;
        menu.Items.OfType<MenuItem>().Single(m => (string)m.Header == T.Tr("所有設定…")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var d = Window()!;
        T.Ok(d is { IsVisible: true }, "齒輪面板的「所有設定…」打開設定視窗");
        T.Inv(w, "Settings_Click", null, null);
        T.Ok(Application.Current.Windows.OfType<SettingsWindow>().Count() == 1, "再按一次不會多開一個");
        T.Eq(d.Pages.Children.Count, d.Sections.Items.Count, "每個分區都有一頁");
        T.Eq(string.Join(",", d.Sections.Items.Cast<ListBoxItem>().Select((s, i) => (s.Tag, i)).Where(s => s.Tag != null).Select(s => s.Tag + ":" + s.i)),
             $"{T.Tr("程式@@分區")}:0,{T.Tr("連線@@分區")}:3,{T.Tr("管理@@分區")}:6", "左邊分成三群");
        for (int i = 0; i < d.Pages.Children.Count; i++)
            T.Eq(((Panel)d.Pages.Children[i]).Children.OfType<TextBlock>().First().Text, System.Windows.Automation.AutomationProperties.GetName((ListBoxItem)d.Sections.Items[i]!), $"第 {i + 1} 頁的標題和左邊相同");
        T.Eq(d.Shortcuts.Children.Count, 7, "快速鍵頁有三組");

        foreach (string theme in new[] { "light", "dark" })
            foreach (string palette in new[] { "", "forest" })
            {
                if (theme == "dark" && palette == "") continue;
                Appearance.Set(new(theme, Palette: palette));
                for (int i = 0; i < d.Pages.Children.Count; i++)
                {
                    d.Sections.SelectedIndex = i;
                    await Task.Delay(120);
                    var shown = d.Pages.Children.OfType<FrameworkElement>().Where(p => p.IsVisible).ToList();
                    if (palette == "") T.Ok(shown.Count == 1 && shown[0] == d.Pages.Children[i] && shown[0].ActualWidth <= d.PageScroll.ViewportWidth, $"第 {i + 1} 頁：一次只顯示一頁，寬度放得下");
                    T.Shot(d, $"settings-{theme}{palette}-{i}");
                }
            }

        // 設定檔的行號：同步剪貼簿 1、解析度 2、重開分頁 8、主機狀態 13、背景提醒 14、右鍵選單 17
        foreach (var (name, line) in new[] { ("ClipboardSync", 1), ("FollowWindowSize", 2), ("RestoreTabs", 8), ("ShowHostStatus", 13), ("TabAlerts", 14), ("TerminalMenuOn", 17) })
        {
            var toggle = (System.Windows.Controls.Primitives.ToggleButton)T.Fld(d, name)!;
            var option = (Option)T.Fld(w, name)!;
            bool before = option.IsChecked;
            T.Ok(toggle.IsChecked == before, name + "：顯示目前的設定");
            Click(toggle);
            T.Ok(option.IsChecked != before && Saved()[line] == (before ? "0" : "1"), name + "：立刻套用並存檔");
            Click(toggle);
            T.Ok(option.IsChecked == before && toggle.IsChecked == before && Saved()[line] == (before ? "1" : "0"), name + "：再按一次還原");
        }
        // 通知區圖示在測試程式裡建不起來，只檢查開關有接上
        ((Option)T.Fld(w, "CloseToTray")!).IsChecked = true;
        T.Ok(d.CloseToTray.IsChecked == true, "CloseToTray：開關跟著設定");
        ((Option)T.Fld(w, "CloseToTray")!).IsChecked = false;
        ((Option)T.Fld(w, "IdleLock")!).IsChecked = true;
        T.Ok(d.IdleLock.IsChecked == true, "程式改了設定，開關跟著變（沒通過 Windows Hello 時會退回）");
        Click(d.IdleLock);
        T.Ok(d.IdleLock.IsChecked == false && Saved()[10] == "0", "關掉自動鎖定");

        await Search(d, Click, Saved);
        await Panel(w, d, menu, Saved);

        string language = Saved()[12];
        d.Languages.SelectedIndex = 0;
        T.Ok(Saved()[12] == "" && d.StatusText.IsVisible && d.StatusText.Text == T.Tr("重新啟動 OmniHost 後會換成新的語言。"), "換語言：存檔並說明要重新啟動");
        d.Languages.SelectedItem = d.Languages.Items.OfType<ComboBoxItem>().Single(i => (string)i.Tag == language);
        T.Eq(Saved()[12], language, "語言選回來");

        T.Inv(w, "ExportTo", System.IO.Path.Combine(T.Data, "list.json"), null, false, false);
        T.Has(d.StatusText.Text, "2", "匯出後在設定視窗說明結果");
        _ = w.Dispatcher.BeginInvoke(() => Click(d.Accounts));
        AccountsDialog? accounts = null;
        await T.Until(() => (accounts = Application.Current.Windows.OfType<AccountsDialog>().FirstOrDefault(x => x.IsLoaded)) != null, 5);
        T.Ok(accounts?.Owner == d, "從設定打開的對話框在設定視窗上面");
        T.Inv(w, "Lock");
        await Task.Delay(300);
        T.Ok(Window() == null && !Application.Current.Windows.OfType<AccountsDialog>().Any(), "鎖定時關掉設定視窗和它打開的對話框");
        Appearance.Set(new());
    }

    static async Task Home(MainWindow w)
    {
        T.Section("首頁：清單檢視與最近連線");
        var servers = T.Servers(w).ToList();
        var list = (ItemsControl)T.Fld(w, "ServerList")!;
        var recent = (ItemsControl)T.Fld(w, "RecentList")!;
        var section = (FrameworkElement)T.Fld(w, "RecentSection")!;
        var view = (Button)T.Fld(w, "ViewButton")!;
        var all = (List<ServerProfile>)T.Fld(w, "_servers")!;
        var added = Enumerable.Range(1, 5).Select(i => new ServerProfile
        {
            Name = "host-" + i, Host = "127.0.0." + (20 + i), Kind = (ServerKind)(i % 3), Port = ServerProfile.DefaultPort((ServerKind)(i % 3)), User = i % 3 == 2 ? "pi" : "",
            Group = i > 3 ? "Lab" : "", ColorTag = i == 2 ? "red" : "", Note = i == 1 ? "note" : "", LastConnected = i == 5 ? null : DateTime.Now.AddDays(-i + 1),
        }).ToList();
        all.AddRange(added);
        T.Inv(w, "RefreshServers");
        await Task.Delay(200);
        T.Ok(section.IsVisible && recent.Items.Count <= 5 && recent.Items.Cast<ServerProfile>().Select(s => s.LastConnected).SequenceEqual(recent.Items.Cast<ServerProfile>().Select(s => s.LastConnected).OrderDescending()), "最近連線：最多五台，新的在前");
        T.Ok(!recent.Items.Contains(added[4]), "沒連過的不列");
        double Height() => ((FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(added[0])).ActualHeight;
        double tile = Height();
        foreach (string theme in new[] { "light", "dark" })
        {
            Appearance.Set(new(theme));
            T.Inv(w, "SetListView", false);
            await Task.Delay(300);
            T.Shot(w, "home-tiles-" + theme);
            view.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Task.Delay(300);
            T.Shot(w, "home-list-" + theme);
        }
        T.Ok(tile > 100 && Height() < 50, $"清單檢視一台一行（{tile:0} → {Height():0}）");
        T.Ok(Math.Abs(((FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(added[0])).ActualWidth - list.ActualWidth) < 1, "每一行和視窗同寬");
        T.Eq((string)view.ToolTip, T.Tr("改用磚顯示"), "按鈕寫的是按了會變成哪一種");
        double old = w.Width;
        w.Width = 560;
        await Task.Delay(300);
        T.Shot(w, "home-list-narrow");
        w.Width = old;
        T.Inv(w, "SaveSettings");
        var saved = System.IO.File.ReadAllLines(System.IO.Path.Combine(T.Data, "settings.txt"));
        T.Ok(saved[15] == "1" && saved[16] == "1", "清單檢視與最近連線的開關有存檔");
        var box = (TextBox)T.Fld(w, "SearchBox")!;
        box.Text = "host-1";
        await Task.Delay(100);
        T.Ok(!section.IsVisible && list.Items.Count == 1, "搜尋時不顯示最近連線");
        box.Text = "";
        var show = (MenuItem)T.Fld(w, "ShowRecent")!;
        show.IsChecked = false;
        T.Inv(w, "RefreshServers");
        T.Ok(!section.IsVisible, "可以關掉最近連線");
        show.IsChecked = true;
        all.RemoveAll(added.Contains);
        T.Inv(w, "SetListView", false);
        T.Inv(w, "RefreshServers");
        Appearance.Set(new());
    }

    static async Task Accents(MainWindow w)
    {
        T.Section("強調色");
        Color Now(string key) => Of(Application.Current.FindResource(key));
        string bad = "";
        foreach (string palette in Palettes.All.Select(p => p.Key).Prepend(""))
            foreach (string theme in new[] { "light", "dark" })
                foreach (string accent in new[] { "", "#2E7D4F", "#0B7F6C", "#7A4FC4", "#C23A78", "#B8520F", "#FFFF00", "#FFFFFF", "#000000", "#808080" })
                {
                    Appearance.Set(new(theme, Palette: palette, Accent: accent));
                    if (accent == "") continue;
                    double button = Palettes.Contrast(Now("AccentFillColorDefaultBrush"), Now("TextOnAccentFillColorPrimaryBrush")),
                           text = Palettes.Contrast(Now("AccentTextFillColorPrimaryBrush"), Now("SolidBackgroundFillColorBaseBrush"));
                    if (button < 4.5 || text < 4.5) bad += $"{palette}/{theme}/{accent} {button:0.0} {text:0.0}；";
                }
        T.Eq(bad, "", "每種配色、深淺與強調色：按鈕的字和強調文字都看得清楚");
        Appearance.Set(new("light", Accent: "#7A4FC4"));
        T.Eq(Now("AccentFillColorDefaultBrush").ToString(), "#FF7A4FC4", "夠清楚的顏色照原樣用");
        T.Eq(Now("SelectedRowBrush"), Now("AccentFillColorDefaultBrush"), "檔案的選取列也跟著自選的強調色");
        T.Eq(Now("SolidBackgroundFillColorBaseBrush").ToString(), "#FFF3F3F3", "只選強調色時，其他維持 Windows 原色");
        T.Has(System.IO.File.ReadAllText(System.IO.Path.Combine(T.Data, "appearance.json")), "#7A4FC4", "強調色有存檔");
        foreach (var (name, s) in new[] { ("purple", new Appearance.Settings("light", Accent: "#7A4FC4")), ("forest-pink-dark", new("dark", Palette: "forest", Accent: "#C23A78")) })
        {
            Appearance.Set(s);
            await Task.Delay(200);
            T.Shot(w, "accent-" + name);
        }
        var d = new SettingsWindow { Owner = w };
        d.Sections.SelectedIndex = 1;
        d.Show();
        var row = ((Panel)T.Fld(d, "Accents")!).Children.OfType<RadioButton>().ToList();
        T.Ok(row.Single(r => r.IsChecked == true).Tag is "#C23A78", "視窗顯示目前的強調色");
        T.Inv(d, "PickAccent", "#123456");
        T.Ok(row[^1] is { IsVisible: true, IsChecked: true }, "自己挑的強調色也列成一個色票");
        T.Shot(d, "accent-dialog");
        row[0].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        T.Ok(Appearance.Current.Accent == "" && Now("AccentFillColorDefaultBrush").ToString() == "#FF5CC08A" && !row[^1].IsVisible, "「跟著配色」：回到配色原本的強調色");
        d.Close();
        Appearance.Set(new());
    }

    static async Task Menus(MainWindow w)
    {
        T.Section("選單");
        foreach (string theme in new[] { "light", "dark" })
        {
            Appearance.Set(new(theme));
            var red = Of(Application.Current.FindResource("SystemFillColorCriticalBrush"));
            var menu = (ContextMenu)w.FindResource("ServerMenu");
            menu.DataContext = T.Servers(w).Single(s => s.IsSsh);
            menu.PlacementTarget = w;
            await ShotMenu(menu, "menu-server-" + theme);
            var items = menu.Items.OfType<MenuItem>().ToList();
            T.Ok(items.All(i => i.Icon is TextBlock { Text.Length: 1 }), "伺服器選單每一項都有圖示");
            T.Ok(items.Where(i => Of(i.Foreground) == red).Select(i => (string)i.Header).SequenceEqual([T.Tr("刪除…")]), "只有「刪除…」是紅字");
            var settings = ((Button)T.Fld(w, "SettingsButton")!).ContextMenu!;
            await ShotMenu(settings, "menu-settings-" + theme);
            T.Eq(Of(Application.Current.FindResource("MenuBarItemBackgroundSelected")), Of(Application.Current.FindResource("AccentFillColorDefaultBrush")), "滑過的底色和按鈕是同一個強調色");
            T.Eq(Of(settings.Background), Of(Application.Current.FindResource("ContextMenuBackground")), "換了深淺後，打開過的選單也跟著換");
        }
        Appearance.Set(new());
    }
}
