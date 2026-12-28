using System.IO;
using System.Windows;
using System.Windows.Media;

namespace OmniHost;

/// <summary>自動更新：檢查、詢問、換上新版後重新啟動。</summary>
public partial class MainWindow
{
    // ── 更新 ─────────────────────────────────────────────

    bool _updating; // 新版已經換上、使用者按了「立即重新啟動」：關閉時不再問連線，關完啟動新版

    /// <summary>啟動後過幾秒在背景檢查一次（有開自動檢查、到了間隔才查）；連不上就算了，下次再查。</summary>
    async Task AutoUpdateCheckAsync()
    {
        if (Updater.Ready != null || !Updater.Due(DateTime.UtcNow)) return;
        await Task.Delay(TimeSpan.FromSeconds(5));
        try
        {
            var latest = await Updater.CheckAsync();
            if (Updater.IsNewer(latest) && !_locked && IsVisible) await UpdateAsync(latest);
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException or InvalidDataException) { }
    }

    /// <summary>說明太長時只留前面幾行（詢問視窗放不下整篇）。</summary>
    static string Shorten(string notes, int maxLines = 12)
    {
        string[] lines = notes.Split('\n');
        return lines.Length <= maxLines ? notes : string.Join("\n", lines.Take(maxLines)) + "\n…";
    }

    /// <summary>剛更新到這一版：說明改了什麼（只在更新後第一次開啟時）。</summary>
    void ShowUpdatedNotes()
    {
        if (Updater.TakeUpdateNotes() is not { } notes) return;
        SetStatus(L.F($"已更新到 {AboutDialog.Version}"), DotOk);
        if (notes.Length == 0) return;
        MessageBox.Show(this, L.T("這一版改了這些：") + "\n\n" + Shorten(notes, 20), L.F($"已更新到 {AboutDialog.Version}"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    internal int LiveConnections => _tabs.Count(t => t.View?.State == SessionState.Connected);

    /// <summary>
    /// 有新版本：下載並核對，然後關閉程式、換掉執行檔、啟動新版，一次做完。
    /// ask：先問一次（啟動時自動檢查到的）；從「關於」視窗按「下載並更新」的不再問。report 收進度文字，owner 是訊息視窗要蓋在誰上面。
    /// </summary>
    internal async Task UpdateAsync(Updater.Release release, bool ask = true, Window? owner = null, Action<string>? report = null)
    {
        owner ??= this;
        void Say(string text, Brush dot) { SetStatus(text, dot); report?.Invoke(text); }
        if (Updater.Ready != null) { OfferRestart(owner, report); return; } // 已經換上新版，只差重新啟動
        string version = release.Version.ToString(3);
        if (!Updater.CanSelfUpdate)
        {
            if (ConfirmDialog.Ask(owner, L.T("更新 OmniHost"), L.F($"有新版本 {version}（目前是 {AboutDialog.Version}）。\n\n這是開發用的建置，不能自己更新。要開啟下載頁面嗎？"),
                                  L.T("開啟下載頁面"), defaultYes: true) == MessageBoxResult.Yes) Updater.OpenPage(release.PageUrl);
            return;
        }
        int live = LiveConnections;
        string notes = Updater.PlainNotes(release.Notes);
        string text = L.F($"有新版本 {version}（目前是 {AboutDialog.Version}）。") +
                      (notes.Length > 0 ? "\n\n" + L.T("這一版改了這些：") + "\n" + Shorten(notes) : "") +
                      "\n\n" + L.F($"要下載並更新嗎？大小約 {release.Size / 1048576.0:0} MB。更新時程式和連線照常執行，下載完再決定要不要重新啟動。");
        if (ask && ConfirmDialog.Ask(owner, L.T("更新 OmniHost"), text, L.T("下載並更新"), cancel: L.T("稍後"),
                                     after: L.T("下載的檔案會和 GitHub 公布的檢查碼核對，相符才會使用。"), defaultYes: live == 0) != MessageBoxResult.Yes) return;
        try
        {
            int shown = -1;
            var progress = new Progress<double>(p =>
            {
                int percent = (int)(p * 100);
                if (percent != shown) Say(L.F($"正在下載 OmniHost {version}… {shown = percent}%"), DotBusy);
            });
            Say(L.F($"正在下載 OmniHost {version}…"), DotBusy);
            await Updater.DownloadAsync(release, progress, CancellationToken.None);
            Updater.Swap(); // 下載、核對完就換上新檔：程式照常執行（連線不受影響），下次啟動就是新版
            Updater.Ready = release.Version;
            Updater.RememberUpdate(release); // 新版第一次開啟時說明改了什麼
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Say(L.T("更新沒有完成"), DotError);
            if (ConfirmDialog.Ask(owner, L.T("更新 OmniHost"), L.F($"更新沒有完成：{Updater.Describe(e)}\n\n要開啟下載頁面，自己下載新版嗎？"),
                                  L.T("開啟下載頁面"), defaultYes: true) == MessageBoxResult.Yes) Updater.OpenPage(release.PageUrl);
            return;
        }
        OfferRestart(owner, report);
    }

    /// <summary>新版已經換上：問要不要現在重新啟動。選「稍後」就繼續用，下次啟動自然是新版。</summary>
    internal void OfferRestart(Window? owner = null, Action<string>? report = null)
    {
        if (Updater.Ready is not { } ready) return;
        string version = ready.ToString(3), done = L.F($"OmniHost {version} 已下載，重新啟動即可更新");
        SetStatus(done, DotOk);
        report?.Invoke(done);
        int live = LiveConnections;
        if (ConfirmDialog.Ask(owner ?? this, L.T("更新 OmniHost"), L.F($"OmniHost {version} 已下載完成，重新啟動就會使用新版。") +
                              (live > 0 ? "\n\n" + L.F($"目前有 {live} 個連線開著，重新啟動時會中斷，之後會自動重開這些分頁。") : ""),
                              L.T("立即重新啟動"), cancel: L.T("稍後"), defaultYes: live == 0) != MessageBoxResult.Yes) return;
        _updating = _exiting = true;
        Close();
        _updating = false; // 還在這裡表示關閉被取消（例如還有檔案沒存回）；新版已經換上，下次啟動就會用到
    }
}
