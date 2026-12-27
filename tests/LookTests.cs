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
        await Settings(w);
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
        ((MenuItem)menu.Items[0]!).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var d = Window()!;
        T.Ok(d is { IsVisible: true }, "選單的「設定…」打開設定視窗");
        T.Inv(w, "Settings_Click", null, null);
        T.Ok(Application.Current.Windows.OfType<SettingsWindow>().Count() == 1, "再按一次不會多開一個");
        T.Eq(d.Pages.Children.Count, d.Sections.Items.Count, "每個分區都有一頁");

        foreach (string theme in new[] { "light", "dark" })
            foreach (string palette in new[] { "", "forest" })
            {
                if (theme == "dark" && palette == "") continue;
                Appearance.Set(new(theme, theme, Palette: palette));
                for (int i = 0; i < d.Pages.Children.Count; i++)
                {
                    d.Sections.SelectedIndex = i;
                    await Task.Delay(120);
                    var shown = d.Pages.Children.OfType<FrameworkElement>().Where(p => p.IsVisible).ToList();
                    if (palette == "") T.Ok(shown.Count == 1 && shown[0] == d.Pages.Children[i] && shown[0].ActualWidth <= d.PageScroll.ViewportWidth, $"第 {i + 1} 頁：一次只顯示一頁，寬度放得下");
                    T.Shot(d, $"settings-{theme}{palette}-{i}");
                }
            }

        // 設定檔的行號：同步剪貼簿 1、解析度 2、重開分頁 8、主機狀態 13、背景提醒 14
        foreach (var (name, line) in new[] { ("ClipboardSync", 1), ("FollowWindowSize", 2), ("RestoreTabs", 8), ("ShowHostStatus", 13), ("TabAlerts", 14) })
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

        string language = Saved()[12];
        d.Languages.SelectedIndex = 0;
        T.Ok(Saved()[12] == "" && d.StatusText.IsVisible && d.StatusText.Text == T.Tr("重新啟動 OmniHost 後會換成新的語言。"), "換語言：存檔並說明要重新啟動");
        d.Languages.SelectedItem = d.Languages.Items.OfType<ComboBoxItem>().Single(i => (string)i.Tag == language);
        T.Eq(Saved()[12], language, "語言選回來");

        T.Inv(w, "ExportTo", System.IO.Path.Combine(T.Data, "list.json"), null, false);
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
            T.Eq(Of(Application.Current.FindResource("MenuBarItemBackgroundSelected")), Of(Application.Current.FindResource("AccentFillColorDefaultBrush")), "滑過的底色和按鈕是同一個強調色");
            T.Eq(Of(settings.Background), Of(Application.Current.FindResource("ContextMenuBackground")), "換了深淺後，打開過的選單也跟著換");
        }
        Appearance.Set(new());
    }
}
