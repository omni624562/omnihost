using System.Windows.Media;

namespace OmniHost;

/// <summary>快速連線面板的一列：標題、下面的小字、右邊的說明（類型或會做什麼）、顏色標籤，以及選了以後要做的事。</summary>
public sealed record QuickItem(string Title, string Sub, string Tag, Brush? ColorBrush, Action Run);
