using System.Windows.Media;

namespace OmniHost;

/// <summary>快速連線面板的一列：標題、下面的小字、右邊的說明（類型或會做什麼）、顏色標籤，以及選了以後要做的事。</summary>
/// <param name="MakeIcon">類型圖示；每次都做新的，同一個元素不能同時放在兩個地方。</param>
public sealed record QuickItem(string Title, string Sub, string Tag, Brush? ColorBrush, Func<System.Windows.FrameworkElement> MakeIcon, Action Run)
{
    public System.Windows.FrameworkElement Icon => MakeIcon();
}
