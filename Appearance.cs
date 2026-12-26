using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace OmniHost;

/// <summary>程式外觀（淺色／深色）與標題列顏色，存在設定資料夾的 appearance.json。改了立刻套用。</summary>
static class Appearance
{
    /// <summary>Theme：""（跟隨 Windows）、"light"、"dark"。Title："dark"（固定深色）、"light"（固定淺色）、"tab"（跟著分頁）、"custom"（自選，用 Custom）。</summary>
    public sealed record Settings(string Theme = "", string Title = "dark", string Custom = "#1F3A5F");

    static readonly string FilePath = AppPaths.File("appearance.json");
    public static Settings Current { get; private set; } = Load();
    /// <summary>標題列要重畫。</summary>
    public static event Action? Changed;

    static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) is { } s)
                return Parse(s.Custom) != null ? s : s with { Custom = new Settings().Custom };
        }
        catch (Exception e) when (e is IOException or JsonException) { }
        return new();
    }

    public static void Set(Settings settings)
    {
        if (settings == Current) return;
        Current = settings;
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings));
        }
        catch (IOException) { }
        ApplyTheme();
        Changed?.Invoke();
    }

    public static void ApplyTheme()
    {
        var mode = Current.Theme switch { "light" => ThemeMode.Light, "dark" => ThemeMode.Dark, _ => ThemeMode.System };
        if (Application.Current.ThemeMode != mode) Application.Current.ThemeMode = mode;
    }

    static Color? Parse(string? text)
    {
        try { return ColorConverter.ConvertFromString(text) is Color c ? Color.FromRgb(c.R, c.G, c.B) : null; }
        catch (Exception e) when (e is FormatException or NotSupportedException) { return null; }
    }

    /// <summary>固定深色比深色外觀的視窗底色（#202020）亮一點，首頁的頁籤才看得出來；跟著分頁時只用在遠端畫面。</summary>
    static readonly Color Dark = Color.FromRgb(0x32, 0x32, 0x32), DarkRemote = Color.FromRgb(0x20, 0x20, 0x20), Light = Color.FromRgb(0xDA, 0xDA, 0xDA);

    /// <summary>設定標題列的底色，傳回上面的文字要用的顏色（null = 跟著程式外觀）。</summary>
    /// <param name="remote">目前是遠端畫面（VNC、RDP、終端機），不是首頁或檔案。</param>
    public static ResourceDictionary? Paint(Panel bar, bool remote)
    {
        if (Current.Title == "tab" && !remote)
        {
            bar.SetResourceReference(Panel.BackgroundProperty, "SolidBackgroundFillColorBaseAltBrush");
            return null;
        }
        var back = Current.Title switch { "custom" => Parse(Current.Custom) ?? Dark, "tab" => DarkRemote, "light" => Light, _ => Dark };
        bar.Background = new SolidColorBrush(back);
        return InkOn(back);
    }

    /// <summary>底色上看得清楚的文字顏色：白字或黑字，取對比較高的。</summary>
    public static ResourceDictionary InkOn(Color back)
    {
        static double Linear(byte v) => v / 255.0 is var c && c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        double light = 0.2126 * Linear(back.R) + 0.7152 * Linear(back.G) + 0.0722 * Linear(back.B);
        return 1.05 / (light + 0.05) >= (light + 0.05) / 0.05 ? WhiteInk : BlackInk;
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
