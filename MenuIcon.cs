using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;

namespace OmniHost;

/// <summary>選單項目左邊的圖示。XAML 用 Icon="{local:MenuIcon &#xE713;}"，程式碼用 MenuIcon.Of。顏色跟著項目的文字（刪除是紅字）。</summary>
public sealed class MenuIconExtension(string glyph) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider services) => MenuIcon.Of(glyph);
}

static class MenuIcon
{
    public static TextBlock Of(string glyph) => new() { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14, Opacity = 0.8 };
}
