using System.Windows;
using System.Windows.Input;

namespace OmniHost;

/// <summary>把檔案傳到多台主機的視窗（從檔案分頁打開）；對多台主機執行指令是放在分頁裡。</summary>
public sealed class MultiRunDialog : Window
{
    internal MultiRunView View { get; }

    public MultiRunDialog(IEnumerable<ServerProfile> servers, IReadOnlyList<TunnelProfile> tunnels, TunnelManager manager, string knownHosts, IReadOnlyList<string> files, string target)
    {
        Title = L.T("把檔案傳到多台主機");
        (Width, Height, MinWidth, MinHeight) = (1000, 640, 720, 400);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Content = View = new(servers, tunnels, manager, knownHosts, null, files, target);
        Closed += (_, _) => View.Stop();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape) Close();
    }
}
