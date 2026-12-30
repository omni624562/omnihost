using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace OmniHost;

/// <summary>程式外觀（淺色／深色）、配色與字型，存在設定資料夾的 appearance.json。改了立刻套用。</summary>
static class Appearance
{
    /// <summary>Theme：""（跟隨 Windows）、"light"、"dark"；標題列也跟著。
    /// Palette：配色風格，""＝Windows 原本的顏色。Accent：自選的強調色，""＝跟著配色。
    /// UiFont：介面字型，""＝Windows 的字型。CodeFont：終端機與程式碼的字型，""＝Cascadia Mono。TerminalSize：終端機字級，0＝14。</summary>
    public sealed record Settings(string Theme = "", string Palette = "", string Accent = "", string UiFont = "", string CodeFont = "", int TerminalSize = 0);

    // ── 字型 ─────────────────────────────────────────────

    public const string DefaultCodeFont = "Cascadia Mono";
    public const int DefaultSize = 14, MinSize = 8, MaxSize = 32; // 範圍和 terminal.html 相同

    /// <summary>介面文字的字型；選的字型缺字或這台電腦沒有時，用 Windows 的字型補上。</summary>
    public static FontFamily UiFont => Current.UiFont.Length > 0 ? new($"{Current.UiFont}, {SystemFonts.MessageFontFamily.Source}, Microsoft JhengHei UI") : SystemFonts.MessageFontFamily;
    static FontFamily CodeFont => new((Current.CodeFont.Length > 0 ? Current.CodeFont + ", " : "") + "Cascadia Mono, Consolas, Microsoft JhengHei UI");
    public static int TerminalSize => Current.TerminalSize > 0 ? Current.TerminalSize : DefaultSize;

    static void ApplyFonts()
    {
        Application.Current.Resources["UiFont"] = UiFont;
        Application.Current.Resources["CodeFont"] = CodeFont;
    }

    static readonly string FilePath = AppPaths.File("appearance.json");
    public static Settings Current { get; private set; } = Load();
    /// <summary>標題列要重畫。</summary>
    public static event Action? Changed;

    static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) is { } s)
                return s with { Accent = Parse(s.Accent) != null ? s.Accent : "",
                                  UiFont = s.UiFont ?? "", CodeFont = s.CodeFont ?? "", TerminalSize = s.TerminalSize is >= MinSize and <= MaxSize ? s.TerminalSize : 0 };
        }
        catch (Exception e) when (e is IOException or JsonException) { }
        return new();
    }

    /// <summary>匯入檔裡的外觀：看不懂的值用預設的。字型只收這台電腦有的（這裡沒有的字型用不到，來路不明的字型路徑也不能打開）。</summary>
    public static Settings Checked(Settings s)
    {
        static string Font(string name) => Fonts.SystemFontFamilies.Any(f => f.Source == name) ? name : "";
        return new(s.Theme is "light" or "dark" ? s.Theme : "", Palettes.All.Any(p => p.Key == s.Palette) ? s.Palette : "",
                   s.Accent.Length == 7 && s.Accent[0] == '#' && s.Accent.Skip(1).All(char.IsAsciiHexDigit) ? s.Accent : "",
                   Font(s.UiFont), Font(s.CodeFont), s.TerminalSize is >= MinSize and <= MaxSize ? s.TerminalSize : 0);
    }

    public static void Set(Settings settings)
    {
        if (settings == Current) return;
        Current = settings;
        try
        {
            AppPaths.Write(FilePath, JsonSerializer.Serialize(settings));
        }
        catch (IOException) { }
        ApplyTheme();
        Changed?.Invoke();
    }

    /// <summary>程式啟動時呼叫一次。</summary>
    public static void Start()
    {
        ApplyTheme();
        // 下拉選單的列：系統範本沒有底色，文字以外的空白點不到，補上透明的底（Loaded 不會送到類別的處理常式，所以用第一次排版）
        EventManager.RegisterClassHandler(typeof(ComboBoxItem), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler((i, _) =>
        {
            if (VisualTreeHelper.GetChildrenCount((DependencyObject)i) > 0 && VisualTreeHelper.GetChild((DependencyObject)i, 0) is Panel { Background: null } row) row.Background = Brushes.Transparent;
        }));
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((w, _) => PaintWindow((Window)w)));
        // 關著的選單收不到換色的通知（不在視窗裡）；打開過的選單直接掛上程式的資源，之後就會跟著換
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler((m, _) =>
        {
            var merged = ((ContextMenu)m).Resources.MergedDictionaries;
            if (merged.Count == 0) merged.Add(Application.Current.Resources);
        }));
        // Windows 換了深淺或輔色：系統樣式會整份換掉，等它換完再套一次
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            ApplyTheme();
            Changed?.Invoke();
        });
    }

    static ResourceDictionary? _overrides;

    static ResourceDictionary? Fluent => Application.Current.Resources.MergedDictionaries.FirstOrDefault(d => d.Source?.OriginalString.Contains("Themes/Fluent") == true);
    /// <summary>目前實際是深色（跟隨 Windows 時看 Windows 的設定）。</summary>
    public static bool IsDark => Fluent?.Source.OriginalString.Contains("Dark") == true;
    /// <summary>選用的配色風格；Windows 的高對比模式優先，那時不套用。</summary>
    static Palettes.Palette? Palette => SystemParameters.HighContrast ? null : Palettes.All.FirstOrDefault(p => p.Key == Current.Palette);

    /// <summary>Windows 原本的顏色（選配色的縮圖用）。</summary>
    public static object Windows(string key) => Fluent?[key] ?? Application.Current.FindResource(key);

    static Color? Accent => SystemParameters.HighContrast ? null : Parse(Current.Accent);

    /// <summary>用選用的配色與強調色蓋過系統樣式（null = 用 Windows 原本的顏色）。</summary>
    public static ResourceDictionary? Overrides(ResourceDictionary fluent, bool dark)
    {
        if (Palette == null && Accent == null) return null;
        var colors = Palette?.For(dark) ?? Palettes.Windows(fluent, dark);
        return Palettes.Overrides(fluent, Accent is { } a ? Palettes.WithAccent(colors, a, dark) : colors, dark, accentOnly: Palette == null);
    }

    /// <summary>「跟隨程式」的終端機底色（和首頁同一個底色）與整組配色。</summary>
    public static Color TerminalBack => ((SolidColorBrush)Application.Current.FindResource("SolidBackgroundFillColorBaseBrush")).Color;
    public static Dictionary<string, string> TerminalColors
    {
        get
        {
            Color text = IsDark ? Color.FromRgb(0xE6, 0xE6, 0xE6) : Color.FromRgb(0x2C, 0x2E, 0x33);
            return Palettes.Terminal(TerminalBack, Palette?.For(IsDark).Text ?? text, Palette != null || Accent != null ? ((SolidColorBrush)Application.Current.FindResource("AccentFillColorDefaultBrush")).Color : text, IsDark);
        }
    }

    /// <summary>視窗的底色、系統畫的標題列與外框（對話框會用到）跟著配色，不用 Windows 的輔色。</summary>
    static void PaintWindow(Window w)
    {
        w.SetResourceReference(Control.FontFamilyProperty, "UiFont");
        var p = Palette?.For(IsDark);
        if (p != null) w.SetResourceReference(Control.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        else if (w.ReadLocalValue(Control.BackgroundProperty) != DependencyProperty.UnsetValue) w.ClearValue(Control.BackgroundProperty);
        nint handle = new WindowInteropHelper(w).Handle;
        if (handle == 0) return;
        // Windows 11 才有，舊版會傳回錯誤，不影響使用
        void Set(int attribute, Color? c)
        {
            int value = c is { } x ? x.R | x.G << 8 | x.B << 16 : -1; // -1 = 用系統的顏色
            DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int));
        }
        Set(34, p?.BorderStrong);
        Set(35, p?.Surface);
        Set(36, p?.Text);
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    /// <summary>Windows 的應用程式是不是深色。Windows 10 1809 沒改過就沒有這個值，那時是淺色（ThemeMode.System 會當成深色，所以自己判斷）。</summary>
    static bool WindowsIsDark => Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", null) is 0;

    static void ApplyTheme()
    {
        ApplyFonts();
        var mode = Current.Theme == "dark" || Current.Theme == "" && WindowsIsDark ? ThemeMode.Dark : ThemeMode.Light;
        if (Application.Current.ThemeMode != mode) Application.Current.ThemeMode = mode;
        var merged = Application.Current.Resources.MergedDictionaries;
        var overrides = Fluent is { } fluent ? Overrides(fluent, IsDark) : null;
        if (overrides != null) merged.Add(overrides); // 放在最後面才蓋得過；先加新的再拿掉舊的，中間不會閃回原本的顏色
        if (_overrides != null) merged.Remove(_overrides);
        _overrides = overrides;
        // 檔案的選取列：強調色的淡色底（淺色、深色都看得清楚）
        var accent = ((SolidColorBrush)Application.Current.FindResource("AccentFillColorDefaultBrush")).Color; // 自選的強調色也在這裡
        Application.Current.Resources["SelectedRowBrush"] = new SolidColorBrush(accent) { Opacity = 0.28 };
        // 選單：滑過用強調色的淡色底，外框比系統樣式深一點，和後面的畫面分得開
        Application.Current.Resources["MenuBarItemBackgroundSelected"] = new SolidColorBrush(((SolidColorBrush)Application.Current.FindResource("AccentFillColorDefaultBrush")).Color) { Opacity = IsDark ? 0.24 : 0.12 };
        // 圓鈕選單裡目前的分頁：同一個顏色，比滑過深一點
        Application.Current.Resources["MenuCurrentBrush"] = new SolidColorBrush(((SolidColorBrush)Application.Current.FindResource("AccentFillColorDefaultBrush")).Color) { Opacity = IsDark ? 0.3 : 0.2 };
        // 設定視窗：左邊的底色、右邊一頁的底色、欄位與按鈕的外框；沒選配色時用強調色調出很淡的底色
        var (nav, page, field) = Palette?.For(IsDark) is { } p ? (p.Surface, p.Back, p.BorderStrong)
            : TerminalBack is var back && SystemParameters.HighContrast ? (back, back, ((SolidColorBrush)Application.Current.FindResource("TextFillColorPrimaryBrush")).Color)
            : IsDark ? (Palettes.Mix(accent, back, 0.08), back, Palettes.Mix(accent, Colors.Gray, 0.25)) : (Palettes.Mix(accent, Colors.White, 0.07), Colors.White, Palettes.Mix(accent, Colors.White, 0.35));
        Application.Current.Resources["SettingsNavBrush"] = new SolidColorBrush(nav);
        Application.Current.Resources["SettingsPageBrush"] = new SolidColorBrush(page);
        Application.Current.Resources["FieldBorderBrush"] = new SolidColorBrush(field);
        foreach (string key in new[] { "ContextMenuBorderBrush", "FlyoutBorderBrush" })
            Application.Current.Resources[key] = Application.Current.FindResource("ControlStrokeColorSecondaryBrush");
        foreach (Window w in Application.Current.Windows) PaintWindow(w);
    }

    static Color? Parse(string? text)
    {
        try { return ColorConverter.ConvertFromString(text) is Color c ? Color.FromRgb(c.R, c.G, c.B) : null; }
        catch (Exception e) when (e is FormatException or NotSupportedException) { return null; }
    }

    /// <summary>沒選配色時的標題列底色。深色比視窗底色（#202020）亮一點，目前的頁籤才看得出來。</summary>
    static readonly Color Dark = Color.FromRgb(0x32, 0x32, 0x32), Light = Color.FromRgb(0xDA, 0xDA, 0xDA);

    /// <summary>配色的標題列底色：比框的底色再深（深色外觀是再亮）一點，目前的分頁和工具列那一區才浮得出來。</summary>
    public static Color? Strip(Palettes.Colors? p) => p == null ? null : Palettes.Mix(p.Text, p.Surface, 0.12);

    /// <summary>標題列跟著程式外觀與配色上色，傳回上面的文字要用的顏色（null = Windows 的高對比模式，用系統的顏色）。</summary>
    public static ResourceDictionary? Paint(Panel bar)
    {
        if (SystemParameters.HighContrast)
        {
            bar.SetResourceReference(Panel.BackgroundProperty, "SolidBackgroundFillColorBaseAltBrush");
            return null;
        }
        var back = Strip(Palette?.For(IsDark)) ?? (IsDark ? Dark : Light);
        bar.Background = new SolidColorBrush(back);
        return InkOn(back);
    }

    /// <summary>底色上看得清楚的文字顏色：白字或黑字，取對比較高的。</summary>
    public static ResourceDictionary InkOn(Color back)
    {
        return Palettes.Contrast(System.Windows.Media.Colors.White, back) >= Palettes.Contrast(System.Windows.Media.Colors.Black, back) ? WhiteInk : BlackInk;
    }

    /// <summary>目前分頁上緣的強調色線：標題列和內容顏色接近的配色也看得出是哪一個（有顏色標籤的分頁已經有色條，不畫）。</summary>
    public static void Mark(Border header, bool on)
    {
        header.BorderThickness = new Thickness(0, Palette != null || Accent != null ? 2 : 0, 0, 0);
        if (on) header.SetResourceReference(Border.BorderBrushProperty, "AccentFillColorDefaultBrush");
        else header.BorderBrush = Brushes.Transparent;
    }

    /// <summary>讓元件（連同裡面的內容）改用這組文字顏色；null = 還原成跟著程式外觀。</summary>
    public static void Ink(FrameworkElement element, ResourceDictionary? ink)
    {
        var merged = element.Resources.MergedDictionaries;
        if (merged.Count == (ink == null ? 0 : 1) && merged.FirstOrDefault() == ink) return;
        merged.Clear();
        if (ink != null) merged.Add(ink);
    }

    // 蓋過系統主題的同名資源：文字與滑過底色
    public static readonly ResourceDictionary WhiteInk = NewInk(255, 0xC5, 0x18, 0x10), BlackInk = NewInk(0, 0xB0, 0x14, 0x0C);

    static ResourceDictionary NewInk(byte v, byte secondary, byte hover, byte pressed)
    {
        SolidColorBrush B(byte a) { var b = new SolidColorBrush(Color.FromArgb(a, v, v, v)); b.Freeze(); return b; }
        return new()
        {
            ["TextFillColorPrimaryBrush"] = B(255),
            ["TextFillColorSecondaryBrush"] = B(secondary),
            ["SubtleFillColorSecondaryBrush"] = B(hover),
            ["SubtleFillColorTertiaryBrush"] = B(pressed),
        };
    }
}
