using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;

namespace OmniHost;

/// <summary>一個磁碟最近 30 天的用量折線圖；滑鼠移過去顯示那一天的數字。</summary>
sealed class DiskChart : FrameworkElement
{
    const double Left = 44, Right = 48, Top = 8, Bottom = 22;
    readonly List<DiskHistory.Point> _points;
    readonly DateOnly _today;
    readonly double _low;
    int _hover = -1;

    public DiskChart(List<DiskHistory.Point> points, DateOnly today)
    {
        (_points, _today, Height, Focusable) = (points, today, 132, false);
        _low = Math.Min(80, Math.Floor(points.Min(p => p.Percent) / 20) * 20);
        MouseMove += (_, e) =>
        {
            double x = e.GetPosition(this).X;
            Hover(_points.IndexOf(_points.MinBy(p => Math.Abs(X(p.Day) - x))!));
        };
        MouseLeave += (_, _) => Hover(-1);
    }

    void Hover(int index)
    {
        if (_hover == index) return;
        _hover = index;
        InvalidateVisual();
    }

    double X(DateOnly day) => Left + (ActualWidth - Left - Right) * (day.DayNumber - _today.DayNumber + DiskHistory.Days - 1) / (DiskHistory.Days - 1);
    double Y(double percent) => Top + (ActualHeight - Top - Bottom) * (100 - Math.Clamp(percent, _low, 100)) / (100 - _low);

    protected override Size MeasureOverride(Size available) => new(double.IsInfinity(available.Width) ? 400 : available.Width, Height);

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < Left + Right + 40) return;
        Brush Find(string name) => (Brush)FindResource(name);
        var (soft, strong, line) = (Find("TextFillColorSecondaryBrush"), Find("TextFillColorPrimaryBrush"), Find("AccentFillColorDefaultBrush"));
        var face = new Typeface((FontFamily)GetValue(System.Windows.Documents.TextElement.FontFamilyProperty), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        double scale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        FormattedText Text(string text, Brush brush) => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, 12, brush, scale);
        dc.DrawRectangle(Brushes.Transparent, null, new(RenderSize)); // 空白的地方也收得到滑鼠
        var grid = new Pen(Find("DividerStrokeColorDefaultBrush"), 1);
        for (double v = _low; v <= 100; v += _low < 40 ? 50 - _low / 2 : 20)
        {
            dc.DrawLine(grid, new(Left, Y(v)), new(ActualWidth - Right, Y(v)));
            var label = Text(v.ToString("0", CultureInfo.InvariantCulture) + "%", soft);
            dc.DrawText(label, new(Left - 8 - label.Width, Y(v) - label.Height / 2));
        }
        foreach (int ago in new[] { DiskHistory.Days - 1, (DiskHistory.Days - 1) / 2, 0 })
        {
            var label = Text(ago == 0 ? L.T("今天") : DiskHistory.Date(_today.AddDays(-ago)), soft);
            dc.DrawText(label, new(X(_today.AddDays(-ago)) - (ago == 0 ? label.Width : ago == DiskHistory.Days - 1 ? 0 : label.Width / 2), ActualHeight - Bottom + 5));
        }
        var at = _points.Select(p => new Point(X(p.Day), Y(p.Percent))).ToList();
        var shape = new StreamGeometry();
        using (var g = shape.Open())
        {
            g.BeginFigure(at[0], false, false);
            g.PolyLineTo(at.Skip(1).ToList(), true, true);
        }
        dc.DrawGeometry(null, new Pen(line, 2) { LineJoin = PenLineJoin.Round }, shape);
        dc.DrawEllipse(line, null, at[^1], 3.5, 3.5);
        if (_hover < 0 || _hover == _points.Count - 1) dc.DrawText(Text(Value(_points[^1]), strong), new(at[^1].X + 8, at[^1].Y - 8));
        if (_hover < 0) return;
        dc.DrawEllipse(line, null, at[_hover], 4.5, 4.5);
        if (_hover == _points.Count - 1) return;
        var tip = Text(DiskHistory.Date(_points[_hover].Day) + "  " + Value(_points[_hover]), strong);
        double left = Math.Clamp(at[_hover].X - tip.Width / 2, 0, ActualWidth - tip.Width), top = at[_hover].Y - tip.Height - 10;
        if (top < 0) top = at[_hover].Y + 10;
        dc.DrawRoundedRectangle(Find("SolidBackgroundFillColorBaseBrush"), grid, new(left - 6, top - 2, tip.Width + 12, tip.Height + 4), 4, 4);
        dc.DrawText(tip, new(left, top));
    }

    static string Value(DiskHistory.Point p) => Math.Round(p.Percent, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "%";

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}
