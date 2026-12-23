using System.Windows;
using System.Windows.Controls;

namespace OmniHost;

/// <summary>
/// 分頁列：由左到右排列。總寬度放不下時從最寬的分頁開始縮，縮到剛好放得下，
/// 標題列右側的按鈕（含關閉視窗）才不會被擠出視窗。
/// </summary>
public sealed class TabPanel : Panel
{
    protected override Size MeasureOverride(Size available)
    {
        var children = InternalChildren.Cast<UIElement>().ToList();
        foreach (var c in children) c.Measure(new Size(double.PositiveInfinity, available.Height));
        double left = available.Width;
        if (children.Sum(c => c.DesiredSize.Width) > left)
        {
            // 由窄到寬分配：比平均窄的維持原寬，剩下的平分
            int n = children.Count;
            foreach (var c in children.OrderBy(c => c.DesiredSize.Width).ToList())
            {
                double share = left / n--;
                if (c.DesiredSize.Width > share) c.Measure(new Size(share, available.Height));
                left -= c.DesiredSize.Width;
            }
        }
        return new Size(children.Sum(c => c.DesiredSize.Width), children.Select(c => c.DesiredSize.Height).DefaultIfEmpty().Max());
    }

    protected override Size ArrangeOverride(Size final)
    {
        double x = 0;
        foreach (UIElement c in InternalChildren)
        {
            c.Arrange(new Rect(x, 0, c.DesiredSize.Width, final.Height));
            x += c.DesiredSize.Width;
        }
        return final;
    }
}
