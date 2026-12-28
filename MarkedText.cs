using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace OmniHost;

/// <summary>一行文字和要標出來的幾段（起點、長度）。Fore 是 null 代表文字顏色不變。</summary>
public sealed class Marked(string text, IReadOnlyList<(int Start, int Length)> marks, Brush? back = null, Brush? fore = null) // 不用 record：清單裡內容相同的行不能當成同一行
{
    public string Text { get; } = text;
    public IReadOnlyList<(int Start, int Length)> Marks { get; } = marks;
    public Brush? Back { get; } = back;
    public Brush? Fore { get; } = fore;
}

/// <summary>TextBlock 顯示 Marked：清單一行一個 TextBlock，只畫看得到的，很長的檔案也不會慢。</summary>
public static class MarkedText
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.RegisterAttached("Value", typeof(Marked), typeof(MarkedText), new PropertyMetadata(null, Changed));
    public static Marked? GetValue(DependencyObject d) => (Marked?)d.GetValue(ValueProperty);
    public static void SetValue(DependencyObject d, Marked? value) => d.SetValue(ValueProperty, value);

    static void Changed(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var inlines = ((TextBlock)d).Inlines;
        inlines.Clear();
        if (e.NewValue is not Marked m) return;
        int at = 0;
        foreach (var (start, length) in m.Marks)
        {
            if (start > at) inlines.Add(new Run(m.Text[at..start]));
            var run = new Run(m.Text.Substring(start, length)) { Background = m.Back };
            if (m.Fore != null) run.Foreground = m.Fore;
            inlines.Add(run);
            at = start + length;
        }
        if (at < m.Text.Length) inlines.Add(new Run(m.Text[at..]));
    }

    internal static Brush Solid(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
