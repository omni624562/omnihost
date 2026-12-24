using System.IO;
using System.IO.Pipes;
using System.Windows;
using System.Windows.Shell;

namespace OmniHost;

/// <summary>
/// 工作列跳躍清單：在工作列的程式圖示按右鍵，列出最近連過的伺服器，點一下就連線。
/// 點了會用「--connect 伺服器Id」啟動程式；程式已開著時用具名管道交給它連線，不另開視窗。
/// 管道名稱含設定資料夾的雜湊，測試用的資料夾不會連到使用者正在用的程式。
/// </summary>
static class JumpListSupport
{
    static readonly string PipeName = "OmniHost-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(AppPaths.DataDir.ToLowerInvariant())))[..12];

    /// <summary>把要連線的伺服器交給已開著的程式；沒有開著的程式就回傳 false。</summary>
    public static bool SendToRunning(Guid id)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(500);
            using var writer = new StreamWriter(pipe);
            writer.Write(id.ToString());
            return true;
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>接收其他程式（跳躍清單啟動的）交過來的伺服器 Id；onConnect 在背景執行緒呼叫。</summary>
    public static void Listen(Action<Guid> onConnect)
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    await using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync();
                    using var reader = new StreamReader(pipe);
                    if (Guid.TryParse(await reader.ReadToEndAsync(), out var id)) onConnect(id);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(1000); }
            }
        });
    }

    /// <summary>依最近連線時間更新跳躍清單（最多 8 台）。</summary>
    public static void Update(IEnumerable<ServerProfile> servers)
    {
        string? exe = Environment.ProcessPath;
        if (exe == null || Application.Current == null || AppPaths.IsOverridden) return; // 測試不動工作列的跳躍清單
        var list = new JumpList { ShowRecentCategory = false, ShowFrequentCategory = false };
        foreach (var s in servers.Where(s => s.LastConnected != null).OrderByDescending(s => s.LastConnected).Take(8))
            list.JumpItems.Add(new JumpTask
            {
                Title = s.DisplayName,
                Description = s.Address,
                Arguments = "--connect " + s.Id,
                ApplicationPath = exe,
                IconResourcePath = exe,
                CustomCategory = L.T("最近連線"),
            });
        JumpList.SetJumpList(Application.Current, list);
        list.Apply();
    }
}
