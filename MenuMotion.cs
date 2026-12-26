using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace OmniHost;

/// <summary>
/// 選單直接出現，不要動畫。系統的 Fluent 樣式會讓選單與子選單每次都從上方 90 像素滑下來，看起來像卡住；
/// 樣式沒有開關可以關，所以在選單打開、還沒畫出來之前把那段動畫拿掉。
/// </summary>
static class MenuMotion
{
    public static void TurnOff()
    {
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler((s, _) =>
            Stop(((ContextMenu)s).Template?.FindName("Border", (ContextMenu)s))));
        EventManager.RegisterClassHandler(typeof(MenuItem), MenuItem.SubmenuOpenedEvent, new RoutedEventHandler((s, e) =>
        {
            if (e.OriginalSource == s) Stop(((MenuItem)s).Template?.FindName("SubmenuBorder", (MenuItem)s));
        }));
    }

    /// <summary>
    /// 第一次打開時，樣式在「打開」事件之後才啟動動畫；之後每次則在事件之前。所以當下清一次，事件結束、下一次畫面更新之前再清一次。
    /// 樣式觸發的動畫不能直接取消，換成新的位移（0）就不受它影響；型別要一樣，下次打開時樣式才找得到。
    /// </summary>
    static void Stop(object? found)
    {
        if (found is not Border border) return;
        void Reset() => border.RenderTransform = new TranslateTransform();
        Reset();
        border.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Send, Reset);
    }
}
