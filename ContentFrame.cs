using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace OmniHost;

/// <summary>
/// 分頁內容，主視窗與獨立視窗共用。遠端畫面離視窗邊緣 6px，露出來的一圈是視窗的底色，和目前的分頁、工具列連成一區；
/// 首頁與檔案本來就是視窗的底色，不必留。全螢幕時也不留。
/// </summary>
public sealed class ContentFrame : Border
{
    const double Gap = 6, Radius = 8;
    /// <summary>終端機是 Win32 子視窗，切不出圓角：往內縮一點，四個角露出同色的底，看起來就是圓角。</summary>
    const double TerminalInset = 3;

    public ContentFrame()
    {
        SetResourceReference(BorderBrushProperty, "ControlStrokeColorSecondaryBrush");
        SizeChanged += (_, _) => ClipChild();
    }

    /// <summary>依分頁內容更新外框。這圈間距也讓滑鼠拉得到視窗的邊框（子視窗貼到邊緣時會擋住）。</summary>
    internal void Show(ISessionView? view, FrameworkElement? content, bool full)
    {
        bool framed = MainWindow.IsScreen(view) && !full;
        Margin = new Thickness(framed ? Gap : 0);
        BorderThickness = new Thickness(framed ? 1 : 0);
        // RDP 也是子視窗，但畫面沒有固定的底色可以補角，維持方角
        CornerRadius = new CornerRadius(framed && view is not RdpView ? Radius : 0);
        if (content != null) content.Margin = new Thickness(framed && view is SshView ? TerminalInset : 0);
        if (view is SshView ssh) Background = new SolidColorBrush(ssh.TerminalColor);
        else SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        ClipChild();
    }

    void ClipChild()
    {
        double b = BorderThickness.Left, r = Math.Max(0, CornerRadius.TopLeft - b);
        if (Child is { } child)
            child.Clip = r == 0 ? null : new RectangleGeometry(new Rect(0, 0, Math.Max(0, ActualWidth - 2 * b), Math.Max(0, ActualHeight - 2 * b)), r, r);
    }
}
