using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace OmniHost;

/// <summary>「關於 OmniHost」：版本、建置日期，以及開啟設定與記錄資料夾的連結。</summary>
public partial class AboutDialog : Window
{
    /// <summary>版本號（OmniHost.csproj 的 Version）；後面自動附加的 commit 代碼不顯示。</summary>
    public static string Version { get; } =
        typeof(AboutDialog).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "";

    /// <summary>建置日期（建置時寫進程式的，見 OmniHost.csproj）。</summary>
    public static string BuildDate { get; } =
        typeof(AboutDialog).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "BuildDate")?.Value ?? "";

    public AboutDialog()
    {
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
        // 檢查到新版本時視窗會變高：超出螢幕下緣就往上移
        SizeChanged += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            if (Top + ActualHeight > area.Bottom && Left + ActualWidth / 2 is var x && x > area.Left && x < area.Right) Top = Math.Max(area.Top, area.Bottom - ActualHeight);
        };
        VersionText.Text = L.F($"版本 {Version}（{BuildDate}）");
        ComponentsText.Text = L.T("使用的元件：") + string.Join(L.T("、"), "SSH.NET", "xterm.js", "WebView2");

        UpdateTitle.Text = L.T("更新");
        UpdateStatus.Text = Updater.LastCheck > DateTime.MinValue ? L.F($"上次檢查：{Updater.LastCheck.ToLocalTime():yyyy/MM/dd HH:mm}") : L.T("還沒檢查過");
        AutoHint.Text = Updater.CanSelfUpdate ? L.T("下載前會先詢問") : L.T("這是開發用的建置，不會自動檢查；按「檢查更新」可以手動查");
        AutoCheckBox.IsChecked = Updater.AutoCheck;
        IntervalBox.SelectedIndex = Math.Max(0, Array.IndexOf(Updater.Intervals, Updater.IntervalDays));
        IntervalBox.IsEnabled = Updater.AutoCheck;
        if (Updater.Ready is { } ready) ShowReady(ready);
        _ready = true;
    }

    readonly bool _ready;
    Updater.Release? _found; // 檢查到的新版本；有的話按鈕變成「更新」

    void AutoCheck_Click(object sender, RoutedEventArgs e)
    {
        Updater.AutoCheck = AutoCheckBox.IsChecked == true;
        IntervalBox.IsEnabled = Updater.AutoCheck;
        Updater.Save();
    }

    void Interval_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || IntervalBox.SelectedIndex < 0) return;
        Updater.IntervalDays = Updater.Intervals[IntervalBox.SelectedIndex];
        Updater.Save();
    }

    async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (Updater.Ready != null)
        {
            (Owner as MainWindow)?.OfferRestart(this);
            return;
        }
        if (_found is { } release)
        {
            // 按一次就做完：下載、核對、換掉執行檔、重新啟動（進度顯示在這裡；主視窗關閉時這個視窗跟著關）
            if (Owner is not MainWindow main) return;
            UpdateButton.IsEnabled = false;
            await main.UpdateAsync(release, ask: false, owner: this, report: text => UpdateStatus.Text = text);
            UpdateButton.IsEnabled = true;
            if (Updater.Ready is { } ready) ShowReady(ready); // 選了「稍後」：留著「立即重新啟動」
            return;
        }
        UpdateButton.IsEnabled = false;
        UpdateStatus.Text = L.T("檢查中…");
        try { ShowResult(await Updater.CheckAsync()); }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or InvalidDataException)
        {
            UpdateStatus.Text = L.F($"檢查不到：{Updater.Describe(ex)}");
        }
        UpdateButton.IsEnabled = true;
    }

    /// <summary>新版已經換上，等重新啟動。</summary>
    void ShowReady(Version ready)
    {
        UpdateTitle.Text = L.F($"OmniHost {ready.ToString(3)} 已下載，重新啟動即可更新");
        UpdateStatus.Text = L.F($"目前執行的是 {Version}");
        UpdateButton.Content = L.T("立即重新啟動");
        UpdateButton.Style = (Style)FindResource("AccentButtonStyle");
    }

    /// <summary>顯示檢查結果：有新版就把按鈕換成「下載並更新」。</summary>
    internal void ShowResult(Updater.Release latest)
    {
        if (Updater.IsNewer(latest))
        {
            _found = latest;
            UpdateTitle.Text = L.F($"有新版本 {latest.Version.ToString(3)}");
            int live = (Owner as MainWindow)?.LiveConnections ?? 0;
            UpdateStatus.Text = L.F($"約 {latest.Size / 1048576.0:0} MB，下載時可以繼續使用");
            LiveText.Text = L.F($"重新啟動時會中斷 {live} 個連線，之後自動重開分頁");
            LiveWarning.Visibility = live > 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateButton.Content = L.T("下載並更新");
            NotesPanel.Children.Clear();
            foreach (var (title, body) in Updater.NoteItems(latest.Notes))
            {
                if (title.Length > 0) NotesPanel.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 13, TextWrapping = TextWrapping.Wrap });
                if (body.Length == 0) continue;
                var text = new TextBlock { Text = body, FontSize = 12, LineHeight = 19, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, title.Length > 0 ? 1 : 0, 0, 9) };
                if (title.Length > 0) text.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
                NotesPanel.Children.Add(text);
            }
            NotesBox.Visibility = NotesPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateButton.Style = (Style)FindResource("AccentButtonStyle");
        }
        else
        {
            UpdateTitle.Text = L.T("已經是最新版本");
            UpdateStatus.Text = L.F($"上次檢查：{DateTime.Now:yyyy/MM/dd HH:mm}");
        }
    }

    void OpenSettings_Click(object sender, RoutedEventArgs e) => OpenFolder(AppPaths.DataDir);
    void OpenLogs_Click(object sender, RoutedEventArgs e) => OpenFolder(SshView.LogFolder);

    /// <summary>用檔案總管開啟資料夾；還沒有就先建立（記錄資料夾要記錄過才會有）。</summary>
    internal static void OpenFolder(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }
}
