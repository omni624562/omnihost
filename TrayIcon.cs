using WinForms = System.Windows.Forms;

namespace OmniHost;

/// <summary>
/// 通知區（系統匣）圖示：關閉視窗時縮到這裡，連線在背景繼續。
/// 按兩下開回視窗；右鍵選單見 MainWindow.Tray.cs。
/// </summary>
sealed class TrayIcon : IDisposable
{
    readonly WinForms.NotifyIcon _icon;

    /// <param name="openMenu">打開右鍵選單（和程式其他選單同一種樣式，由主視窗建立）。</param>
    public TrayIcon(Action show, Action openMenu)
    {
        // 系統的選單只用來得知「要打開選單」（滑鼠右鍵和鍵盤都會），不顯示
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("…"); // 至少要有一項，Opening 才會觸發
        menu.Opening += (_, e) => { e.Cancel = true; openMenu(); };

        using var stream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/AppIcon.ico")).Stream;
        _icon = new WinForms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(stream, WinForms.SystemInformation.SmallIconSize),
            Text = "OmniHost",
            ContextMenuStrip = menu,
        };
        _icon.BalloonTipClicked += (_, _) => _clicked?.Invoke();
        _icon.MouseDoubleClick += (_, e) => { if (e.Button == WinForms.MouseButtons.Left) show(); };
    }

    public bool Visible { get => _icon.Visible; set => _icon.Visible = value; }

    /// <summary>第一次縮到通知區時提示一下，免得以為程式關掉了。</summary>
    public void ShowHint()
    {
        _clicked = null;
        _icon.ShowBalloonTip(4000, L.T("OmniHost 仍在執行"), L.T("已縮到通知區，連線在背景繼續。按兩下圖示開回視窗，右鍵可直接連線或結束程式。"), WinForms.ToolTipIcon.None);
    }

    Action? _clicked;

    /// <summary>跳出 Windows 通知；點通知時執行 clicked。</summary>
    public void Notify(string title, string text, Action clicked)
    {
        _clicked = clicked;
        _icon.ShowBalloonTip(5000, title, text, WinForms.ToolTipIcon.None);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
