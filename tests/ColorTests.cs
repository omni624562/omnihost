using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using OmniHost;

/// <summary>「顏色」設定：標題列跟著程式外觀與配色，每種組合的文字都看得清楚。</summary>
static class ColorTests
{
    static double Light(Color c)
    {
        static double L(byte v) => v / 255.0 is var x && x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        return 0.2126 * L(c.R) + 0.7152 * L(c.G) + 0.0722 * L(c.B);
    }
    static Color Of(Brush b) => ((SolidColorBrush)b).Color;
    static double Contrast(Brush ink, Color back)
    {
        var f = Of(ink);
        byte Mix(byte a, byte b) => (byte)((a * f.A + b * (255 - f.A)) / 255);
        double x = Light(Color.FromRgb(Mix(f.R, back.R), Mix(f.G, back.G), Mix(f.B, back.B))), y = Light(back);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern int RegLoadAppKey(string file, out SafeRegistryHandle key, int access, int options, int reserved);
    [DllImport("advapi32.dll")] static extern int RegOverridePredefKey(nint key, SafeRegistryHandle replacement);

    /// <summary>跟隨 Windows：底色和文字要是同一套深淺。用暫存檔當這個程式的 HKCU，不碰使用者的登錄檔。</summary>
    static async Task FollowWindows(MainWindow w)
    {
        nint currentUser = unchecked((int)0x80000001);
        T.Eq(RegLoadAppKey(Path.Combine(T.Data, "theme.hiv"), out var hive, 0xF003F, 0, 0), 0, "（準備）用暫存檔當登錄檔");
        using var root = RegistryKey.FromHandle(hive);
        // Windows 10 LTSC 1809 沒有這個值，Windows 是淺色的
        foreach (var (value, dark, name) in new[] { ((int?)null, false, "沒有記錄深淺（Windows 10 1809）"), (1, false, "Windows 是淺色"), (0, true, "Windows 是深色") })
        {
            using (var key = root.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                if (value is { } v) key.SetValue("AppsUseLightTheme", v);
            Appearance.Set(new(dark ? "light" : "dark"));
            RegOverridePredefKey(currentUser, hive);
            try { Appearance.Set(new()); }
            finally { RegOverridePredefKey(currentUser, new SafeRegistryHandle(0, false)); }
            T.Eq(Appearance.IsDark, dark, $"跟隨 Windows，{name}：{(dark ? "深色" : "淺色")}");
            var d = new SettingsWindow { Owner = w, ShowActivated = false };
            d.Show();
            await Task.Delay(300);
            Color Back(string key) => Of((Brush)d.FindResource(key));
            var faint = new[] { (Ink: "TextFillColorPrimaryBrush", On: "SettingsPageBrush"), (Ink: "TextFillColorSecondaryBrush", On: "SettingsPageBrush"), (Ink: "TextFillColorSecondaryBrush", On: "SettingsNavBrush") }
                .Where(p => Contrast((Brush)d.FindResource(p.Ink), Back(p.On)) < 4.4).ToArray();
            T.Ok(faint.Length == 0, $"跟隨 Windows，{name}：設定視窗的字看得清楚" + string.Concat(faint.Select(p => $"（{p.Ink}）")));
            T.Shot(d, $"follow-{value?.ToString() ?? "none"}");
            d.Close();
        }
        Appearance.Set(new("light"));
    }

    public static async Task Run(MainWindow w)
    {
        T.Section("顏色設定");
        var bar = (Grid)T.Fld(w, "TitleBar")!;
        object home = T.Tabs(w)[0], remote = T.Tabs(w).Last();
        Appearance.Set(new("light"));
        T.Eq(Of(bar.Background).ToString(), "#FFDADADA", "淺色外觀：標題列是淺色");
        Appearance.Set(new("dark"));
        T.Eq(Of(bar.Background).ToString(), "#FF323232", "深色外觀：標題列是深色");
        w.Width = 1000;

        // 每種組合：標題列上的每段文字和它後面的底色對比都夠
        var bad = new List<string>();
        foreach (string theme in new[] { "light", "dark" })
            foreach (string palette in Palettes.All.Select(p => p.Key).Prepend(""))
                foreach (var tab in new[] { home, remote })
                {
                    Appearance.Set(new(theme, Palette: palette));
                    T.Inv(w, "SelectTab", tab);
                    await Task.Delay(120);
                    string name = $"{theme}-{(palette == "" ? "windows" : palette)}-{(tab == home ? "home" : "remote")}";
                    var titleBack = Of(bar.Background);
                    void Check(string what, Brush ink, Color back) { if (Contrast(ink, back) is var c && c < 4.4) bad.Add($"{name} 的{what}（{c:0.0}）"); }
                    if (Of(((Border)T.Fld(tab, "Header")!).Background) == titleBack) bad.Add(name + " 看不出目前的分頁");
                    foreach (object t in T.Tabs(w))
                    {
                        var header = (Border)T.Fld(t, "Header")!;
                        var back = Of(header.Background) is { A: 255 } own ? own : titleBack;
                        Check("分頁", ((Button)T.Fld(t, "Select")!).Foreground, back);
                    }
                    Check("設定鈕", ((Button)T.Fld(w, "SettingsButton")!).Foreground, titleBack);
                    Check("最大化鈕", ((Button)T.Fld(w, "MaximizeButton")!).Foreground, titleBack);
                    Check("狀態文字", ((TextBlock)T.Fld(w, "StatusText")!).Foreground, titleBack);
                    if (name is "light-windows-remote" or "light-windows-home" or "light-forest-remote" or "dark-windows-home" or "dark-forest-remote") T.Shot(w, "colors-" + name);
                }
        T.Ok(bad.Count == 0, "每種深淺與配色的文字都看得清楚" + (bad.Count > 0 ? "：" + string.Join("、", bad) : ""));

        // 舊版存過標題列顏色的設定檔：照樣讀得進來，標題列跟著程式外觀
        string file = Path.Combine(T.Data, "appearance.json");
        File.WriteAllText(file, """{"Theme":"light","Title":"dark","Custom":"#1F3A5F","Palette":"forest","Accent":""}""");
        T.Eq(T.Static("Appearance", "Load"), new Appearance.Settings("light", Palette: "forest"), "讀得到舊的設定檔，其他設定保留");

        var detached = new DetachedWindow(w.Resources) { ShowActivated = false, Width = 500, Height = 300 };
        detached.SetContent(new Grid(), (ISessionView)T.Fld(remote, "View")!, "", Brushes.Gray);
        detached.Show();
        Appearance.Set(new("dark"));
        T.Eq(Of(((Grid)T.Fld(detached, "TitleBar")!).Background).ToString(), "#FF323232", "獨立視窗立刻跟著換");
        Appearance.Set(new("light"));
        T.Eq(Of(((Grid)T.Fld(detached, "TitleBar")!).Background).ToString(), "#FFDADADA", "換回淺色也是");
        T.Lacks(File.ReadAllText(file), "\"Title\"", "設定檔不再有標題列顏色");
        detached.Dismiss();
        await FollowWindows(w);

        var d = new SettingsWindow { Owner = w };
        d.Sections.SelectedIndex = 1;
        d.Show();
        await Task.Delay(300);
        T.Shot(d, "colors-dialog");
        var themes = (ComboBox)T.Fld(d, "Themes")!;
        themes.SelectedItem = themes.Items.Cast<ComboBoxItem>().Single(i => (string)i.Tag == "dark");
        await Task.Delay(300);
        T.Ok(Appearance.Current.Theme == "dark" && Of(bar.Background).ToString() == "#FF323232", "在設定選深色：主視窗的標題列立刻變深");
        T.Shot(d, "colors-dialog-dark");
        Appearance.Set(Appearance.Current with { UiFont = "Arial", CodeFont = "Consolas", TerminalSize = 18 });
        T.Inv(d, "Reset_Click", null, null);
        T.Eq(Appearance.Current, new Appearance.Settings(CodeFont: "Consolas", TerminalSize: 18), "還原預設：只還原這一頁，終端機的字型不動");
        Appearance.Set(new());
        d.Close();
    }
}
