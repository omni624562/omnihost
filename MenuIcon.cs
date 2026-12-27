using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;

namespace OmniHost;

/// <summary>選單項目左邊的圖示。XAML 用 Icon="{local:MenuIcon &#xE713;}"，程式碼用 MenuIcon.Of。顏色跟著項目的文字（刪除是紅字）。</summary>
public sealed class MenuIconExtension(string glyph) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider services) => MenuIcon.Of(glyph);
}

static class MenuIcon
{
    /// <summary>終端機（SSH）。內建字型的這個圖示寫著 C:\，是 Windows 的命令提示字元，所以改畫：選單項目用 TerminalIcon，代表 SSH 連線的用 SshIcon。</summary>
    const string Terminal = "\uE756";

    /// <param name="brush">類型的顏色；省略 = 選單項目，跟著文字的顏色、淡一點。</param>
    public static FrameworkElement Of(string glyph, double size = 14, Brush? brush = null)
    {
        if (glyph == Terminal && brush != null) return new SshIcon { Width = size, Height = size, Tag = glyph };
        FrameworkElement icon = glyph == Terminal
            ? new TerminalIcon { Width = size, Height = size, StrokeThickness = size / 16 }
            : new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = size };
        icon.Tag = glyph; // 圓鈕選單照抄齒輪選單時用
        if (brush != null) TextElement.SetForeground(icon, brush);
        else icon.Opacity = 0.8;
        return icon;
    }
}

/// <summary>「&gt;_」終端機圖示，線條粗細與大小比照 Segoe Fluent Icons。顏色跟著文字。</summary>
public sealed class TerminalIcon : Shape
{
    static readonly Geometry Lines = Geometry.Parse("M4,1.5 H12 A2.5,2.5 0 0 1 14.5,4 V12 A2.5,2.5 0 0 1 12,14.5 H4 A2.5,2.5 0 0 1 1.5,12 V4 A2.5,2.5 0 0 1 4,1.5 Z M1.5,4.5 H14.5 M4.5,7 L7,9.25 L4.5,11.5 M8.5,11.5 H11.5");

    public TerminalIcon()
    {
        StrokeStartLineCap = StrokeEndLineCap = PenLineCap.Round;
        StrokeLineJoin = PenLineJoin.Round;
        SetBinding(StrokeProperty, new Binding { Path = new PropertyPath(TextElement.ForegroundProperty), RelativeSource = RelativeSource.Self });
    }

    protected override Geometry DefiningGeometry
    {
        get
        {
            var g = Lines.Clone();
            g.Transform = new ScaleTransform(Width / 16, Width / 16);
            return g;
        }
    }
}

/// <summary>SSH 連線的類型圖示：黑底終端機與「&gt;_」。深淺外觀都用同一組顏色，外緣加一圈淡線，深色背景上才看得出形狀。</summary>
public sealed class SshIcon : FrameworkElement
{
    static readonly Geometry Prompt = Geometry.Parse("M4,4.75 L7.5,8 L4,11.25 M8.75,11.5 H12.25");
    static readonly Brush Back = Frozen(new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2C)));
    static readonly Pen Edge = Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF))), 1));
    static readonly Pen Line = Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromRgb(0x9F, 0xE1, 0xCB))), 1.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round });

    static T Frozen<T>(T value) where T : Freezable { value.Freeze(); return value; }

    protected override void OnRender(DrawingContext dc)
    {
        double size = ActualWidth;
        if (size <= 1) return;
        dc.DrawRoundedRectangle(Back, Edge, new Rect(0.5, 0.5, size - 1, size - 1), size * 0.22, size * 0.22);
        dc.PushTransform(new ScaleTransform(size / 16, size / 16));
        dc.DrawGeometry(null, Line, Prompt);
        dc.Pop();
    }
}
