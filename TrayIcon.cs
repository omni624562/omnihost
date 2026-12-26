using WinForms = System.Windows.Forms;

namespace OmniHost;

/// <summary>
/// 通知區（系統匣）圖示：關閉視窗時縮到這裡，連線在背景繼續。
/// 按兩下開回視窗；右鍵選單列出最近連線的伺服器，點一下就連線。
/// </summary>
sealed class TrayIcon : IDisposable
{
    readonly WinForms.NotifyIcon _icon;
    readonly Func<IEnumerable<ServerProfile>> _servers;

    /// <param name="servers">右鍵選單要列的伺服器（已排好順序）。</param>
    public TrayIcon(Func<IEnumerable<ServerProfile>> servers, Action show, Action<ServerProfile> connect, Action exit)
    {
        _servers = servers;
        var menu = new WinForms.ContextMenuStrip();
        // 每次打開才重建，伺服器清單永遠是最新的
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            menu.Items.Add(L.T("開啟 OmniHost"), null, (_, _) => show()).Font = new System.Drawing.Font(menu.Font, System.Drawing.FontStyle.Bold);
            var list = _servers().ToList();
            if (list.Count > 0) menu.Items.Add(new WinForms.ToolStripSeparator());
            foreach (var p in list)
                menu.Items.Add(L.F($"{p.DisplayName}（{p.KindText}）"), null, (_, _) => connect(p));
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add(L.T("結束"), null, (_, _) => exit());
        };
        menu.Items.Add("…"); // 至少要有一項，Opening 才會觸發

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
