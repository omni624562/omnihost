using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;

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
        VersionText.Text = L.F($"版本 {Version}（{BuildDate}）");
        ComponentsText.Text = L.T("使用的元件：") + string.Join(L.T("、"), "SSH.NET", "xterm.js", "WebView2");
    }

    void OpenSettings_Click(object sender, RoutedEventArgs e) => OpenFolder(AppPaths.DataDir);
    void OpenLogs_Click(object sender, RoutedEventArgs e) => OpenFolder(SshView.LogFolder);

    /// <summary>用檔案總管開啟資料夾；還沒有就先建立（記錄資料夾要記錄過才會有）。</summary>
    static void OpenFolder(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }
}
