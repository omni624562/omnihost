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
        AddPalette("", L.T("Windows 原色"));
        foreach (var p in Palettes.All) AddPalette(p.Key, p.Name);
        foreach (var (hex, name) in Presets) AddSwatch(hex, name);
        AddSwatch("", ""); // 從「其他顏色…」選的，有選過才出現
        Refresh();
    }

    void AddPalette(string key, string name)
    {
        var card = new RadioButton { Style = (Style)FindResource("PaletteCard"), GroupName = "Palette", Tag = key };
        AutomationProperties.SetName(card, name);
        card.Click += (_, _) => Change(Appearance.Current with { Palette = key });
        PaletteCards.Children.Add(card);
    }

    /// <summary>卡片的小縮圖：依目前的深淺畫出標題列、底色與強調色。</summary>
    static StackPanel Thumbnail(string key, string name)
    {
        bool dark = Appearance.IsDark;
        var p = Palettes.All.FirstOrDefault(x => x.Key == key)?.For(dark);
        Brush Of(Color? c, string windows) => c is { } x ? new SolidColorBrush(x) : (Brush)Appearance.Windows(windows);
        var accent = Of(p?.Accent, "AccentFillColorDefaultBrush");
        var picture = new Border
        {
            Height = 34, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), ClipToBounds = true,
            BorderBrush = Of(p?.BorderStrong, "ControlStrokeColorSecondaryBrush"), Background = Of(p?.Back, "SolidBackgroundFillColorBaseBrush"),
            Child = new DockPanel { Children = {
                Docked(new Border { Height = 10, Background = Of(p?.Surface, "SolidBackgroundFillColorBaseAltBrush") }),
                new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), Children = {
                    new Border { Width = 22, Height = 8, CornerRadius = new CornerRadius(3), Background = accent },
                    new Border { Width = 34, Height = 3, Margin = new Thickness(6, 0, 0, 0), Background = Of(p?.Muted, "TextFillColorSecondaryBrush") } } } } },
        };
        static Border Docked(Border b) { DockPanel.SetDock(b, Dock.Top); return b; }
        var text = new TextBlock { Text = name, FontSize = 12, Margin = new Thickness(0, 5, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        return new StackPanel { Children = { picture, text } };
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
        foreach (RadioButton r in PaletteCards.Children)
        {
            r.IsChecked = (string)r.Tag == now.Palette;
            r.Content = Thumbnail((string)r.Tag, AutomationProperties.GetName(r));
        }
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
