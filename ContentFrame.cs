using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace OmniHost;

/// <summary>分頁內容外面的圓角框，主視窗與獨立視窗共用：離視窗邊緣 6px，全螢幕時不留框。</summary>
public sealed class ContentFrame : Border
{
    const double Gap = 6, Radius = 10;
    /// <summary>
    /// RDP 與終端機的畫面是 Win32 子視窗，切不出圓角：畫面仍是方的，往內縮一點，四個角露出同色的底，
    /// 看起來就是圓角。VNC 一樣處理，遠端畫面的角落才不會被切掉。
    /// </summary>
    const double ScreenInset = 3;

    public ContentFrame()
    {
        SetResourceReference(BorderBrushProperty, "ControlStrokeColorSecondaryBrush");
        SizeChanged += (_, _) => ClipChild();
    }

    /// <summary>依分頁內容更新外框。這圈間距也讓滑鼠拉得到視窗的邊框（子視窗貼到邊緣時會擋住）。</summary>
    internal void Show(ISessionView? view, FrameworkElement? content, bool full)
    {
        Margin = new Thickness(full ? 0 : Gap);
        BorderThickness = new Thickness(full ? 0 : 1);
        CornerRadius = new CornerRadius(full ? 0 : Radius);
        bool screen = MainWindow.IsScreen(view);
        if (content != null) content.Margin = new Thickness(screen && !full ? ScreenInset : 0);
        if (!screen) SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        else Background = view is SshView ssh ? new SolidColorBrush(ssh.TerminalColor) : Brushes.Black;
        ClipChild();
    }

    void ClipChild()
    {
        double b = BorderThickness.Left, r = Math.Max(0, CornerRadius.TopLeft - b);
        if (Child is { } child)
            child.Clip = r == 0 ? null : new RectangleGeometry(new Rect(0, 0, Math.Max(0, ActualWidth - 2 * b), Math.Max(0, ActualHeight - 2 * b)), r, r);
    }
}
