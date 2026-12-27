using System.IO;
using System.Windows;

namespace OmniHost;

/// <summary>
/// 程式因為沒處理到的錯誤而結束時，把錯誤寫到 crash.txt；下次啟動時說明，看過就改名為 crash-last.txt（只留最近一次）。
/// 只存在這台電腦，不會自動傳送。寫壞記憶體之類的當機，.NET 會直接結束，這裡攔不到。
/// </summary>
static class CrashLog
{
    static readonly string New = AppPaths.File("crash.txt"), Last = AppPaths.File("crash-last.txt");

    public static void Install() => AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    {
        try { AppPaths.Write(New, $"OmniHost {AboutDialog.Version}\n{Environment.OSVersion}\n{DateTime.Now:yyyy-MM-dd HH:mm:ss}\n\n{e.ExceptionObject}\n".ReplaceLineEndings()); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
    };

    /// <summary>上次有當掉就說明一次，可以複製或打開記錄。</summary>
    public static void Report(Window owner)
    {
        if (!File.Exists(New)) return;
        string text;
        try
        {
            File.Move(New, Last, overwrite: true); // 先改名：下面的視窗開著時又當掉，下次還會再說明
            text = File.ReadAllText(Last);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        switch (ConfirmDialog.Ask(owner, L.T("上次意外結束"), L.T("OmniHost 上次因為錯誤而結束，已留下錯誤記錄。"), L.T("複製記錄"), L.T("打開記錄"), L.T("關閉"),
                                  mono: string.Join("\n", text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).Take(6)),
                                  after: L.T("記錄只存在這台電腦，不會自動傳送。裡面可能有主機名稱或檔案路徑，傳給別人前請先看過。")))
        {
            case MessageBoxResult.Yes:
                try { Clipboard.SetText(text); } catch (System.Runtime.InteropServices.ExternalException) { }
                break;
            case MessageBoxResult.No:
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Last) { UseShellExecute = true }); }
                catch (System.ComponentModel.Win32Exception) { }
                break;
        }
    }
}
