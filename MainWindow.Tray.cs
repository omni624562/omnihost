using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace OmniHost;

/// <summary>通知區圖示的右鍵選單：開著的分頁、最近連線的伺服器。</summary>
public partial class MainWindow
{
    /// <summary>直接列在選單上的台數（分頁加伺服器），其餘收進子選單，主機再多選單也不會變長。</summary>
    const int TrayRows = 6;

    ContextMenu? _trayMenu; // 鎖定時要關掉

    /// <summary>每次打開都重新建立，內容永遠是最新的。鎖定中只能開啟或結束，不露出伺服器。</summary>
    ContextMenu TrayMenu()
    {
        var menu = new ContextMenu { FontFamily = Appearance.UiFont, FontSize = 14 };
        TextOptions.SetTextFormattingMode(menu, TextFormattingMode.Display);
        UseOpaqueMenuWindow(menu);
        _trayMenu = menu;
        void Title(string text)
        {
            var title = new Separator { Tag = text };
            title.SetResourceReference(StyleProperty, "MenuTitle");
            menu.Items.Add(title);
        }
        MenuItem Item(object header, string name, object icon, Action? click)
        {
            var item = new MenuItem { Header = header, Icon = icon };
            AutomationProperties.SetName(item, name);
            if (click != null) item.Click += (_, _) => click();
            return item;
        }
        // 名稱靠左、狀態或時間靠右
        MenuItem Row(string name, string state, Brush? dot, FrameworkElement icon, Action click)
        {
            var right = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            if (dot != null) right.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = dot, Margin = new Thickness(0, 1, 6, 0) });
            var note = new TextBlock { Text = state, FontSize = 12 };
            note.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            right.Children.Add(note);
            DockPanel.SetDock(right, Dock.Right);
            var row = new DockPanel { Width = 250 };
            row.Children.Add(right);
            row.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            return Item(row, state.Length > 0 ? $"{name} {state}" : name, icon, click);
        }
        void More(string text, IEnumerable<MenuItem> items)
        {
            var more = Item(text, text, MenuIcon.Of("\uE712"), null);
            foreach (var i in items) more.Items.Add(i);
            if (more.Items.Count > 0) menu.Items.Add(more);
        }
        // 主視窗開回來才做；鎖定中或有對話框等著回答時，只把視窗叫出來
        void InWindow(Action run)
        {
            ShowFromTray();
            if (!_locked && !ComponentDispatcher.IsThreadModal) run();
        }

        var logo = (Icon as BitmapFrame)?.Decoder.Frames.OrderBy(f => Math.Abs(f.PixelWidth - 32)).First(); // 圖示檔裡有多種大小，挑接近的才不會糊
        var open = Item(L.T("開啟 OmniHost"), L.T("開啟 OmniHost"), new Image { Source = logo, Width = 16, Height = 16 }, ShowFromTray);
        open.FontWeight = FontWeights.SemiBold;
        menu.Items.Add(open);

        if (!_locked)
        {
            // 斷線的排最前面，不會因為分頁多而被收進子選單；總覽這類沒有連線狀態的排最後
            var tabs = _tabs.Where(t => t != _home).OrderBy(t => t.View?.State switch { SessionState.Ended => 0, null => 2, _ => 1 }).ToList();
            MenuItem TabRow(Tab t)
            {
                var (glyph, brushKey) = t.View is { } v ? TabKind(v.Profile, v is SftpView) : (t.Content is OverviewView ? OverviewIcon : MultiRunIcon, "TextFillColorPrimaryBrush");
                string state = t.View?.State switch { SessionState.Connected => L.T("已連線"), SessionState.Connecting => L.T("連線中…"), SessionState.Ended => L.T("已中斷"), _ => "" };
                return Row(t.Title.Text, state, t.View is { } view ? StateBrush(view) : null, MenuIcon.Of(glyph, 14, (Brush)FindResource(brushKey)), () =>
                {
                    if (!_tabs.Contains(t)) return;
                    if (t.Window != null) SelectTab(t); // 在獨立視窗裡：不必打開主視窗
                    else InWindow(() => SelectTab(t));
                });
            }
            MenuItem ServerRow(ServerProfile p)
            {
                var (glyph, brushKey) = TabKind(p, false);
                return Row(p.DisplayName, p.LastConnectedShort, null, MenuIcon.Of(glyph, 14, (Brush)FindResource(brushKey)), () => InWindow(() => ConnectServer(p)));
            }
            var closed = _servers.Where(s => !_tabs.Any(t => t.View?.Profile == s)).ToList();
            var recent = closed.Where(s => s.LastConnected != null).OrderByDescending(s => s.LastConnected).Take(Math.Max(0, TrayRows - tabs.Count)).ToList();
            var others = closed.Except(recent).OrderBy(s => s.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();

            if (tabs.Count + closed.Count > 0) menu.Items.Add(new Separator());
            if (tabs.Count > 0) Title(L.T("開著的分頁"));
            foreach (var t in tabs.Take(TrayRows)) menu.Items.Add(TabRow(t));
            More(L.F($"其他分頁（{tabs.Count - TrayRows}）"), tabs.Skip(TrayRows).Select(TabRow));
            if (recent.Count > 0) Title(L.T("最近連線"));
            foreach (var s in recent) menu.Items.Add(ServerRow(s));
            More(L.F($"其他伺服器（{others.Count}）"), others.Select(ServerRow));
        }

        menu.Items.Add(new Separator());
        if (!_locked) menu.Items.Add(Item(L.T("設定…"), L.T("設定…"), MenuIcon.Of("\uE713"), () => InWindow(() => Settings_Click(this, new RoutedEventArgs()))));
        menu.Items.Add(Item(L.T("結束 OmniHost"), L.T("結束 OmniHost"), MenuIcon.Of("\uE7E8"), Exit));
        // 有對話框等著回答時不能直接關閉
        void Exit()
        {
            if (_closing || ComponentDispatcher.IsThreadModal) { ShowFromTray(); return; }
            _exiting = true;
            Close();
        }
        return menu;
    }

    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);

    void OpenTrayMenu()
    {
        var menu = TrayMenu();
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
        if (PresentationSource.FromVisual(menu) is not HwndSource source) return;
        // 選單要是前景視窗，點別的地方才會關掉
        SetForegroundWindow(source.Handle);
        source.AddHook((IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled) =>
        {
            const int WM_ACTIVATE = 0x0006;
            if (msg == WM_ACTIVATE && (w & 0xFFFF) == 0) menu.IsOpen = false;
            return 0;
        });
    }
}
