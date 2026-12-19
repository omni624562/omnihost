namespace RemoteHub;

public enum SessionState { Connecting, Connected, Ended }

/// <summary>連線分頁（VNC、RDP）的共同介面，主視窗只透過這個介面管理分頁。</summary>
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
    /// <summary>結束畫面上顯示自動重連的倒數說明。</summary>
    void ShowRetry(string text) { }
}
