using System.Windows;
using System.Windows.Media;

namespace OmniHost;

/// <summary>
/// 配色風格（色碼與 oMarker 相同）。做法：讀出系統樣式（Fluent）的每支畫刷，把強調色與中性色換成這組配色，
/// 做成一份資源蓋在上面，所以內建的按鈕、輸入框、選單也一起換，不必改每個畫面。
/// </summary>
static class Palettes
{
    /// <summary>底色、框（標題列）底色、浮起的底色（卡片、選單）、文字、次要文字、框線、深一點的框線、輸入框框線、強調色、強調色上的文字。</summary>
    public sealed record Colors(Color Back, Color Surface, Color Raised, Color Text, Color Muted,
                                Color Border, Color BorderStrong, Color InputBorder, Color Accent, Color OnAccent);

    public sealed record Palette(string Key, string Name, Colors Light, Colors Dark)
    {
        public Colors For(bool dark) => dark ? Dark : Light;
    }

    static Color Hex(string s) => (Color)ColorConverter.ConvertFromString("#" + s);

    static Colors Set(string colors) => colors.Split(' ').Select(Hex).ToArray() is var c
        ? new(c[0], c[1], c[2], c[3], c[4], c[5], c[6], c[7], c[8], c[9]) : null!;

    public static readonly Palette[] All =
    [
        new("forest", L.T("森林綠"),
            Set("FFFFFF F2F6F3 FFFFFF 25302A 56645B DBE5DE BFCDC3 82938A 2E7D4F FFFFFF"),
            Set("1C2420 161D1A 232C27 D6E2DA 97AA9E 2F3B34 3E4D44 6D8075 5CC08A 0F1A14")),
        new("mint", L.T("薄荷綠"),
            Set("FFFFFF EFF9F6 FFFFFF 21302C 52675F D4EBE4 B6D8CE 759389 0B7F6C FFFFFF"),
            Set("172220 121B19 1F2B28 D3E5DF 93ACA4 2A3A36 3A4D48 6A8780 4FD1B5 0B1A16")),
        new("matcha", L.T("抹茶（護眼）"),
            Set("FBFAF2 F0EFE1 FDFCF6 33362A 5D614B E0DECB CCC9AD 949178 5A7728 FFFFFF"),
            Set("22231C 1C1D17 2A2B23 E2E0CC AAA890 3A3A2F 4B4B3D 7C7B66 A9C46E 1A1C12")),
        new("classic", L.T("經典灰"),
            Set("FFFFFF F1F2F4 FFFFFF 2C2E33 61656C DCDEE2 C6C8CD 8D9199 2F6FD6 FFFFFF"),
            Set("282C34 21252B 2F343E D7DAE0 9DA5B4 3A404B 4B5263 727A88 61AFEF 1D2026")),
        new("contrast", L.T("高對比"),
            Set("FFFFFF F3F3F3 FFFFFF 000000 2E2E2E 767676 000000 000000 0047B3 FFFFFF"),
            Set("000000 0D0D0D 141414 FFFFFF D6D6D6 8C8C8C FFFFFF FFFFFF 7CC4FF 000000")),
    ];

    /// <summary>以 a、b 兩色依比例混合（amount = a 占的比例）。</summary>
    public static Color Mix(Color a, Color b, double amount)
    {
        byte M(byte x, byte y) => (byte)Math.Round(x * amount + y * (1 - amount));
        return Color.FromRgb(M(a.R, b.R), M(a.G, b.G), M(a.B, b.B));
    }

    static double Luminance(Color c)
    {
        static double Linear(byte v) => v / 255.0 is var x && x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    }

    /// <summary>兩色的對比（1～21），文字至少要 4.5 才夠清楚。</summary>
    public static double Contrast(Color a, Color b) => (Math.Max(Luminance(a), Luminance(b)) + 0.05) / (Math.Min(Luminance(a), Luminance(b)) + 0.05);

    /// <summary>
    /// 換成自選的強調色。太淺（淺色外觀）或太深（深色外觀）時，往黑或白調到放在底色上、以及上面放文字都看得清楚（標題列上只是一條線，3 就夠）。
    /// </summary>
    public static Colors WithAccent(Colors p, Color accent, bool dark)
    {
        var ink = dark ? Color.FromRgb(0x12, 0x12, 0x12) : System.Windows.Media.Colors.White;
        for (double keep = 1; keep >= 0; keep -= 0.05)
        {
            var c = Mix(accent, dark ? System.Windows.Media.Colors.White : System.Windows.Media.Colors.Black, keep);
            if (Contrast(c, ink) >= 4.5 && Contrast(c, p.Back) >= 4.5 && Contrast(c, p.Surface) >= 3 && Contrast(c, p.Raised) >= 4.5) return p with { Accent = c, OnAccent = ink };
        }
        return p;
    }

    /// <summary>Windows 原本的顏色（只選了強調色、沒選配色時用）。</summary>
    public static Colors Windows(ResourceDictionary fluent, bool dark)
    {
        Color Of(string key) => fluent[key] is SolidColorBrush { Color.A: 255 } b ? b.Color : dark ? Color.FromRgb(0x2C, 0x2C, 0x2C) : System.Windows.Media.Colors.White;
        Color text = dark ? System.Windows.Media.Colors.White : Color.FromRgb(0x1A, 0x1A, 0x1A), back = Of("SolidBackgroundFillColorBaseBrush"), accent = Of("AccentFillColorDefaultBrush");
        return new(back, Of("SolidBackgroundFillColorBaseAltBrush"), Of("CardBackgroundFillColorDefaultBrush"), text, text, back, back, back, accent, text);
    }

    /// <summary>用這組配色蓋過系統樣式的資源。</summary>
    /// <param name="fluent">系統樣式（淺色或深色）的資源。</param>
    /// <param name="accentOnly">只換強調色，其他維持系統的顏色。</param>
    public static ResourceDictionary Overrides(ResourceDictionary fluent, Colors p, bool dark, bool accentOnly = false)
    {
        Color Of(string key) => fluent[key] is SolidColorBrush b ? b.Color : default;
        // 系統樣式用到的強調色有深淺好幾階，逐一認出來
        Color system = Of("SystemFillColorAttentionBrush"), fill = Of("AccentFillColorDefaultBrush");
        var accents = new HashSet<Color> { fill, Of("AccentTextFillColorPrimaryBrush"), Of("AccentTextFillColorSecondaryBrush"), Of("AccentTextFillColorTertiaryBrush") };
        // 選取的底色：上面是一般文字，深色時要用暗一點的強調色才看得清楚
        double share = 0.45;
        while (share > 0.1 && Contrast(Mix(p.Accent, p.Back, share), p.Text) < 4.5) share -= 0.05;
        var selected = dark ? Mix(p.Accent, p.Back, share) : p.Accent;

        Color? Map(string key, Color c)
        {
            if (key.Contains("ColorDark") || key.Contains("ColorLight")) return null; // 固定深色、固定淺色，不跟著主題
            if (key == "AccentTextFillColorPrimaryBrush") return Mix(p.Accent, p.Text, 0.8); // 當文字用，深一點才夠清楚
            if (accentOnly) return c == system ? selected : accents.Contains(c) ? p.Accent : dark && c.ToString() == "#FF000000" ? p.OnAccent : null;
            switch (key)
            {
                case "SolidBackgroundFillColorBaseAltBrush": return p.Surface;
                case "TextFillColorPrimaryBrush": return p.Text;
                case "TextFillColorTertiaryBrush": return p.Muted;
                case "CardBackgroundFillColorDefaultBrush" or "ControlFillColorDefaultBrush": return p.Raised;
            }
            if (c == system) return selected;
            if (accents.Contains(c)) return p.Accent;
            return (dark, c.ToString()) switch
            {
                (false, "#E4000000") => p.Text,
                (false, "#9E000000") or (true, "#C5FFFFFF") => p.Muted,
                (true, "#FFFFFFFF") when key.Contains("Foreground") => p.Text,
                (true, "#FF000000") => p.OnAccent,
                (false, "#FFF3F3F3" or "#FFFAFAFA") or (true, "#FF202020") => p.Back,
                (false, "#FFF9F9F9") or (true, "#FF2C2C2C" or "#FF282828") => p.Raised,
                (false, "#80F9F9F9" or "#4DF9F9F9") => p.Surface, // 按鈕滑過、按下
                (false, "#0F000000") or (true, "#12FFFFFF" or "#15FFFFFF" or "#19000000") when !key.Contains("Background") && !key.Contains("Fill") => p.Border,
                (false, "#29000000") or (true, "#18FFFFFF" or "#33000000") => p.BorderStrong,
                (false, "#72000000") or (true, "#8BFFFFFF") => p.InputBorder,
                _ => null,
            };
        }

        var result = new ResourceDictionary { ["SystemAccentColor"] = p.Accent };
        foreach (var key in fluent.Keys.OfType<string>().Where(k => !k.EndsWith("Style") && !k.EndsWith("Template")))
        {
            Brush? brush = null;
            if (fluent[key] is SolidColorBrush solid)
            {
                if (Map(key, solid.Color) is { } c) brush = new SolidColorBrush(c) { Opacity = solid.Opacity };
            }
            else if (fluent[key] is LinearGradientBrush gradient && gradient.GradientStops.Any(s => Map(key, s.Color) != null))
            {
                var copy = gradient.Clone();
                foreach (var stop in copy.GradientStops) stop.Color = Map(key, stop.Color) ?? stop.Color;
                brush = copy;
            }
            if (brush == null) continue;
            brush.Freeze();
            result[key] = brush;
        }
        return result;
    }

    static readonly string[] AnsiLight = ["#24292f", "#cf222e", "#116329", "#7d4e00", "#0550ae", "#8250df", "#1b7c83", "#6e7781",
                                          "#57606a", "#a40e26", "#1a7f37", "#633c01", "#0969da", "#a475f9", "#3192aa", "#8c959f"];
    static readonly string[] AnsiDark = ["#3f4451", "#e06c75", "#98c379", "#e5c07b", "#61afef", "#c678dd", "#56b6c2", "#d7dae0",
                                         "#5c6370", "#ef7b85", "#a5d48a", "#f0cd8c", "#74bbf5", "#d38ce6", "#66c6d1", "#f0f2f5"];
    static readonly string[] AnsiNames = ["black", "red", "green", "yellow", "blue", "magenta", "cyan", "white",
                                          "brightBlack", "brightRed", "brightGreen", "brightYellow", "brightBlue", "brightMagenta", "brightCyan", "brightWhite"];

    /// <summary>終端機（xterm.js）的配色。</summary>
    public static Dictionary<string, string> Terminal(Color back, Color text, Color accent, bool dark)
    {
        static string Css(Color c) => $"#{c.R:x2}{c.G:x2}{c.B:x2}";
        var ansi = dark ? AnsiDark : AnsiLight;
        var theme = Enumerable.Range(0, 16).ToDictionary(i => AnsiNames[i], i => ansi[i]);
        theme["background"] = Css(back);
        theme["foreground"] = Css(text);
        theme["cursor"] = Css(accent);
        theme["selectionBackground"] = Css(accent) + "40";
        return theme;
    }
}
