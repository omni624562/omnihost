using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;

namespace OmniHost;

/// <summary>
/// 分頁移到獨立視窗（拖出標題列，或右鍵選單）與放回。
/// 移出去的分頁仍留在 _tabs 裡，只是頁籤隱藏、內容搬到 DetachedWindow，所以連線不會中斷。
/// </summary>
public partial class MainWindow
{
    /// <param name="at">視窗要放的位置（滑鼠放開的地方，螢幕像素）；沒有就放在主視窗旁邊。</param>
    void DetachTab(Tab tab, Point? at = null)
    {
        if (tab.View == null || tab.Window != null || _locked || !_tabs.Contains(tab)) return;
        if (_active == tab) SelectTab(NextTab(_tabs.IndexOf(tab), tab));
        var win = new DetachedWindow(Resources);
        // 大小跟主視窗一般大小時相同，標題列放在滑鼠下面，並確保整個視窗在螢幕內
        var dpi = VisualTreeHelper.GetDpi(this);
        var size = WindowState == WindowState.Normal ? new Size(ActualWidth, ActualHeight) : RestoreBounds.Size;
        var p = at is { } a ? new Point(a.X - 120 * dpi.DpiScaleX, a.Y - 20 * dpi.DpiScaleY) : PointToScreen(new Point(60, 60));
        var area = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)(at ?? p).X, (int)(at ?? p).Y)).WorkingArea;
        int w = (int)Math.Min(size.Width * dpi.DpiScaleX, area.Width), h = (int)Math.Min(size.Height * dpi.DpiScaleY, area.Height);
        int x = (int)Math.Clamp(p.X, area.Left, area.Right - w), y = (int)Math.Clamp(p.Y, area.Top, area.Bottom - h);
        SetWindowPos(new WindowInteropHelper(win).EnsureHandle(), IntPtr.Zero, x, y, w, h, 0x14 /* SWP_NOZORDER | SWP_NOACTIVATE */);
        PutInWindow(tab, win);
        win.BringUp();
        if (_fullscreen) _ = LeaveFullscreenIfEmptyAsync(null);
    }

    void PutInWindow(Tab tab, DetachedWindow win)
    {
        var view = tab.View!;
        ContentHost.Children.Remove(tab.Content);
        tab.Header.Visibility = Visibility.Collapsed;
        tab.Content.Visibility = Visibility.Visible;
        tab.Window = win;
        var (glyph, brushKey) = TabKind(view.Profile, view is SftpView);
        win.SetContent(tab.Content, view, glyph, (Brush)FindResource(brushKey));
        win.PutBack = () => ReattachTab(tab);
        win.CloseTab = () => UserCloseTab(tab);
        win.SendCtrlAltDel = () => { SendCtrlAltDel(view); view.FocusScreen(); };
        win.Screenshot = save => _ = TakeScreenshotAsync(save, win, view);
        win.Refresh(tab.Title.Text, StateBrush(view));
        if (!_locked) win.Show(); // 鎖定中先藏著，解鎖時再顯示
    }

    /// <summary>把分頁和它的獨立視窗分開；視窗由呼叫的人關掉，或給重新連線後的新分頁用。</summary>
    static DetachedWindow? TakeWindow(Tab tab)
    {
        var win = tab.Window;
        tab.Window = null;
        win?.ReleaseContent();
        return win;
    }

    void ReattachTab(Tab tab)
    {
        if (TakeWindow(tab) is not { } win) return;
        ContentHost.Children.Add(tab.Content);
        tab.Header.Visibility = Visibility.Visible;
        win.Dismiss();
        ShowFromTray(); // 主視窗可能縮小或在通知區
        SelectTab(tab);
    }

    /// <summary>離開某個分頁後要顯示哪一個：右邊的，沒有就左邊的；略過在獨立視窗裡的。</summary>
    Tab NextTab(int index, Tab? except = null) =>
        _tabs.Skip(index).Concat(_tabs.Take(index).Reverse()).First(t => t.Window == null && t != except);

    // ── 拖出標題列 ───────────────────────────────────────

    Popup? _detachHint;

    /// <summary>滑鼠是不是已經拖離標題列（往下拖進畫面，或拖到視窗外）。</summary>
    bool IsOffTitleBar(Point p) =>
        p.Y > TitleBar.ActualHeight + 24 || p.Y < -24 || p.X < -24 || p.X > TitleBar.ActualWidth + 24;

    /// <summary>拖離標題列時，滑鼠旁邊提示放開會移到獨立視窗。</summary>
    void ShowDetachHint(bool show)
    {
        if (!show) { if (_detachHint != null) _detachHint.IsOpen = false; return; }
        if (_detachHint == null)
        {
            var text = new TextBlock { Text = L.T("放開滑鼠，移到獨立視窗") };
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
            var box = new Border { Child = text, Padding = new Thickness(12, 7, 12, 8), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1) };
            box.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
            box.SetResourceReference(Border.BorderBrushProperty, "AccentFillColorDefaultBrush");
            _detachHint = new Popup { Child = box, AllowsTransparency = true, Placement = PlacementMode.AbsolutePoint, IsHitTestVisible = false };
        }
        var cursor = System.Windows.Forms.Cursor.Position;
        var dpi = VisualTreeHelper.GetDpi(this);
        _detachHint.HorizontalOffset = cursor.X / dpi.DpiScaleX + 16;
        _detachHint.VerticalOffset = cursor.Y / dpi.DpiScaleY + 16;
        _detachHint.IsOpen = true;
    }
}
