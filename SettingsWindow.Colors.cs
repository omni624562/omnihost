using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace OmniHost;

/// <summary>設定視窗的「外觀」：程式外觀、配色、強調色、標題列顏色與字型；選了立刻套用。</summary>
public partial class SettingsWindow
{
    static readonly (string Hex, string Name)[] Presets =
        [("#1F3A5F", L.T("深藍")), ("#0F4C45", L.T("墨綠")), ("#4A2C5E", L.T("深紫")), ("#6B2D2D", L.T("暗紅")), ("#DCDCDC", L.T("淺灰"))];
    static readonly (string Hex, string Name)[] AccentPresets =
        [("#2E7D4F", L.T("綠色")), ("#0B7F6C", L.T("青色")), ("#7A4FC4", L.T("紫色")), ("#C23A78", L.T("粉紅色")), ("#B8520F", L.T("橘色"))];

    void BuildColors()
    {
        AddPalette("", L.T("Windows 原色"));
        foreach (var p in Palettes.All) AddPalette(p.Key, p.Name);
        foreach (var (hex, name) in Presets.Append(("", ""))) AddSwatch(Swatches, hex, name, Pick); // 最後一個是從「其他顏色…」選的，有選過才出現
        foreach (var (hex, name) in AccentPresets.Append(("", ""))) AddSwatch(Accents, hex, name, PickAccent);
        TerminalSizes.ItemsSource = Enumerable.Range(Appearance.MinSize, Appearance.MaxSize - Appearance.MinSize + 1).Select(n => n == Appearance.DefaultSize ? L.F($"{n}（預設）") : n.ToString()).ToList();
        Refresh();
        Loaded += async (_, _) =>
        {
            (_textFonts, _codeFonts) = (await ServerProfile.TextFonts, await ServerProfile.MonospaceFonts);
            ShowFonts();
        };
    }

    List<string> _textFonts = [], _codeFonts = []; // 開啟視窗後在背景查，查好才列出來
    bool _showing; // 正在顯示目前的設定，不是使用者選的

    void ShowFonts()
    {
        // 第一個是預設；選過的字型不在清單裡（還沒查完、這台電腦沒安裝）也列出來
        static void Show(ComboBox box, string standard, List<string> fonts, string selected)
        {
            box.ItemsSource = (selected.Length > 0 && !fonts.Contains(selected) ? fonts.Prepend(selected) : fonts).Prepend(standard).ToList();
            box.SelectedItem = selected.Length > 0 ? selected : standard;
        }
        _showing = true;
        Show(UiFonts, L.T("Windows 預設"), _textFonts, Appearance.Current.UiFont);
        Show(CodeFonts, L.F($"{Appearance.DefaultCodeFont}（預設）"), [.. _codeFonts.Where(f => f != Appearance.DefaultCodeFont)], Appearance.Current.CodeFont);
        TerminalSizes.SelectedIndex = Appearance.TerminalSize - Appearance.MinSize;
        _showing = false;
    }

    void Font_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_showing) return;
        static string Chosen(ComboBox box) => box.SelectedIndex > 0 ? (string)box.SelectedItem : "";
        int size = TerminalSizes.SelectedIndex + Appearance.MinSize;
        Appearance.Set(Appearance.Current with { UiFont = Chosen(UiFonts), CodeFont = Chosen(CodeFonts), TerminalSize = size == Appearance.DefaultSize ? 0 : size });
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

    void AddSwatch(Panel panel, string hex, string name, Action<string> pick)
    {
        var swatch = new RadioButton { Style = (Style)FindResource("Swatch"), GroupName = panel.Name, Tag = hex, ToolTip = name };
        AutomationProperties.SetName(swatch, name);
        if (hex.Length > 0) swatch.Background = (Brush)new BrushConverter().ConvertFromString(hex)!;
        swatch.Click += (_, _) => pick((string)swatch.Tag);
        panel.Children.Add(swatch);
    }

    /// <summary>勾選目前的顏色；自己挑的顏色列在最後一個色票。</summary>
    static void ShowSwatch(Panel panel, (string Hex, string Name)[] presets, string color)
    {
        var own = (RadioButton)panel.Children[^1];
        bool mine = color.Length > 0 && !presets.Any(p => p.Hex == color);
        own.Visibility = mine ? Visibility.Visible : Visibility.Collapsed;
        own.Tag = mine ? color : null;
        if (mine)
        {
            own.Background = (Brush)new BrushConverter().ConvertFromString(color)!;
            own.ToolTip = color;
            AutomationProperties.SetName(own, color);
        }
        foreach (RadioButton r in panel.Children) r.IsChecked = (string?)r.Tag == color;
    }

    void Refresh()
    {
        var now = Appearance.Current;
        _showing = true;
        Themes.SelectedItem = Themes.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == now.Theme) ?? Themes.Items[0];
        Titles.SelectedItem = Titles.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == now.Title) ?? Titles.Items[2];
        _showing = false;
        foreach (RadioButton r in PaletteCards.Children)
        {
            r.IsChecked = (string)r.Tag == now.Palette;
            r.Content = Thumbnail((string)r.Tag, AutomationProperties.GetName(r));
        }
        Picker.Visibility = now.Title == "custom" ? Visibility.Visible : Visibility.Collapsed;
        ShowFonts();
        ShowSwatch(Swatches, Presets, now.Custom);
        ShowSwatch(Accents, AccentPresets, now.Accent);
        Appearance.Ink(HomeOther, Appearance.Paint(HomeBar));
        Appearance.Ink(RemoteOther, Appearance.Paint(RemoteBar));
    }

    void Change(Appearance.Settings settings) { Appearance.Set(settings); Refresh(); }

    void Theme_Changed(object sender, SelectionChangedEventArgs e) { if (!_showing) Change(Appearance.Current with { Theme = (string)((ComboBoxItem)Themes.SelectedItem).Tag }); }
    void Title_Changed(object sender, SelectionChangedEventArgs e) { if (!_showing) Change(Appearance.Current with { Title = (string)((ComboBoxItem)Titles.SelectedItem).Tag }); }
    void Pick(string hex) => Change(Appearance.Current with { Title = "custom", Custom = hex });
    void Reset_Click(object sender, RoutedEventArgs e) => Change(new());

    void Accent_Click(object sender, RoutedEventArgs e) => PickAccent("");
    void PickAccent(string hex) => Change(Appearance.Current with { Accent = hex });

    static void Choose(string color, Action<string> pick)
    {
        using var dialog = new System.Windows.Forms.ColorDialog { FullOpen = true, Color = System.Drawing.ColorTranslator.FromHtml(color) };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) pick($"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}");
    }

    void Other_Click(object sender, RoutedEventArgs e) => Choose(Appearance.Current.Custom, Pick);
    void OtherAccent_Click(object sender, RoutedEventArgs e) => Choose(Appearance.Current.Accent is { Length: > 0 } a ? a : AccentPresets[0].Hex, PickAccent);
}
