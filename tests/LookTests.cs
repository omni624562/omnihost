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
        menu.IsOpen = true;
        await Task.Delay(300);
        T.Shot(((HwndSource)PresentationSource.FromVisual(menu)!).Handle, name);
        menu.IsOpen = false;
        await Task.Delay(100);
    }

    static Color Of(object brush) => ((SolidColorBrush)brush).Color;

    public static async Task Run(MainWindow w)
    {
        w.Width = 1000;
        await Menus(w);
        await Accents(w);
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
                    Appearance.Set(new(theme, "dark", Palette: palette, Accent: accent));
                    if (accent == "") continue;
                    double button = Palettes.Contrast(Now("AccentFillColorDefaultBrush"), Now("TextOnAccentFillColorPrimaryBrush")),
                           text = Palettes.Contrast(Now("AccentTextFillColorPrimaryBrush"), Now("SolidBackgroundFillColorBaseBrush"));
                    if (button < 4.5 || text < 4.5) bad += $"{palette}/{theme}/{accent} {button:0.0} {text:0.0}；";
                }
        T.Eq(bad, "", "每種配色、深淺與強調色：按鈕的字和強調文字都看得清楚");
        Appearance.Set(new("light", "dark", Accent: "#7A4FC4"));
        T.Eq(Now("AccentFillColorDefaultBrush").ToString(), "#FF7A4FC4", "夠清楚的顏色照原樣用");
        T.Eq(Now("SolidBackgroundFillColorBaseBrush").ToString(), "#FFF3F3F3", "只選強調色時，其他維持 Windows 原色");
        T.Has(System.IO.File.ReadAllText(System.IO.Path.Combine(T.Data, "appearance.json")), "#7A4FC4", "強調色有存檔");
        foreach (var (name, s) in new[] { ("purple", new Appearance.Settings("light", "light", Accent: "#7A4FC4")), ("forest-pink-dark", new("dark", "dark", Palette: "forest", Accent: "#C23A78")) })
        {
            Appearance.Set(s);
            await Task.Delay(200);
            T.Shot(w, "accent-" + name);
        }
        var d = new ColorsDialog { Owner = w, ShowActivated = false };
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
            Appearance.Set(new(theme, "dark"));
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
            T.Eq(Of(settings.Background), Of(Application.Current.FindResource("ContextMenuBackground")), "換了深淺後，打開過的選單也跟著換");
        }
        Appearance.Set(new());
    }
}
