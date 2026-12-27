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
