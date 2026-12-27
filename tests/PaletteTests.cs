using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using OmniHost;

/// <summary>配色風格：每一組的文字對比、沒有留下 Windows 的輔色、終端機跟隨程式、已選的終端機配色不變。</summary>
static class PaletteTests
{
    static double Light(Color c)
    {
        static double L(byte v) => v / 255.0 is var x && x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        return 0.2126 * L(c.R) + 0.7152 * L(c.G) + 0.0722 * L(c.B);
    }
    static Color Over(string key, Color back)
    {
        var b = (SolidColorBrush)Application.Current.FindResource(key);
        double a = b.Color.A / 255.0 * b.Opacity;
        return Palettes.Mix(Color.FromRgb(b.Color.R, b.Color.G, b.Color.B), back, a);
    }
    static double Contrast(Color a, Color b) => (Math.Max(Light(a), Light(b)) + 0.05) / (Math.Min(Light(a), Light(b)) + 0.05);

    public static async Task Run(MainWindow w)
    {
        w.Width = 1000;
        var server = T.Servers(w).Single(s => s.Kind == ServerKind.Ssh);

        T.Section("每種配色的文字都看得清楚");
        var before = Application.Current.Resources.MergedDictionaries.Count;
        var bad = new List<string>();
        foreach (bool dark in new[] { false, true })
        {
            Appearance.Set(new(dark ? "dark" : "light"));
            var fluent = Application.Current.Resources.MergedDictionaries.First(d => d.Source != null);
            var windows = new[] { "AccentFillColorDefaultBrush", "AccentTextFillColorPrimaryBrush", "SystemFillColorAttentionBrush" }.Select(k => ((SolidColorBrush)fluent[k]).Color).ToHashSet();
            foreach (var p in Palettes.All)
            {
                Appearance.Set(Appearance.Current with { Palette = p.Key });
                Color page = Over("SolidBackgroundFillColorBaseBrush", Colors.Red), bar = Over("SolidBackgroundFillColorBaseAltBrush", Colors.Red);
                if (page != p.For(dark).Back) bad.Add($"{p.Key} 底色沒套到");
                void Check(string text, string? back, Color under, double least = 4.5)
                {
                    var b = back == null ? under : Over(back, under);
                    double c = Contrast(Over(text, b), b);
                    if (c < least) bad.Add($"{p.Key}{(dark ? " 深" : " 淺")} {text} / {back ?? "底色"}（{c:0.0}）");
                }
                foreach (string text in new[] { "TextFillColorPrimaryBrush", "TextFillColorSecondaryBrush", "TextFillColorTertiaryBrush", "AccentTextFillColorPrimaryBrush" })
                {
                    Check(text, null, page);
                    Check(text, null, bar);
                    Check(text, "CardBackgroundFillColorDefaultBrush", page);
                }
                Check("AccentButtonForeground", "AccentButtonBackground", page);
                Check("ButtonForeground", "ControlFillColorDefaultBrush", page);
                Check("ButtonForeground", "ControlFillColorSecondaryBrush", page);
                Check("ContextMenuForeground", "ContextMenuBackground", page);
                Check("ComboBoxDropDownForeground", "ComboBoxDropDownBackground", page);
                Check("ToolTipForegroundBrush", "ToolTipBackgroundBrush", page);
                Check("TextControlPlaceholderForeground", "ControlFillColorDefaultBrush", page);
                Check("TextFillColorPrimaryBrush", "SelectedRowBrush", page);
                Check("TextFillColorSecondaryBrush", "SelectedRowBrush", page, 3);
                Check("ListBoxItemSelectedForegroundThemeBrush", "ListBoxItemSelectedBackgroundThemeBrush", page);
                Check("ControlStrongStrokeColorDefaultBrush", null, page, 3);
                foreach (var key in fluent.Keys.OfType<string>().Where(k => !k.EndsWith("Style") && !k.EndsWith("Template")))
                    if (Application.Current.TryFindResource(key) is SolidColorBrush b && windows.Contains(b.Color)) bad.Add($"{p.Key} 的 {key} 還是 Windows 輔色");
            }
        }
        foreach (string s in bad.Take(40)) T.Log("    " + s);
        T.Eq(bad.Count, 0, $"{Palettes.All.Length} 組配色，深淺都檢查過");
        Appearance.Set(new());
        T.Eq(Application.Current.Resources.MergedDictionaries.Count, before, "還原後不留下配色");

        T.Section("終端機");
        int n = 0;
        MiniSsh.Exec = c => c == "df -Pk" ? "Filesystem 1024-blocks Used Available Capacity Mounted on\n/dev/root 30000000 24300000 5700000 81% /\n/dev/sdb1 10485760 9961472 524288 95% /mnt/data\n"
            : "0.18 0.20 0.22 1/123 4567\n1040000.55 900000.00\nMemTotal:        3884000 kB\nMemAvailable:    2625000 kB\nSwapTotal: 0 kB\nSwapFree: 0 kB\n4\n" +
              $"cpu  {1000 + ++n * 25} 0 0 {5000 + n * 75} 0 0 0 0 0 0\n" + "Filesystem 1024-blocks Used Available Capacity Mounted on\n/dev/root 30000000 24300000 5700000 81% /\n";
        SshView.HostStatusSampleGap = TimeSpan.FromMilliseconds(200);
        if (await UiTests.ConnectSsh(w) is not SshView ssh) return;
        var web = (Microsoft.Web.WebView2.Wpf.WebView2)T.Fld(ssh, "Web")!;
        async Task<string> Js(string s) => System.Text.Json.JsonSerializer.Deserialize<string>(await web.CoreWebView2.ExecuteScriptAsync(s))!;
        Appearance.Set(new("light", "light", Palette: "forest"));
        await Task.Delay(300);
        T.Eq(await Js("term.options.theme.background + document.documentElement.className"), "#0c0c0c", "沒選「跟隨程式」的終端機不變");
        T.Shot(w, "pal-forest-campbell");

        server.TerminalTheme = ServerProfile.FollowApp;
        ssh.ApplyAppearance();
        T.Inv(w, "SelectTab", T.Tabs(w).Last()); // 和伺服器設定存檔後相同
        T.Eq(((SolidColorBrush)((Border)T.Fld(w, "Frame")!).Background).Color, Colors.White, "圓角框的底和終端機同色，沒有黑邊");
        await Js("(term.write('\\r\\n\\x1b[31mred \\x1b[32mgreen \\x1b[33myellow \\x1b[34mblue \\x1b[93mbright yellow \\x1b[97mbright white\\x1b[0m\\r\\nservice failed with warning\\r\\n'), '')");
        await Task.Delay(400);
        T.Eq(await Js("term.options.theme.background + ' ' + term.options.theme.foreground + ' ' + document.documentElement.className"), "#ffffff #25302a light app", "跟隨程式：森林綠的淺色");
        var header = (Border)T.Fld(T.Tabs(w).Last(), "Header")!;
        T.Ok(((SolidColorBrush)header.Background).Color == Colors.White && ((SolidColorBrush)((Button)T.Fld(T.Tabs(w).Last(), "Select")!).Foreground).Color == Color.FromRgb(0x25, 0x30, 0x2A), "分頁和終端機同色，字是深色");
        // 底部狀態列與細節卡片：淺色時每個字都要看得清楚
        T.Ok(await T.Until(() => n >= 2, 10), "狀態列有資料");
        await Task.Delay(300);
        await Js("document.querySelector('#status > span[data-kind=disk]').dispatchEvent(new MouseEvent('mousemove', { bubbles: true })) + ''");
        string card = "";
        for (int i = 0; i < 40 && !card.Contains("/mnt/data"); i++) { await Task.Delay(100); card = await Js("document.getElementById('detail').textContent"); }
        T.Has(card, "/mnt/data", "細節卡片打得開");
        string faint = "";
        foreach (string line in (await Js("[...document.querySelectorAll('#status > span, #detail *')].filter(e => e.textContent.trim() && !e.children.length).map(e => getComputedStyle(e).color.match(/\\d+/g).slice(0, 3).join(' ') + '|' + e.textContent).join('\\n')")).Split('\n'))
        {
            var rgb = line.Split('|')[0].Split(' ').Select(byte.Parse).ToArray();
            if (Contrast(Color.FromRgb(rgb[0], rgb[1], rgb[2]), Color.FromRgb(0xF5, 0xF5, 0xF5)) < 4.5) faint += line + "；";
        }
        T.Eq(faint, "", "狀態列與細節卡片沒有太淡的字");
        T.Shot(w, "pal-status");
        AiSettings.Current.LocalOn = true;
        T.Inv(ssh, "ShowAi", "");
        await Task.Delay(700);
        var ai = (AiPanel)T.Fld(ssh, "_ai")!;
        T.Ok(((SolidColorBrush)ai.FindResource("TextFillColorPrimaryBrush")).Color == Color.FromRgb(0x25, 0x30, 0x2A) && Light(((SolidColorBrush)ai.FindResource("AiPanelBrush")).Color) > 0.7, "AI 面板跟著變淺色");
        T.Shot(w, "pal-forest-ai");
        T.Inv(ssh, "ShowAi", "");
        foreach (var (name, s) in new[] { ("matcha-light", new Appearance.Settings("light", "tab", Palette: "matcha")), ("forest-dark", new("dark", "dark", Palette: "forest")), ("windows-light", new("light", "light")) })
        {
            Appearance.Set(s);
            await Task.Delay(300);
            T.Shot(w, "pal-term-" + name);
            T.Eq(await Js("term.options.theme.background"), "#" + Appearance.TerminalBack.ToString()[3..].ToLowerInvariant(), name + "：換配色時開著的終端機立刻跟著換");
        }
        Appearance.Set(new("light", "light", Palette: "forest"));
        T.Inv(ssh, "ShowOverlay", T.Tr("連線中斷"), "127.0.0.1");
        T.Inv(ssh, "ShowOverlay", T.Tr("連線中…"), "127.0.0.1");
        await Task.Delay(200);
        var glyph = ((SolidColorBrush)((TextBlock)T.Fld(ssh, "OverlayIcon")!).Foreground).Color;
        T.Ok(Contrast(glyph, Colors.White) >= 4.5, "淺色時「連線中」的圖示看得清楚");
        T.Inv(ssh, "ShowOverlay", T.Tr("連線中斷"), "127.0.0.1");
        await Task.Delay(300);
        T.Shot(w, "pal-overlay");

        T.Section("畫面");
        T.Inv(w, "SelectTab", T.Tabs(w)[0]);
        foreach (var (name, s) in new[] { ("forest", new Appearance.Settings("light", "light", Palette: "forest")), ("matcha", new("light", "tab", Palette: "matcha")), ("mint-dark", new("dark", "dark", Palette: "mint")), ("contrast", new("light", "light", Palette: "contrast")) })
        {
            Appearance.Set(s);
            await Task.Delay(200);
            T.Shot(w, "pal-home-" + name);
        }
        foreach (string theme in new[] { "light", "dark" })
        {
            Appearance.Set(new(theme, theme, Palette: "forest"));
            var d = new SettingsWindow { Owner = w };
            d.Sections.SelectedIndex = 1;
            d.Show();
            await Task.Delay(300);
            T.Ok(((SolidColorBrush)d.Background).Color == Appearance.TerminalBack, theme + "：對話框的底色跟著配色");
            T.Shot(d, "pal-dialog-" + theme);
            d.Close();
            var e = new ServerDialog(server, [], []) { Owner = w, ShowActivated = false };
            e.Show();
            ((ListBox)T.Fld(e, "Sections")!).SelectedIndex = 1;
            await Task.Delay(300);
            T.Shot(e, "pal-server-" + theme);
            var themes = (ComboBox)T.Fld(e, "ThemeBox")!;
            T.Eq((string)themes.SelectedItem, T.Tr("跟隨程式"), "伺服器設定選得到「跟隨程式」");
            e.Close();
        }
        Appearance.Set(new("dark", "tab", Palette: "matcha"));
        MiniSftp.Files["/logs"] = new() { Dir = true };
        MiniSftp.Files["/logs/a.log"] = new() { Data = new byte[300] };
        MiniSftp.Files["/logs/b.log"] = new() { Data = new byte[20] };
        var sftp = await SftpTests.Open(w, server);
        await (Task)T.Inv(sftp, "ShowLocalAsync", T.Data)!; // 截圖不拍使用者的資料夾
        await (Task)T.Inv(sftp, "ShowRemoteAsync", "/logs")!;
        ((ListView)T.Fld(sftp, "RemoteList")!).SelectedIndex = 0;
        await Task.Delay(300);
        T.Shot(w, "pal-sftp");
        var menu = ((Button)T.Fld(w, "SettingsButton")!).ContextMenu!;
        Appearance.Set(new("light", "light", Palette: "forest"));
        ((Button)T.Fld(w, "SettingsButton")!).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await Task.Delay(400);
        T.Shot(((HwndSource)PresentationSource.FromVisual(menu)!).Handle, "pal-menu");
        menu.IsOpen = false;
        T.Section("RDP 畫面");
        bool follow = false;
        var rdp = new RdpView(new ServerProfile { Kind = ServerKind.Rdp, Host = "127.0.0.1" }, null) { FollowWindowSize = () => follow };
        var frame = new Window { Content = rdp, ShowActivated = false, Width = 500, Height = 300 };
        frame.Show();
        await (Task)T.Inv(rdp, "WaitForControlAsync")!;
        await Task.Delay(300);
        var control = T.Fld(rdp, "_ax")!;
        foreach (string size in new[] { "_remoteW", "_remoteH" }) typeof(RdpView).GetField(size, T.F)!.SetValue(rdp, size == "_remoteW" ? 200 : 100);
        typeof(RdpView).GetProperty("State")!.SetValue(rdp, SessionState.Connected); // 不真的連線
        dynamic settings = ((dynamic)T.Prop(control, "Ocx")!).AdvancedSettings9;
        T.Inv(rdp, "ApplySizeToRemote");
        T.Ok((bool)settings.SmartSizing, "⚙ 關掉「解析度跟隨視窗」：畫面縮放到視窗大小");
        await Task.Delay(200);
        var host = (FrameworkElement)T.Fld(rdp, "Host")!;
        var area = (FrameworkElement)T.Fld(rdp, "ScreenHost")!;
        T.Ok(Math.Abs(host.ActualWidth - area.ActualWidth) < 1 && Math.Abs(host.ActualHeight * 2 - host.ActualWidth) < 1, $"放大到視窗寬度，比例不變（{host.ActualWidth:0}×{host.ActualHeight:0}）");
        T.Shot(frame, "pal-rdp-scaled");
        follow = true;
        T.Inv(rdp, "ApplySizeToRemote");
        T.Ok(!(bool)settings.SmartSizing, "再打開：不縮放，改遠端的解析度");
        await Task.Delay(200);
        T.Ok(Math.Abs(host.ActualHeight - area.ActualHeight) < 1, "再打開：填滿視窗");
        frame.Close();
        T.Section("獨立視窗");
        var own = new DetachedWindow(w.Resources) { ShowActivated = false, Width = 700, Height = 300 };
        T.Inv(w, "PutInWindow", T.Tabs(w).Single(t => T.Fld(t, "View") == ssh), own);
        own.Show();
        ((Border)T.Fld(ssh, "Overlay")!).Visibility = Visibility.Collapsed;
        web.Visibility = Visibility.Visible;
        foreach (bool dark in new[] { false, true })
        {
            Appearance.Set(new(dark ? "dark" : "light", "tab", Palette: "forest"));
            await Task.Delay(300);
            T.Shot(own, "pal-window-" + (dark ? "dark" : "light"));
            T.Ok(((SolidColorBrush)((Panel)T.Fld(own, "TitleBar")!).Background).Color == Appearance.Strip(Palettes.All[0].For(dark)), "標題列" + (dark ? "深色" : "淺色") + "跟著配色");
        }
        T.Has(File.ReadAllText(Path.Combine(T.Data, "appearance.json")), "\"forest\"", "設定有存檔");
        Appearance.Set(new());
    }
}
