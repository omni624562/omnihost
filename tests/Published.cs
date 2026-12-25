using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

/// <summary>
/// 檢查 publish.ps1 產生的單一執行檔：真的啟動它（用隔離的設定資料夾），讓它連到本機的測試 SSH 伺服器。
/// 終端機頁面（Assets\terminal）要從執行檔裡解開才載入得了，連得上就代表帶到別台電腦也能用。
/// </summary>
static class Published
{
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Rect r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int max);
    delegate bool EnumProc(IntPtr h, IntPtr l);
    struct Rect { public int L, T, R, B; }

    static List<(IntPtr Handle, string Class, int Area)> Windows(int pid)
    {
        var list = new List<(IntPtr, string, int)>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out uint owner);
            if (owner != pid || !IsWindowVisible(h)) return true;
            var name = new StringBuilder(128);
            GetClassName(h, name, 128);
            GetWindowRect(h, out var r);
            list.Add((h, name.ToString(), (r.R - r.L) * (r.B - r.T)));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static void Run(string exe)
    {
        T.Section("發行的執行檔");
        if (!File.Exists(exe)) { T.Ok(false, "找不到執行檔：" + exe); return; }
        var info = FileVersionInfo.GetVersionInfo(exe);
        string csproj = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Path.Combine(T.Repo, "OmniHost.csproj")), "<Version>(.*?)</Version>").Groups[1].Value;
        T.Eq((info.ProductVersion ?? "").Split('+')[0], csproj, "執行檔的版本號和 OmniHost.csproj 相同");
        T.Ok(Directory.GetFiles(Path.GetDirectoryName(exe)!).Length == 1, "資料夾裡只有一個檔案");
        T.Log($"  大小 {new FileInfo(exe).Length / 1048576.0:0} MB");

        // 測試用的金鑰（測試伺服器任何金鑰都接受），這樣啟動後不會停在輸入密碼
        string key = Path.Combine(T.Out, "testkey");
        using (var keygen = T.Track(Process.Start(new ProcessStartInfo("ssh-keygen") { ArgumentList = { "-q", "-t", "ed25519", "-N", "", "-f", key }, UseShellExecute = false, CreateNoWindow = true })!))
            keygen.WaitForExit(20000);
        if (!File.Exists(key)) { T.Ok(false, "無法用 ssh-keygen 產生測試金鑰"); return; }

        MiniSsh.Exec = _ => "0.18 0.20 0.22 1/123 4567\n1040000.55 900000.00\nMemTotal: 3884000 kB\nMemAvailable: 2625000 kB\ncpu  1000 0 0 5000 0 0 0 0 0 0\n/dev/root 30000000 24300000 5700000 81% /\n";
        T.Start(MiniSsh.Start(T.Log), key, hostStatus: true);

        // 環境變數 OMNIHOST_DATA 會傳給它，用的是這次測試的設定資料夾。
        // 執行檔第一次執行會把內容解開（約 160 MB）：改解到這次測試的資料夾，做完就刪，不留在 %TEMP%\.net；每次也都等於第一次執行
        string extract = Path.Combine(Path.GetDirectoryName(T.Out)!, "extract");
        var start = new ProcessStartInfo(exe) { ArgumentList = { "--connect", T.SshServerId }, UseShellExecute = false };
        start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = extract;
        using var app = T.Track(Process.Start(start)!);
        try
        {
            bool trusted = false;
            for (int i = 0; i < 600 && !app.HasExited && Volatile.Read(ref MiniSsh.ShellCount) == 0; i++) // 要先解開內容，最多等 60 秒（全部加起來要在 120 秒的逾時以內）
            {
                Thread.Sleep(100);
                // 第一次連線：信任主機金鑰。確認視窗是程式自己的視窗（ConfirmDialog），從外面用 UI 自動化按它的確定鈕，不動滑鼠鍵盤
                foreach (var window in Windows(app.Id).Where(x => x.Class.StartsWith("HwndWrapper")))
                {
                    try
                    {
                        var yes = System.Windows.Automation.AutomationElement.FromHandle(window.Handle).FindFirst(System.Windows.Automation.TreeScope.Descendants,
                            new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.AutomationIdProperty, "YesButton"));
                        if (yes == null) continue;
                        ((System.Windows.Automation.InvokePattern)yes.GetCurrentPattern(System.Windows.Automation.InvokePattern.Pattern)).Invoke();
                        trusted = true;
                        Thread.Sleep(500);
                    }
                    catch (Exception e) when (e is System.Windows.Automation.ElementNotAvailableException or InvalidOperationException or COMException) { } // 視窗剛好關掉了，下一圈再看
                }
            }
            T.Ok(!app.HasExited, "程式啟動後持續執行");
            T.Ok(trusted, "第一次連線有詢問是否信任主機金鑰");
            T.Ok(Volatile.Read(ref MiniSsh.ShellCount) > 0, "開了 SSH 終端機（終端機頁面載入成功）");
            for (int i = 0; i < 100 && Volatile.Read(ref MiniSsh.ExecCount) < 2; i++) Thread.Sleep(100);
            T.Ok(Volatile.Read(ref MiniSsh.ExecCount) >= 2, "有查詢主機狀態");
            Thread.Sleep(1500);
            var main = Windows(app.Id).Where(x => x.Class.StartsWith("HwndWrapper")).OrderByDescending(x => x.Area).FirstOrDefault();
            if (main.Handle != IntPtr.Zero) T.Shot(main.Handle, "published");
        }
        finally
        {
            if (!app.HasExited)
            {
                app.CloseMainWindow();
                if (!app.WaitForExit(8000)) app.Kill(true); // 這個程式是測試自己啟動的
            }
            // publish.ps1 只留繁體中文的系統資源（英文是內建的）
            var languages = Directory.Exists(extract)
                ? Directory.GetDirectories(extract, "*", SearchOption.AllDirectories).Where(d => File.Exists(Path.Combine(d, "PresentationFramework.resources.dll"))).Select(Path.GetFileName).Order().ToList()
                : [];
            T.Eq(string.Join(",", languages), "zh-Hant", "內含的系統語言資源只有繁體中文");
            for (int i = 0; i < 10 && Directory.Exists(extract); i++)
            {
                try { Directory.Delete(extract, true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(500); } // 剛結束時檔案可能還被占用
            }
            T.Ok(!Directory.Exists(extract), "解開的內容已刪除");
        }
    }
}
