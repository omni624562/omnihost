using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace OmniHost;

/// <summary>分頁：新增、切換、關閉、拖曳、右鍵選單與工具列狀態。</summary>
public partial class MainWindow
{
    // ── 分頁 ─────────────────────────────────────────────

    IEnumerable<ISessionView> Views => _tabs.Where(t => t.View != null).Select(t => t.View!);

    /// <summary>頁籤色條跟著伺服器的顏色標籤（編輯伺服器改了顏色時也呼叫）。</summary>
    static void UpdateTabColor(Tab tab)
    {
        if (tab.ColorStrip == null) return;
        var brush = tab.View?.Profile.ColorBrush;
        tab.ColorStrip.Background = brush;
        tab.ColorStrip.Visibility = brush != null ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <param name="iconOnly">只顯示圖示（首頁），名稱放在提示裡。</param>
    /// <param name="kind">連線分頁的類型圖示與顏色（同首頁磚），右下角小點顯示連線狀態。</param>
    Tab AddTab(string title, FrameworkElement content, bool closable, string? icon = null, bool iconOnly = false,
               (string glyph, string brushKey)? kind = null)
    {
        var titleText = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 180,
                                        TextTrimming = TextTrimming.CharacterEllipsis };
        var row = new DockPanel(); // 圖示在左，名稱用剩下的寬度（分頁縮短時名稱顯示「…」）
        Ellipse? dot = null;
        if (icon != null)
            row.Children.Add(new TextBlock { Text = icon, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                                             FontSize = 14, VerticalAlignment = VerticalAlignment.Center,
                                             Margin = new Thickness(0, 0, iconOnly ? 0 : 8, 0) });
        else
        {
            var badge = new Grid { Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            if (kind is { } k)
            {
                var type = MenuIcon.Of(k.glyph, 15, (Brush)FindResource(k.brushKey));
                type.Margin = new Thickness(0, 0, 3, 2);
                badge.Children.Add(type);
            }
            dot = kind == null
                ? new Ellipse { Width = 8, Height = 8 }
                : new Ellipse { Width = 7, Height = 7, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
            badge.Children.Add(dot);
            row.Children.Add(badge);
        }
        TextBlock? bell = null;
        if (closable)
        {
            bell = new TextBlock { Text = "\uEA8F", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12,
                                   Foreground = DotBusy, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 2, 0), Visibility = Visibility.Collapsed };
            DockPanel.SetDock(bell, Dock.Right);
            row.Children.Add(bell);
        }
        if (!iconOnly) row.Children.Add(titleText);

        // 標題用透明按鈕，滑鼠、鍵盤與協助工具都能選取分頁；在標題列裡要設 IsHitTestVisibleInChrome 才點得到
        var select = new Button
        {
            Content = row, Style = (Style)FindResource("TabButton"),
            Padding = new Thickness(iconOnly ? 10 : 12, 0, closable ? 4 : (iconOnly ? 10 : 12), 0),
            ToolTip = title,
        };
        AutomationProperties.SetName(select, L.T("分頁 ") + title);
        // 左欄至少留圖示的寬度：分頁很窄時先蓋掉關閉鈕，免得想切換分頁卻按到關閉
        var headerRow = new Grid { VerticalAlignment = VerticalAlignment.Center };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { MinWidth = closable ? 42 : 0 });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.Children.Add(select);
        // 連線分頁的頁籤上緣有顏色標籤色條（伺服器沒設定顏色時隱藏）
        var hover = new Border { Style = (Style)FindResource("TabHover") };
        var headerGrid = new Grid();
        headerGrid.Children.Add(hover);
        headerGrid.Children.Add(headerRow);
        Border? strip = null;
        if (closable)
        {
            strip = new Border { Height = 3, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 0, 8, 0),
                                 CornerRadius = new CornerRadius(0, 0, 2, 2), IsHitTestVisible = false, Visibility = Visibility.Collapsed };
            headerGrid.Children.Add(strip);
        }
        // 作用中的頁籤往下接到內容外圍，底部兩側用弧角接過去；沒選到的是透明的，看不到弧角
        var header = new Border
        {
            Margin = new Thickness(iconOnly ? 8 : 0, 0, 2, 0), // 首頁左邊留弧角的位置
            CornerRadius = new CornerRadius(8, 8, 0, 0),
            Height = 34,
            Child = headerGrid,
        };
        System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(header, true); // 整個分頁都收得到滑鼠，底色才不會移到邊上就不見
        foreach (bool left in new[] { true, false })
        {
            var curve = new Path
            {
                Data = Geometry.Parse(left ? "M8,0 L8,8 L0,8 A8,8 0 0 0 8,0 Z" : "M0,0 L0,8 L8,8 A8,8 0 0 1 0,0 Z"),
                Margin = left ? new Thickness(-8, 0, 0, 0) : new Thickness(0, 0, -8, 0), IsHitTestVisible = false,
                HorizontalAlignment = left ? HorizontalAlignment.Left : HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            };
            curve.SetBinding(Shape.FillProperty, new System.Windows.Data.Binding(nameof(Border.Background)) { Source = header });
            headerGrid.Children.Add(curve);
        }

        var tab = new Tab { Header = header, Title = titleText, Dot = dot, Content = content, View = content as ISessionView,
                            Select = select, Hover = hover, ColorStrip = strip, Bell = bell };
        UpdateTabColor(tab);
        select.Click += (_, _) => SelectTab(tab);
        header.MouseLeftButtonUp += (_, _) => { if (_active != tab) SelectTab(tab); }; // × 旁邊的空隙：按鈕自己處理掉的不會傳到這裡
        if (closable)
        {
            var close = new Button
            {
                Content = "", Style = (Style)FindResource("TabCloseButton"),
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 9,
                Margin = new Thickness(0, 0, 6, 0), ToolTip = L.T("關閉分頁"),
            };
            close.SetResourceReference(ForegroundProperty, "TextFillColorSecondaryBrush"); // 深色標題列時跟著變
            AutomationProperties.SetName(close, L.T("關閉 ") + title);
            close.Click += (_, _) => UserCloseTab(tab);
            Grid.SetColumn(close, 1);
            headerRow.Children.Add(close);
            EnableTabDrag(tab);
            EnableTabMenu(tab);
            EnableTabPreview(tab);
        }

        _tabs.Add(tab);
        TabStrip.Children.Add(header);
        if (_active != null) PaintTitle(); // 建立首頁時還沒有
        if (content.Parent == null) ContentHost.Children.Add(content);
        return tab;
    }

    /// <summary>
    /// 拖曳頁籤調整順序（首頁固定在最前面）。拖曳中的頁籤抓著滑鼠，不能把它移出再放回（會失去滑鼠），
    /// 所以改成把旁邊的頁籤一格一格換到另一邊。
    /// </summary>
    void EnableTabDrag(Tab tab)
    {
        Point? start = null;
        bool dragging = false, off = false; // off = 已拖離標題列，放開就移到獨立視窗
        var header = tab.Header;
        void End()
        {
            dragging = off = false;
            ShowDetachHint(false);
            start = null;
            header.Opacity = 1;
        }
        header.PreviewMouseLeftButtonDown += (_, e) => { start = e.GetPosition(TabStrip); dragging = false; };
        header.PreviewMouseMove += (_, e) =>
        {
            if (start is not { } s || e.LeftButton != MouseButtonState.Pressed) { start = null; return; }
            var p = e.GetPosition(TabStrip);
            if (!dragging)
            {
                if (Math.Abs(p.X - s.X) < 8 && Math.Abs(p.Y - s.Y) < 16) return;
                dragging = true;
                if (_active != tab) SelectTab(tab);
                header.CaptureMouse(); // 頁籤上的按鈕失去滑鼠，放開時不會觸發點擊
                header.Opacity = 0.8;
            }
            off = tab.View != null && IsOffTitleBar(e.GetPosition(TitleBar));
            ShowDetachHint(off);
            if (off) return;
            // 目標位置：滑鼠左邊有幾個其他頁籤（中線為準；在獨立視窗裡的不算）
            int target = _tabs.Skip(1).Count(t => t != tab && t.Window == null &&
                t.Header.TranslatePoint(new Point(t.Header.ActualWidth / 2, 0), TabStrip).X < p.X);
            int cur = _tabs.IndexOf(tab);
            int Left() => _tabs.Take(cur).Skip(1).Count(t => t.Window == null);
            while (Left() != target)
            {
                int other = Left() > target ? cur - 1 : cur + 1;
                var o = _tabs[other];
                _tabs.RemoveAt(other);
                _tabs.Insert(cur, o);
                TabStrip.Children.Remove(o.Header);
                TabStrip.Children.Insert(cur, o.Header);
                cur = other;
            }
        };
        header.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (dragging)
            {
                e.Handled = true;
                bool detach = off;
                var at = System.Windows.Forms.Cursor.Position;
                header.ReleaseMouseCapture();
                if (detach) Dispatcher.BeginInvoke(() => DetachTab(tab, new Point(at.X, at.Y))); // 等滑鼠事件處理完再搬
            }
            End();
        };
        // 只看頁籤自己失去滑鼠：開始拖曳時裡面的按鈕也會失去滑鼠，那個事件會傳上來，不能當成拖曳結束
        header.LostMouseCapture += (_, e) => { if (dragging && e.OriginalSource == header) End(); };
    }

    /// <summary>分頁右鍵選單，連線的功能都在這裡。選項依當下的分頁決定，所以每次打開前重建。</summary>
    void EnableTabMenu(Tab tab)
    {
        var menu = new ContextMenu { FontFamily = Appearance.UiFont, FontSize = 14 }; // 字型與圓鈕選單相同
        TextOptions.SetTextFormattingMode(menu, TextFormattingMode.Display);
        UseOpaqueMenuWindow(menu);
        tab.Header.ContextMenu = menu;
        tab.Header.ContextMenuOpening += (_, _) => FillTabMenu(tab);
    }

    void FillTabMenu(Tab tab)
    {
        var menu = tab.Header.ContextMenu;
        menu.Items.Clear();
        MenuItem Item(string glyph, string header, Action? click, bool enabled = true, bool check = false, string keys = "", ItemsControl? parent = null)
        {
            var item = new MenuItem
            {
                Header = header, IsEnabled = enabled, IsChecked = check, InputGestureText = keys,
                Icon = glyph.Length > 0 && !check ? MenuIcon.Of(glyph) : null, // 有圖示時看不到打勾
            };
            if (click != null) item.Click += (_, _) => Dispatcher.BeginInvoke(click); // 等選單關好再動分頁
            (parent ?? menu).Items.Add(item);
            return item;
        }
        void CloseOthers()
        {
            var others = _tabs.Where(t => t != _home && t != tab && t.Window == null).ToList();
            var right = _tabs.Skip(_tabs.IndexOf(tab) + 1).Where(t => t.Window == null).ToList();
            Item("", L.T("關閉其他分頁"), () => { if (ConfirmClose(others)) CloseTabs(others, tab); }, others.Count > 0);
            Item("", L.T("關閉右邊的分頁"), () => { if (ConfirmClose(right)) CloseTabs(right, tab); }, right.Count > 0);
            menu.Items.Add(new Separator());
        }
        if (tab.View is not { } view) // 多台執行
        {
            CloseOthers();
            Item("\uE711", L.T("關閉分頁"), () => UserCloseTab(tab));
            return;
        }
        // 對畫面做的事先切到這個分頁，右鍵點的可能是別的分頁
        Action Here(Action act) => () => { SelectTab(tab); if (_active == tab) act(); };

        bool live = view.State == SessionState.Connected;
        if (view is SshView ssh)
        {
            if (live)
            {
                Item("\uE721", L.T("搜尋"), Here(() => ssh.OpenSearch()), keys: "Ctrl+Shift+F");
                FillSnippets(Item("\uE943", L.T("指令片段"), null), tab, ssh);
                if (AiSettings.Current.Enabled) Item("\uE8BD", L.T("AI 助理"), Here(ssh.ToggleAi), keys: "Ctrl+Shift+A");
            }
            if (tab.Split != null) Item("\uE8A0", L.T("關閉右邊窗格"), Here(() => CloseSplit(tab)));
            else if (live) FillSplit(Item("\uE8A0", L.T("分割窗格"), null), tab);
            if (live) Item("\uEC05", L.T("同步輸入"), Here(ToggleBroadcast), check: _broadcast);
            if (live || ssh.LogPath != null) FillLog(Item("\uE7C8", L.T("存下終端機內容"), null), tab, ssh);
        }
        else if (view is VncView or RdpView)
        {
            if (live && !IsViewOnly(view.Profile)) Item("\uE765", L.T("送出 Ctrl+Alt+Del"), Here(SendCtrlAltDel));
            if (live)
            {
                var shot = Item("\uE722", L.T("截圖"), null);
                Item("\uE8C8", L.T("複製到剪貼簿"), Here(() => _ = TakeScreenshotAsync(save: false)), parent: shot);
                Item("\uE74E", L.T("存成圖檔…"), Here(() => _ = TakeScreenshotAsync(save: true)), parent: shot);
            }
            if (view is VncView) Item("", L.T("唯讀（只看畫面，不操作）"), () => ToggleViewOnly(view.Profile), check: view.Profile.ViewOnly);
        }
        if (view.Profile.HasFiles || view is SftpView)
            Item(view is SftpView ? "\uE756" : "\uE8B7", view is SftpView ? L.T("開啟這台的終端機") : L.T("開啟這台的檔案（SFTP）"), () => OpenCounterpart(tab));
        if (IsScreen(view))
            Item(_fullscreen ? "\uE73F" : "\uE740", _fullscreen ? L.T("離開全螢幕") : L.T("全螢幕"), _fullscreen ? ExitFullscreen : Here(EnterFullscreen), keys: "Ctrl+Alt+Enter");
        menu.Items.Add(new Separator());

        Item("\uE72C", L.T("重新連線"), () => { if (ConfirmClose([tab])) ReconnectTab(tab); });
        if (view.Profile.IsSsh) Item("\uE710", L.T("再開一個分頁"), () => OpenAnother(tab));
        Item("\uE8A7", L.T("移到獨立視窗"), () => DetachTab(tab));
        if (view.Profile.Temporary) Item("\uE74E", L.T("儲存到伺服器清單…"), () => SaveTemporary(view.Profile));
        menu.Items.Add(new Separator());

        CloseOthers();
        // 中斷連線用紅字，跟其他項目分開，免得誤按
        Item("\uE7E8", view.State switch { SessionState.Connecting => L.T("取消連線"), SessionState.Ended => L.T("關閉分頁"), _ => L.T("中斷連線並關閉分頁") }, () => UserCloseTab(tab))
            .SetResourceReference(ForegroundProperty, "SystemFillColorCriticalBrush");
    }

    /// <summary>同一台 SSH 再開一個分頁（終端機或檔案，和這個分頁相同），放在旁邊；連線中的話沿用密碼。</summary>
    void OpenAnother(Tab tab)
    {
        if (tab.View is { Profile.IsSsh: true } view)
            _ = ConnectToAsync(view.Profile, view is SftpView, knownPass: KnownPass(tab), at: _tabs.IndexOf(tab) + 1);
    }

    /// <summary>這台開著的終端機分頁（優先用連線成功的，可以沿用密碼）。</summary>
    Tab? OpenTerminal(ServerProfile p) => _tabs.Where(t => t.View is SshView { State: not SessionState.Ended, TailPath: null } v && v.Profile == p)
        .OrderByDescending(t => t.View!.State == SessionState.Connected).FirstOrDefault();

    /// <summary>磚的選單「再開一個分頁」：這台已經有開著的終端機時才出現（點磚是切過去）。</summary>
    void ServerOpenAnother_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ServerProfile p && OpenTerminal(p) is { } tab) OpenAnother(tab);
    }

    /// <summary>「＋」旁邊的箭頭：同一台再開一個分頁、連到別台，或把開著的分頁存成組合。</summary>
    void NewTabMenuButton_Click(object sender, RoutedEventArgs e)
    {
        var tab = _active;
        var menu = new ContextMenu
        {
            FontFamily = Appearance.UiFont, FontSize = 14, // 不沿用按鈕的圖示字型，文字會變成方框
            PlacementTarget = NewTabMenuButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        UseOpaqueMenuWindow(menu);
        if (tab.View is { Profile: { IsSsh: true, DisplayName: var name } })
        {
            var again = new MenuItem { Header = L.F($"再開一個：{name}").Replace("_", "__"), Icon = MenuIcon.Of("\uE710") };
            again.Click += (_, _) => Dispatcher.BeginInvoke(() => OpenAnother(tab)); // 等選單關好再動分頁
            menu.Items.Add(again);
        }
        var other = new MenuItem { Header = L.T("新連線"), Icon = MenuIcon.Of("\uE703") };
        other.Click += (_, _) => Dispatcher.BeginInvoke(OpenQuickConnect);
        menu.Items.Add(other);
        var save = new MenuItem { Header = L.T("把目前的分頁存成組合…"), Icon = MenuIcon.Of("\uE74E"), IsEnabled = SavableTabs().Count > 0 };
        save.Click += (_, _) => Dispatcher.BeginInvoke(SaveTabsAsSet);
        menu.Items.Add(save);
        menu.IsOpen = true;
    }

    /// <summary>目前連線成功的分頁才沿用密碼；沒連上的可能是密碼打錯，要重新詢問。</summary>
    static string? KnownPass(Tab tab) => tab.View?.State == SessionState.Connected ? tab.Pass : null;

    /// <summary>中斷後在原本的位置重新連線。</summary>
    void ReconnectTab(Tab tab)
    {
        if (tab.View is not { } view || !_tabs.Contains(tab)) return;
        string? pass = KnownPass(tab);
        int index = _tabs.IndexOf(tab);
        CloseTab(tab);
        _ = ConnectToAsync(view.Profile, view is SftpView, knownPass: pass, at: index, number: tab.Number, openPath: (view as SshView)?.TailPath);
    }

    /// <summary>一次關閉多個分頁；目前的分頁也在裡面時，先切到 keep。</summary>
    void CloseTabs(List<Tab> tabs, Tab keep)
    {
        if (tabs.Contains(_active)) SelectTab(keep);
        RememberClosed(tabs.Where(_tabs.Contains));
        foreach (var t in tabs.Where(_tabs.Contains)) CloseTab(t);
    }

    void SelectTab(Tab tab)
    {
        if (_locked && tab != _home) return; // 鎖定中只能停在首頁（快速鍵、新分頁都不能切過去）
        if (tab.Window is { } win) { win.BringUp(); return; } // 在獨立視窗裡：把那個視窗叫到前面
        if (_active != tab) SavePreview(_active);
        _active = tab;
        ClearAlert(tab);
        TabStrip.Keep = tab.Header; // 分頁放不下時，目前的分頁一定看得到
        TabStrip.InvalidateMeasure();
        Title = tab == _home ? "OmniHost" : tab.Title.Text + " - OmniHost"; // 工作列與 Alt+Tab 看得出現在是哪一台
        foreach (var t in _tabs.Where(t => t.Window == null))
        {
            bool on = t == tab;
            t.Content.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            t.Title.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }
        PaintTitle();
        UpdateTitleAutoHide();
        if (_titleHidden && HandlePopup.IsOpen) PlaceHandle(); // 遠端分頁之間切換：圓鈕移到這台伺服器記住的位置
        UpdateFrame();
        UpdateToolbar();
        tab.View?.FocusScreen();
        (tab.Content as MultiRunView)?.Reopen();
        (tab.Content as OverviewView)?.Reopen();
        CheckOnlineOnReturn();
    }

    /// <summary>「顏色」的設定或 Windows 的深淺改了：跟隨程式的終端機一起換。</summary>
    void OnAppearanceChanged()
    {
        foreach (var ssh in _tabs.Select(t => t.View).OfType<SshView>()) ssh.ApplyAppearance();
        PaintTitle();
        UpdateFrame();
    }

    /// <summary>
    /// 標題列跟著程式外觀上色。文字顏色設在標題列的每一塊，不設在整條上：
    /// 作用中的頁籤和內容外圍同一個底色，要維持程式外觀的文字顏色。
    /// </summary>
    void PaintTitle()
    {
        var ink = Appearance.Paint(TitleBar);
        Appearance.Ink(TabButtons, ink);
        foreach (var part in TitleBar.Children.OfType<StackPanel>()) Appearance.Ink(part, ink);
        foreach (var t in _tabs)
        {
            bool on = t == _active;
            Appearance.Ink(t.Header, on ? null : ink);
            Appearance.Mark(t.Header, on && t.View?.Profile.HasColor != true);
            if (on) t.Header.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
            else t.Header.Background = Brushes.Transparent;
            t.Hover.Visibility = on ? Visibility.Collapsed : Visibility.Visible; // 正在看的分頁已經有自己的底色
            Panel.SetZIndex(t.Header, on ? 1 : 0); // 弧角蓋在旁邊的頁籤上面
        }
    }

    /// <summary>
    /// 使用者要關閉分頁（或重新連線）前確認。會問的情況：一次中斷好幾個連線、
    /// 關掉連線中的 SSH 終端機（裡面還在執行的程式會停掉）、關掉傳輸中的檔案分頁。
    /// </summary>
    bool ConfirmClose(IEnumerable<Tab> tabs)
    {
        if (tabs.Any(t => t.Content is MultiRunView { Running: true }) &&
            ConfirmDialog.Ask(this, L.T("多台執行"), L.T("指令還在多台主機上執行，要停止並關閉嗎？"), L.T("停止並關閉")) != MessageBoxResult.Yes) return false;
        var live = tabs.Where(t => t.View?.State == SessionState.Connected).ToList();
        if (live.Count == 0) return true;
        string text;
        if (_locked)
            text = L.F($"要中斷這 {live.Count} 個連線嗎？"); // 不露出伺服器名稱
        else if (live.Count > 1)
            text = L.F($"要中斷這 {live.Count} 個連線嗎？") + "\n\n" + string.Join("\n", live.Take(8).Select(t => "・" + t.Title.Text)) + (live.Count > 8 ? "\n…" : "");
        else if (live[0].View is SshView)
            text = live[0].View is SshView { SessionKept: true } ? L.F($"要中斷「{live[0].Title.Text}」的連線嗎？\n\n終端機裡的程式會留在主機上繼續執行，下次連線會接回來。")
                : L.F($"要中斷「{live[0].Title.Text}」的連線嗎？\n\n終端機裡還在執行的程式會停止。");
        else if (live[0].View is SftpView { Transferring: true })
            text = L.F($"「{live[0].Title.Text}」還在傳輸檔案，要中斷嗎？");
        else return true;
        return ConfirmDialog.Ask(live.Count == 1 && live[0].Window is Window w ? w : this, L.T("中斷連線"), text, L.T("中斷連線")) == MessageBoxResult.Yes;
    }

    /// <summary>使用者按了關閉分頁：需要時先確認。</summary>
    void UserCloseTab(Tab tab) { if (ConfirmClose([tab])) { RememberClosed([tab]); CloseTab(tab); } }

    void CloseTab(Tab tab)
    {
        if (tab == _home) return;
        var browser = _fullscreen ? (tab.View as SshView)?.Browser() : null; // 關掉後就查不到了
        tab.View?.Close();
        (tab.Content as MultiRunView)?.Stop();
        (tab.Content as OverviewView)?.Stop();
        tab.Log?.Ended(null); // 使用者自己關的；已經中斷的在 ConnectToAsync 記過了
        EndSplit(tab);
        int index = _tabs.IndexOf(tab);
        _tabs.Remove(tab);
        TabStrip.Children.Remove(tab.Header);
        ContentHost.Children.Remove(tab.Content);
        TakeWindow(tab)?.Dismiss();
        if (_active == tab) SelectTab(NextTab(index));
        RefreshServers(); // 更新 tunnel 使用狀態
        UpdateHomeStatus();
        if (_fullscreen) _ = LeaveFullscreenIfEmptyAsync(browser);
    }

    static readonly Brush DotOk = new SolidColorBrush(Color.FromRgb(0x1D, 0x9E, 0x75));

    static Brush StateBrush(ISessionView v) => v.State switch
    {
        SessionState.Connected => DotOk,
        SessionState.Connecting => DotBusy,
        _ => DotError,
    };

    /// <summary>依目前分頁更新標題列右側：首頁顯示狀態；正在記錄的終端機顯示紅色的記錄按鈕。</summary>
    void UpdateToolbar()
    {
        var v = _active.View;
        IdleStatus.Visibility = v == null || Environment.TickCount64 < _statusShownUntil ? Visibility.Visible : Visibility.Collapsed;
        string? log = (v as SshView)?.LogPath;
        LogButton.Visibility = log != null ? Visibility.Visible : Visibility.Collapsed;
        LogButton.ToolTip = L.T("記錄中：") + log;
        NewTabMenuButton.Visibility = v != null ? Visibility.Visible : Visibility.Collapsed;
    }

    void UpdateHomeStatus()
    {
        int n = Views.Count(v => v.State == SessionState.Connected);
        SetStatus(n > 0 ? L.F($"已連線 {n} 個") : "", n > 0 ? DotOk : DotIdle, message: false); // 沒有連線時不顯示，免得看起來像程式離線
    }

    /// <summary>
    /// SSH 終端機 ↔ 檔案（SFTP）：開同一台的另一種分頁，放在這個分頁旁邊，沿用這個分頁的密碼（不必再輸入）；
    /// 那種分頁已經開著就切過去。
    /// </summary>
    /// <param name="from">從哪個終端機打開（右邊的窗格可能是別台）；省略 = 分頁本身。</param>
    void OpenCounterpart(Tab tab, string? path = null, SshView? from = null)
    {
        bool right = from != null && from == tab.Split;
        if ((from ?? tab.View) is not { Profile.IsSsh: true } view) return;
        bool files = view is not SftpView;
        if (_tabs.FirstOrDefault(t => t.View?.Profile == view.Profile && (t.View is SftpView) == files && t.View is not SshView { TailPath: not null } && t.View.State != SessionState.Ended) is { } open)
        {
            SelectTab(open);
            if (path != null && open.View is SftpView sftp) _ = sftp.OpenPathAsync(path);
        }
        else _ = ConnectToAsync(view.Profile, files, knownPass: right ? from!.State == SessionState.Connected ? tab.SplitPass : null : KnownPass(tab), at: _tabs.IndexOf(tab) + 1, openPath: path);
    }

    void SendCtrlAltDel() => SendCtrlAltDel(_active.View);

    static void SendCtrlAltDel(ISessionView? view)
    {
        if (view is RdpView rdp) rdp.SendCtrlAltDel();
        else if (view is VncView vnc) vnc.SendCtrlAltDel();
    }

    /// <summary>切到上一個或下一個分頁（Ctrl+Alt+←／→；含首頁，不含移到獨立視窗的分頁）。</summary>
    /// <summary>「所有分頁」清單（分頁放不下時才有按鈕）：每個分頁一列，前面是連線狀態，目前的分頁打勾。</summary>
    void TabListButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            FontFamily = Appearance.UiFont, FontSize = 14, // 不沿用按鈕的圖示字型，文字會變成方框
            PlacementTarget = TabListButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        UseOpaqueMenuWindow(menu);
        foreach (var tab in _tabs.Where(t => t != _home))
        {
            var item = new MenuItem
            {
                Header = tab.Title.Text.Replace("_", "__"), FontWeight = tab == _active ? FontWeights.SemiBold : FontWeights.Normal,
                Icon = tab.View is { } view ? new Ellipse { Width = 8, Height = 8, Fill = StateBrush(view) } : null,
            };
            item.Click += (_, _) => Dispatcher.BeginInvoke(() => SelectTab(tab));
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    /// <summary>跳到標題列由左數來第幾個分頁（Ctrl+Alt+1～9；首頁是 1，不含移到獨立視窗的分頁）。</summary>
    void GoToTab(int number)
    {
        if (_tabs.Where(t => t.Window == null).ElementAtOrDefault(number - 1) is { } tab) SelectTab(tab);
    }

    void StepTab(int step)
    {
        var shown = _tabs.Where(t => t.Window == null).ToList();
        if (shown.Count > 1) SelectTab(shown[(shown.IndexOf(_active) + step + shown.Count) % shown.Count]);
    }

    /// <summary>分頁的類型圖示與顏色：與首頁磚相同；SFTP 檔案分頁用資料夾圖示。</summary>
    static (string glyph, string brushKey) TabKind(ServerProfile p, bool files) => p.Kind switch
    {
        ServerKind.Ssh => (files ? "" : "", "SshBrush"),
        ServerKind.Rdp => ("", "RdpBrush"),
        _ => ("", "VncBrush"),
    };

    internal static bool IsViewOnly(ServerProfile p) => p.Kind == ServerKind.Vnc && p.ViewOnly;

    /// <summary>切換 VNC 唯讀，記在這台伺服器上；開著的分頁立刻生效。</summary>
    void ToggleViewOnly(ServerProfile p)
    {
        p.ViewOnly = !p.ViewOnly;
        ServerStore.Save(_servers);
        foreach (var t in _tabs.Where(t => t.View?.Profile == p))
        {
            ShowTabName(t);
            (t.View as VncView)?.ApplyViewOnly();
        }
        if (_active.View?.Profile == p) SelectTab(_active); // 視窗標題與工具列
    }

    static string TabTitle(ISessionView view, int number) => view is SshView { TailPath: { } path }
        ? $"{path[(path.LastIndexOf('/') + 1)..]} · {view.Profile.DisplayName}" : TabTitle(view.Profile, view is SftpView, number);

    static string TabTitle(ServerProfile p, bool files, int number = 1) =>
        (files ? L.F($"{p.DisplayName}（檔案）") : IsViewOnly(p) ? L.F($"{p.DisplayName}（唯讀）") : p.DisplayName) + (number > 1 ? $" ({number})" : "");
}
