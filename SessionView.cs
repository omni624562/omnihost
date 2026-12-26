namespace OmniHost;

public enum SessionState { Connecting, Connected, Ended }

/// <summary>連線分頁（VNC、RDP）的共同介面，主視窗只透過這個介面管理分頁。</summary>
/// <summary>帳號、密碼或金鑰不對而登入失敗（主視窗據此清掉記住的密碼並重新詢問）。</summary>
public sealed class LoginFailedException(string message) : System.IO.IOException(message);

public interface ISessionView
{
    ServerProfile Profile { get; }
    SessionState State { get; }
    /// <summary>完整連線細節，顯示在分頁提示。</summary>
    string Detail { get; }
    /// <summary>標題列右側的精簡細節。</summary>
    string ShortDetail { get; }

    event Action? Changed;
    /// <summary>登入成功（主視窗據此儲存密碼、記錄連線時間）。</summary>
    event Action? LoggedIn;
    event Action? CloseRequested;
    event Action? ReconnectRequested;

    /// <summary>使用者關閉分頁：中斷連線，不再顯示結束畫面。</summary>
    void Close();
    void FocusScreen();
    /// <summary>重新依分頁大小調整遠端解析度（設定改變時呼叫）。</summary>
    void ScheduleResize();

    /// <summary>連線因錯誤而結束（不是使用者或伺服器正常結束）；自動重連依此判斷。</summary>
    bool EndedWithError => false;
    /// <summary>連線失敗或中斷的原因（連線記錄用）；正常結束或還沒結束是 null。</summary>
    string? EndError { get; }
    /// <summary>結束畫面上顯示自動重連的倒數說明。</summary>
    void ShowRetry(string text) { }
    /// <summary>目前的遠端畫面（截圖用）；不支援或沒有畫面時回傳 null。</summary>
    System.Windows.Media.Imaging.BitmapSource? CaptureScreen() => null;
}

/// <summary>遠端畫面分頁結束畫面的狀態圖示：連線中、連線中斷（琥珀色警告）、連線已結束。</summary>
static class OverlayLook
{
    static readonly System.Windows.Media.Brush Warn = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEF, 0x9F, 0x27));
    static readonly System.Windows.Media.Brush Gray = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD0, 0xD0, 0xD0));
    /// <summary>常見的網路錯誤改用中文說明（系統給的是英文）；其他錯誤照原文。</summary>
    public static string Friendly(Exception ex) => ex switch
    {
        System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused }
            => L.T("對方拒絕連線：伺服器上的服務可能沒有執行，或 Port 不對。"),
        System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.TimedOut }
            => L.T("連線逾時：遠端電腦可能沒開機，或不在網路上。"),
        System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.NoData or System.Net.Sockets.SocketError.TryAgain }
            => L.T("找不到遠端電腦，請確認主機名稱是否正確。"),
        System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.HostUnreachable or System.Net.Sockets.SocketError.NetworkUnreachable }
            => L.T("連不到遠端電腦所在的網路。"),
        System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionReset or System.Net.Sockets.SocketError.ConnectionAborted }
            => L.T("與伺服器的連線中斷了。"),
        System.IO.EndOfStreamException => L.T("與伺服器的連線中斷了。"),
        System.IO.IOException { InnerException: System.Net.Sockets.SocketException se } => Friendly(se),
        _ => ex.Message,
    };


    public static void Apply(System.Windows.Controls.TextBlock icon, string title)
    {
        bool broken = title == L.T("連線中斷");
        icon.Text = broken ? "\uE7BA" : title == L.T("連線已結束") ? "\uE7E8" : "\uE895"; // 警告、電源、同步（連線中）
        icon.Foreground = broken ? Warn : Gray;
    }
}
