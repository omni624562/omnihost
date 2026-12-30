using System.Windows;

namespace OmniHost;

/// <summary>從 AI 面板或終端機打開的 AI 設定；內容和設定視窗的「AI 助理」是同一份（AiSettingsForm）。</summary>
public partial class AiSettingsDialog : Window
{
    /// <summary>開啟設定視窗；有儲存時通知開著的 AI 面板與標題列，並回傳 true。</summary>
    public static bool Open(Window? owner)
    {
        if (new AiSettingsDialog { Owner = owner }.ShowDialog() != true) return false;
        AiSettings.NotifyChanged();
        return true;
    }

    internal AiSettingsDialog()
    {
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
    }

    void Save_Click(object sender, RoutedEventArgs e) { if (Form.Save()) DialogResult = true; }
}
