using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace OmniHost;

/// <summary>選程式外觀與標題列顏色；選了立刻套用。</summary>
public partial class ColorsDialog : Window
{
    static readonly (string Hex, string Name)[] Presets =
        [("#1F3A5F", L.T("深藍")), ("#0F4C45", L.T("墨綠")), ("#4A2C5E", L.T("深紫")), ("#6B2D2D", L.T("暗紅")), ("#DCDCDC", L.T("淺灰"))];

    public ColorsDialog()
    {
        InitializeComponent();
        foreach (var (hex, name) in Presets) AddSwatch(hex, name);
        AddSwatch("", ""); // 從「其他顏色…」選的，有選過才出現
        Refresh();
    }

    void AddSwatch(string hex, string name)
    {
        var swatch = new RadioButton { Style = (Style)FindResource("Swatch"), GroupName = "Swatch", Tag = hex, ToolTip = name };
        AutomationProperties.SetName(swatch, name);
        if (hex.Length > 0) swatch.Background = (Brush)new BrushConverter().ConvertFromString(hex)!;
        swatch.Click += (_, _) => Pick((string)swatch.Tag);
        Swatches.Children.Add(swatch);
    }

    void Refresh()
    {
        var now = Appearance.Current;
        foreach (RadioButton r in Themes.Children) r.IsChecked = (string)r.Tag == now.Theme;
        foreach (RadioButton r in Titles.Children) r.IsChecked = (string)r.Tag == now.Title;
        Picker.Visibility = now.Title == "custom" ? Visibility.Visible : Visibility.Hidden;
        var own = (RadioButton)Swatches.Children[^1];
        bool preset = Presets.Any(p => p.Hex == now.Custom);
        own.Visibility = preset ? Visibility.Collapsed : Visibility.Visible;
        if (!preset)
        {
            own.Background = (Brush)new BrushConverter().ConvertFromString(now.Custom)!;
            own.Tag = own.ToolTip = now.Custom;
            AutomationProperties.SetName(own, now.Custom);
        }
        foreach (RadioButton r in Swatches.Children) r.IsChecked = (string)r.Tag == now.Custom;
        Appearance.Ink(HomeOther, Appearance.Paint(HomeBar, false));
        Appearance.Ink(RemoteBar, Appearance.Paint(RemoteBar, true));
    }

    void Change(Appearance.Settings settings) { Appearance.Set(settings); Refresh(); }

    void Theme_Click(object sender, RoutedEventArgs e) => Change(Appearance.Current with { Theme = (string)((RadioButton)sender).Tag });
    void Title_Click(object sender, RoutedEventArgs e) => Change(Appearance.Current with { Title = (string)((RadioButton)sender).Tag });
    void Pick(string hex) => Change(Appearance.Current with { Title = "custom", Custom = hex });
    void Reset_Click(object sender, RoutedEventArgs e) => Change(new());

    void Other_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.ColorDialog { FullOpen = true, Color = System.Drawing.ColorTranslator.FromHtml(Appearance.Current.Custom) };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) Pick($"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}");
    }
}
