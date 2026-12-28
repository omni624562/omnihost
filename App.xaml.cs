using System.Configuration;
using System.Data;
using System.Windows;

namespace OmniHost;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        CrashLog.Install();
        base.OnStartup(e);
        MenuMotion.TurnOff();
        Appearance.Start();
        // 工作列跳躍清單會用「--connect 伺服器Id」啟動；程式已開著就交給它連線，不另開視窗
        Guid? connect = e.Args is ["--connect", var arg] && Guid.TryParse(arg, out var id) ? id : null;
        if (connect is { } c && JumpListSupport.SendToRunning(c))
        {
            Shutdown();
            return;
        }
        var window = new MainWindow();
        if (e.Args is [Updater.AfterUpdate]) window.ReopenTabsOnce();
        window.Show();
        if (connect is { } c2) window.ConnectById(c2);
    }
}
