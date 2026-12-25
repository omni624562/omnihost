using System.Windows;
using System.Windows.Controls;

namespace OmniHost;

/// <summary>
/// 分頁列：由左到右排列。總寬度放不下時從最寬的分頁開始縮，縮到剛好放得下，
/// 標題列右側的按鈕（含關閉視窗）才不會被擠出視窗。
/// </summary>
public sealed class TabPanel : Panel
{
    /// <summary>分頁最窄縮到這個寬度（還看得出名稱的前幾個字）；再放不下就只顯示一部分，其餘的從「所有分頁」清單選。</summary>
    public const double MinTab = 132;

    /// <summary>一定要看得到的分頁（目前的分頁）。</summary>
    public UIElement? Keep { get; set; }
    /// <summary>有分頁放不下而沒顯示。</summary>
    public bool Overflow { get; private set; }
    /// <summary>Overflow 變了（排版完才通知，可以在裡面改畫面）。</summary>
    public event Action? OverflowChanged;

    readonly HashSet<UIElement> _hidden = [];
    int _first; // 放不下時，從第幾個分頁（不算第一個固定的首頁）開始顯示

    protected override Size MeasureOverride(Size available)
    {
        var children = InternalChildren.Cast<UIElement>().ToList();
        foreach (var c in children) c.Measure(new Size(double.PositiveInfinity, available.Height));
        double left = available.Width;
        _hidden.Clear();
        // 第一個（首頁）固定顯示；其餘的全部縮到最窄還是放不下時，只顯示包含 Keep 的連續一段，平分寬度
        var rest = children.Skip(1).ToList();
        double home = children.Count > 0 ? children[0].DesiredSize.Width : 0;
        bool overflow = !double.IsInfinity(left) && rest.Count > 1 && home + rest.Sum(c => Math.Min(c.DesiredSize.Width, MinTab)) > left;
        if (overflow)
        {
            int fit = Math.Max(1, (int)((left - home) / MinTab));
            int keep = Keep == null ? -1 : rest.IndexOf(Keep);
            if (keep >= 0 && keep < _first) _first = keep;
            else if (keep >= _first + fit) _first = keep - fit + 1;
            _first = Math.Clamp(_first, 0, rest.Count - fit);
            double width = Math.Max(0, (left - home) / fit);
            for (int i = 0; i < rest.Count; i++)
            {
                if (i >= _first && i < _first + fit) rest[i].Measure(new Size(width, available.Height));
                else _hidden.Add(rest[i]);
            }
        }
        else if (children.Sum(c => c.DesiredSize.Width) > left)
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
        if (overflow != Overflow)
        {
            Overflow = overflow;
            Dispatcher.BeginInvoke(() => OverflowChanged?.Invoke());
        }
        return new Size(children.Where(c => !_hidden.Contains(c)).Sum(c => c.DesiredSize.Width), children.Select(c => c.DesiredSize.Height).DefaultIfEmpty().Max());
    }

    protected override Size ArrangeOverride(Size final)
    {
        double x = 0;
        foreach (UIElement c in InternalChildren)
        {
            // 沒顯示的分頁排到看不到的地方（面板會裁掉），也不接鍵盤焦點
            bool hidden = _hidden.Contains(c);
            if (c.IsEnabled == hidden) c.IsEnabled = !hidden;
            if (hidden) { c.Arrange(new Rect(-100000, 0, c.DesiredSize.Width, final.Height)); continue; }
            c.Arrange(new Rect(x, 0, c.DesiredSize.Width, final.Height));
            x += c.DesiredSize.Width;
        }
        return final;
    }
}
