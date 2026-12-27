using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OmniHost;

/// <summary>「顏色」設定：程式外觀、標題列顏色、每種組合的文字都看得清楚。</summary>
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

    public static async Task Run(MainWindow w)
    {
        T.Section("顏色設定");
        var bar = (Grid)T.Fld(w, "TitleBar")!;
        object home = T.Tabs(w)[0], remote = T.Tabs(w).Last();
        T.Eq(Of(bar.Background).ToString(), "#FF323232", "預設：標題列固定深色");
        w.Width = 1000;

        // 每種組合：標題列上的每段文字和它後面的底色對比都夠
        var bad = new List<string>();
        foreach (string theme in new[] { "light", "dark" })
            foreach (var (title, custom) in new[] { ("dark", "#1F3A5F"), ("light", "#1F3A5F"), ("tab", "#1F3A5F"), ("custom", "#1F3A5F"), ("custom", "#DCDCDC"), ("custom", "#7A7A7A") })
                foreach (var tab in new[] { home, remote })
                {
                    Appearance.Set(new(theme, title, custom));
                    T.Inv(w, "SelectTab", tab);
                    await Task.Delay(120);
                    string name = $"{theme}-{title}{(title == "custom" ? custom[1..] : "")}-{(tab == home ? "home" : "remote")}";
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
                    if (name is "light-light-remote" or "light-dark-home" or "light-tab-home" or "light-custom1F3A5F-home" or "light-customDCDCDC-remote" or "dark-dark-home") T.Shot(w, "colors-" + name);
                }
        T.Ok(bad.Count == 0, "24 種組合的文字都看得清楚" + (bad.Count > 0 ? "：" + string.Join("、", bad) : ""));

        Appearance.Set(new("light", "tab"));
        T.Inv(w, "SelectTab", home);
        T.Ok(Light(Of(bar.Background)) > 0.5, "跟著程式外觀：首頁是淺色");
        T.Inv(w, "SelectTab", remote);
        T.Ok(Light(Of(bar.Background)) > 0.5, "跟著程式外觀：遠端畫面也是淺色");
        Appearance.Set(new("light", "light"));
        T.Eq(Of(bar.Background).ToString(), "#FFDADADA", "固定淺色：遠端畫面也是淺色");
        T.Inv(w, "SelectTab", home);
        T.Eq(Of(bar.Background).ToString(), "#FFDADADA", "固定淺色：首頁同一個顏色");
        T.Inv(w, "SelectTab", remote);
        Appearance.Set(new("light", "tab"));
        T.Has(File.ReadAllText(Path.Combine(T.Data, "appearance.json")), "\"tab\"", "設定有存檔");

        var detached = new DetachedWindow(w.Resources) { ShowActivated = false, Width = 500, Height = 300 };
        detached.SetContent(new Grid(), (ISessionView)T.Fld(remote, "View")!, "", Brushes.Gray);
        detached.Show();
        Appearance.Set(new("light", "custom", "#4A2C5E"));
        T.Eq(Of(((Grid)T.Fld(detached, "TitleBar")!).Background).ToString(), "#FF4A2C5E", "獨立視窗立刻跟著換");
        detached.Dismiss();

        var d = new SettingsWindow { Owner = w };
        d.Sections.SelectedIndex = 1;
        d.Show();
        RadioButton Radio(string panel, string tag) => ((Panel)T.Fld(d, panel)!).Children.OfType<RadioButton>().Single(r => (string)r.Tag == tag);
        ComboBox Combo(string name) => (ComboBox)T.Fld(d, name)!;
        void Pick(string name, string tag) => Combo(name).SelectedItem = Combo(name).Items.Cast<ComboBoxItem>().Single(i => (string)i.Tag == tag);
        void Click(RadioButton r) => r.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await Task.Delay(300);
        T.Ok((string)((ComboBoxItem)Combo("Titles").SelectedItem).Tag == "custom" && Radio("Swatches", "#4A2C5E").IsChecked == true, "視窗顯示目前的選擇");
        T.Shot(d, "colors-dialog");
        double height = d.ActualHeight;
        T.Inv(d, "Pick", "#7A5C00");
        T.Ok(Radio("Swatches", "#7A5C00") is { IsVisible: true, IsChecked: true }, "自己挑的顏色也列成一個色票");
        Pick("Titles", "dark");
        Pick("Themes", "dark");
        await Task.Delay(300);
        T.Ok(Appearance.Current is { Title: "dark", Theme: "dark", Custom: "#7A5C00" } && !((UIElement)T.Fld(d, "Picker")!).IsVisible && d.ActualHeight == height, "選別的就收起色票，記得挑過的顏色");
        T.Shot(d, "colors-dialog-dark");
        T.Inv(d, "Reset_Click", null, null);
        T.Eq(Appearance.Current, new Appearance.Settings(), "還原預設");
        d.Close();
    }
}
