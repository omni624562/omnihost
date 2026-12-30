using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace OmniHost;

/// <summary>一個開關設定；設定視窗的開關會跟著改變。</summary>
sealed class Option(bool on) : INotifyPropertyChanged
{
    public bool IsChecked
    {
        get => on;
        set { on = value; PropertyChanged?.Invoke(this, new(nameof(IsChecked))); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>設定視窗與各項開關。</summary>
public partial class MainWindow
{
    readonly Option ClipboardSync = new(true), FollowWindowSize = new(true), ShowHostStatus = new(false), TabAlerts = new(true), TerminalMenuOn = new(true),
                    RestoreTabs = new(false), CloseToTray = new(false), RequireHello = new(false), IdleLock = new(false);

    /// <summary>齒輪面板的開關磚：和設定視窗是同一份設定，一邊改了另一邊跟著變。</summary>
    void BindQuickPanel()
    {
        UseOpaqueMenuWindow(SettingsButton.ContextMenu);
        static void Bind(MenuItem tile, Option option, RoutedEventHandler changed)
        {
            tile.SetBinding(MenuItem.IsCheckedProperty, new Binding(nameof(Option.IsChecked)) { Source = option, Mode = BindingMode.TwoWay });
            tile.Click += changed;
        }
        Bind(QuickAlerts, TabAlerts, TabAlerts_Click);
        Bind(QuickStatus, ShowHostStatus, ShowHostStatus_Click);
        Bind(QuickFollow, FollowWindowSize, FollowWindowSize_Click);
        Bind(QuickClipboard, ClipboardSync, (_, _) => SaveSettings());
        Bind(QuickLock, IdleLock, IdleLock_Click);
        QuickDark.Click += (_, _) =>
        {
            Appearance.Set(Appearance.Current with { Theme = QuickDark.IsChecked ? "dark" : "light" });
            _settings?.Refresh();
        };
    }

    void QuickPanel_Opened(object sender, RoutedEventArgs e) => QuickDark.IsChecked = Appearance.IsDark; // 跟隨 Windows 時看實際的樣子

    SettingsWindow? _settings;
    /// <summary>從設定視窗打開的對話框要在它上面，不是在主視窗上面。</summary>
    Window DialogOwner => _settings ?? (Window)this;

    void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (_settings != null)
        {
            if (_settings.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(_settings);
            _settings.Activate();
            return;
        }
        var w = _settings = new SettingsWindow { Owner = this };
        w.Closed += (_, _) => _settings = null;
        SettingsWindow.Bind(w.ClipboardSync, ClipboardSync, (_, _) => SaveSettings());
        SettingsWindow.Bind(w.FollowWindowSize, FollowWindowSize, FollowWindowSize_Click);
        SettingsWindow.Bind(w.ShowHostStatus, ShowHostStatus, ShowHostStatus_Click);
        SettingsWindow.Bind(w.TerminalMenuOn, TerminalMenuOn, TerminalMenuOn_Click);
        SettingsWindow.Bind(w.TabAlerts, TabAlerts, TabAlerts_Click);
        SettingsWindow.Bind(w.RestoreTabs, RestoreTabs, (_, _) => SaveSettings());
        SettingsWindow.Bind(w.CloseToTray, CloseToTray, CloseToTray_Click);
        SettingsWindow.Bind(w.RequireHello, RequireHello, RequireHello_Click);
        SettingsWindow.Bind(w.IdleLock, IdleLock, IdleLock_Click);
        w.Languages.SelectedItem = w.Languages.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == _language);
        w.Languages.SelectionChanged += Language_Changed;
        w.Accounts.Click += Accounts_Click;
        w.KnownHosts.Click += KnownHosts_Click;
        w.Export.Click += ExportServers_Click;
        w.Import.Click += ImportServers_Click;
        w.ImportOpenSsh.Click += ImportOpenSsh_Click;
        w.ImportPutty.Click += ImportPutty_Click;
        w.SaveAi.Click += SaveAi_Click;
        ShowWatchSettings();
        w.WatchInterval.SelectionChanged += WatchSettings_Changed;
        w.WatchNotify.Click += WatchSettings_Changed;
        w.Show();
    }

    /// <summary>主機總覽的自動更新：設定視窗和總覽分頁都能改，一邊改了另一邊跟著變。</summary>
    void ShowWatchSettings()
    {
        if (_settings is not { } w) return;
        w.WatchNotify.IsChecked = _watch.Notify; // 先改通知：改間隔會觸發 WatchSettings_Changed
        w.WatchInterval.SelectedIndex = Array.IndexOf(HostWatch.Choices, _watch.Minutes);
        w.WatchNotifyRow.IsEnabled = _watch.Minutes > 0;
    }

    void WatchSettings_Changed(object sender, RoutedEventArgs e)
    {
        int minutes = HostWatch.Choices[_settings!.WatchInterval.SelectedIndex];
        bool notify = _settings.WatchNotify.IsChecked == true;
        if (minutes != _watch.Minutes || notify != _watch.Notify) _watch.Set(minutes, notify);
    }

    /// <summary>做完設定裡的動作：主視窗的狀態文字可能被設定視窗蓋住，兩邊都寫。</summary>
    void SetSettingsStatus(string text, Brush dot)
    {
        SetStatus(text, dot);
        if (_settings == null) return;
        _settings.StatusText.Text = text;
        _settings.StatusText.Visibility = Visibility.Visible;
    }

    string _language = L.Setting; // 介面語言的選擇（"" = 跟隨 Windows），下次啟動生效

    void Language_Changed(object sender, SelectionChangedEventArgs e)
    {
        string language = (string)((ComboBoxItem)((ComboBox)sender).SelectedItem).Tag;
        if (language == _language) return;
        _language = language;
        SaveSettings();
        SetSettingsStatus(L.T("重新啟動 OmniHost 後會換成新的語言。"), DotOk);
    }
}
