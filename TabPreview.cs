using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OmniHost;

/// <summary>
/// 分頁縮圖預覽：滑鼠停在分頁上，下方顯示遠端畫面縮圖、名稱和連線資訊。
/// VNC 的畫面在背景也持續更新，直接顯示；RDP、SSH 的畫面是 Win32 子視窗，隱藏後拍不到，
/// 所以離開分頁前先拍一張小圖（只放在記憶體，關閉分頁就消失）。
/// </summary>
public partial class MainWindow
{
    const double PreviewWidth = 280, PreviewHeight = 175;

    [StructLayout(LayoutKind.Sequential)] struct WindowRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out WindowRect rect);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    /// <summary>分頁的提示：每次打開時才填內容，名稱與連線狀態一定是最新的。</summary>
    void EnableTabPreview(Tab tab)
    {
        var image = new Image { MaxWidth = PreviewWidth, MaxHeight = PreviewHeight, Margin = new Thickness(0, 4, 0, 8), HorizontalAlignment = HorizontalAlignment.Left };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        var name = new TextBlock { FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var detail = new TextBlock { TextWrapping = TextWrapping.Wrap };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        var tip = new ToolTip
        {
            Content = new StackPanel { MaxWidth = PreviewWidth, Children = { image, name, detail } },
            PlacementTarget = tab.Header, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        tab.Select.ToolTip = tip;
        ToolTipService.SetInitialShowDelay(tab.Select, 500);
        tab.Select.ToolTipOpening += (_, _) =>
        {
            name.Text = tab.Title.Text;
            detail.Text = tab.View?.State switch
            {
                SessionState.Connecting => L.T("連線中…"),
                SessionState.Ended => L.T("連線已結束"),
                _ => tab.View is { Detail.Length: > 0 } v ? v.Detail : tab.View?.ShortDetail ?? "",
            };
            if (tab.AlertText.Length > 0) detail.Text = tab.AlertText;
            detail.Visibility = detail.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            // 目前的分頁畫面就在下面，不用縮圖；鎖定中不能露出遠端畫面
            image.Source = tab == _active || _locked || tab.View?.State != SessionState.Connected ? null
                : tab.View is VncView vnc ? vnc.LiveImage : tab.Preview;
            image.Visibility = image.Source != null ? Visibility.Visible : Visibility.Collapsed;
        };
        tip.Closed += (_, _) => image.Source = null; // 沒在看就不用跟著 VNC 重畫
    }

    /// <summary>離開 RDP、SSH 分頁前拍下畫面。拍的是本視窗自己的內容，蓋在上面的選單或其他程式不會拍進去。</summary>
    void SavePreview(Tab? tab)
    {
        if (tab?.View is not (RdpView or SshView) || tab.View.State != SessionState.Connected || !_tabs.Contains(tab) ||
            !tab.Content.IsVisible || WindowState == WindowState.Minimized) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!GetWindowRect(hwnd, out var r) || PresentationSource.FromVisual(tab.Content)?.CompositionTarget is not { } target) return;
        var origin = tab.Content.PointToScreen(new Point(0, 0));
        double dpi = target.TransformToDevice.M11;
        double w = tab.Content.ActualWidth * dpi, h = tab.Content.ActualHeight * dpi;
        if (w < 1 || h < 1) return;
        double scale = Math.Min(1, Math.Min(PreviewWidth * dpi / w, PreviewHeight * dpi / h));
        try
        {
            using var full = new System.Drawing.Bitmap(r.Right - r.Left, r.Bottom - r.Top, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using (var g = System.Drawing.Graphics.FromImage(full))
            {
                var hdc = g.GetHdc();
                bool ok = PrintWindow(hwnd, hdc, 2 /* PW_RENDERFULLCONTENT：子視窗的 GPU 畫面也要 */);
                g.ReleaseHdc(hdc);
                if (!ok) return;
            }
            using var small = new System.Drawing.Bitmap(Math.Max(1, (int)(w * scale)), Math.Max(1, (int)(h * scale)), full.PixelFormat);
            using (var g = System.Drawing.Graphics.FromImage(small))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                g.DrawImage(full, new System.Drawing.RectangleF(0, 0, small.Width, small.Height),
                    new System.Drawing.RectangleF((float)(origin.X - r.Left), (float)(origin.Y - r.Top), (float)w, (float)h), System.Drawing.GraphicsUnit.Pixel);
            }
            var data = small.LockBits(new System.Drawing.Rectangle(0, 0, small.Width, small.Height), System.Drawing.Imaging.ImageLockMode.ReadOnly, small.PixelFormat);
            try { tab.Preview = BitmapSource.Create(data.Width, data.Height, 96 * dpi, 96 * dpi, PixelFormats.Bgr32, null, data.Scan0, data.Stride * data.Height, data.Stride); }
            finally { small.UnlockBits(data); }
            tab.Preview.Freeze();
        }
        catch (Exception e) when (e is ExternalException or ArgumentException) { } // 拍不到就沒有縮圖，不影響切換分頁
    }
}
