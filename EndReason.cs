using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace OmniHost;

/// <summary>SSH 終端機結束時，從看得到的線索推測原因，寫在結束畫面與連線記錄。看不出來就不寫，不亂猜。</summary>
static partial class EndReason
{
    static long _resumedAt = long.MinValue / 2;

    /// <summary>開始留意這台電腦有沒有睡眠過（程式啟動時呼叫一次）。</summary>
    public static void Watch() => SystemEvents.PowerModeChanged += (_, e) => { if (e.Mode == PowerModes.Resume) _resumedAt = Environment.TickCount64; };

    /// <summary>這台電腦三分鐘內剛從睡眠恢復。</summary>
    static bool JustResumed => Environment.TickCount64 - _resumedAt < 180_000;

    /// <param name="tail">終端機最後的輸出。</param>
    /// <param name="idle">多久沒有輸入。</param>
    /// <param name="broken">連線意外中斷（不是 shell 正常結束）。</param>
    public static string Explain(string tail, TimeSpan idle, bool broken) =>
        Explain(tail, idle, broken, JustResumed, NetworkInterface.GetIsNetworkAvailable());

    internal static string Explain(string tail, TimeSpan idle, bool broken, bool resumed, bool network)
    {
        string minutes = ((int)idle.TotalMinutes).ToString();
        if (AutoLogout().IsMatch(tail)) return L.T("主機設定了閒置自動登出（TMOUT），太久沒有輸入就會結束。");
        if (Shutdown().IsMatch(tail)) return L.T("主機正在關機或重新開機。");
        if (broken && !network) return L.T("這台電腦目前沒有網路連線。");
        if (broken && resumed) return L.T("這台電腦剛從睡眠恢復，睡眠時連線會中斷。");
        if (idle.TotalMinutes >= 3)
            return L.F($"結束前已經 {minutes} 分鐘沒有輸入。如果每次都差不多這個時間，通常是主機、VPN 或防火牆設定了閒置中斷。");
        return "";
    }

    [GeneratedRegex(@"timed out waiting for input: auto-logout|\bauto-logout\b\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex AutoLogout();
    [GeneratedRegex(@"system (?:will|is going to|is going down).{0,40}(?:reboot|power|halt|shut|down)|going down for (?:reboot|poweroff|power-off|halt|system halt)", RegexOptions.IgnoreCase)]
    private static partial Regex Shutdown();
}
