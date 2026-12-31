using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace OmniHost;

/// <summary>設定視窗：左邊選分區，右邊改設定，改了立刻套用。開關與按鈕由 MainWindow.OpenSettings 接上。</summary>
public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        BuildColors();
        BuildShortcuts();
        foreach (int minutes in HostWatch.Choices) WatchInterval.Items.Add(HostWatch.Name(minutes));
        ShowEditor();
        Editor.Click += (_, _) => { if (new EditorDialog { Owner = this }.ShowDialog() == true) ShowEditor(); };
        OpenSettings.Click += (_, _) => AboutDialog.OpenFolder(AppPaths.DataDir);
        OpenLogs.Click += (_, _) => AboutDialog.OpenFolder(SshView.LogFolder);
        Activated += (_, _) => ShowEditor(); // 可能剛從檔案分頁換過
        void Reload() { if (!AiForm.IsDirty) AiForm.Load(); } // 從 AI 面板打開的設定視窗改過；這裡正在改的不能蓋掉
        AiSettings.Changed += Reload;
        Closed += (_, _) => AiSettings.Changed -= Reload;
        Closing += (_, e) => e.Cancel = !AiSaved() && !_closeNow;
    }

    bool _closeNow, _asking;

    /// <summary>不問就關閉（鎖定、Windows 登出），還沒儲存的修改會放掉。</summary>
    internal void CloseNow()
    {
        _closeNow = true;
        if (!_asking) Close(); // 正在問要不要儲存：問完就會關閉
    }

    /// <summary>AI 助理那一頁有還沒儲存的修改時先問；false = 回去繼續編輯。</summary>
    bool AiSaved()
    {
        if (_closeNow || !AiForm.IsDirty) return true;
        _asking = true;
        var answer = ConfirmDialog.Ask(this, L.T("AI 助理"), L.T("AI 助理的設定改過了，還沒儲存。"), L.T("儲存"), L.T("不儲存"), L.T("繼續編輯"));
        _asking = false;
        if (answer == MessageBoxResult.No) return true;
        if (answer == MessageBoxResult.Yes && AiForm.Save()) { AiSettings.NotifyChanged(); return true; }
        if (!_closeNow) GoAi_Click(this, new RoutedEventArgs());
        return false;
    }

    void ShowEditor() => EditorRow.Tag = EditorStore.Load() is { } path ? EditorStore.Name(path) : L.T("還沒選；第一次編輯時會問");

    /// <summary>快速鍵一覽；按鍵用空白分開，單獨的「～」「／」不畫框。</summary>
    void BuildShortcuts()
    {
        void Group(string title, params (string Name, string? Note, string Keys)[] rows)
        {
            Shortcuts.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("GroupTitle") });
            var list = new StackPanel();
            foreach (var (name, note, keys) in rows)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal };
                foreach (string key in keys.Split(' '))
                {
                    var text = new TextBlock { Text = key, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
                    if (key is "～" or "／") { text.Margin = new Thickness(4, 0, 0, 0); line.Children.Add(text); continue; }
                    var cap = new Border { Child = text, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1, 1, 1, 2), Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(4, 0, 0, 0) };
                    cap.SetResourceReference(Border.BorderBrushProperty, "ControlStrongStrokeColorDefaultBrush");
                    cap.SetResourceReference(Border.BackgroundProperty, "ControlFillColorDefaultBrush");
                    line.Children.Add(cap);
                }
                var row = new HeaderedContentControl { Style = (Style)FindResource("Row"), Header = name, Tag = note, Content = line, BorderThickness = new Thickness(0, list.Children.Count == 0 ? 0 : 1, 0, 0) };
                SettingSearch.SetWords(row, $"快捷鍵 熱鍵 鍵盤 按鍵 keyboard shortcut hotkey {keys} {keys.Replace(' ', '+')}");
                list.Children.Add(row);
            }
            Shortcuts.Children.Add(new Border { Style = (Style)FindResource("Card"), Child = list });
        }
        Group(L.T("分頁與視窗"),
            (L.T("快速連線"), null, "Ctrl Shift K"),
            (L.T("直接跳到第幾個分頁"), L.T("由左到右數，首頁是 1"), "Ctrl Alt 1 ～ 9"),
            (L.T("上一個或下一個分頁"), null, "Ctrl Alt ← ／ →"),
            (L.T("全螢幕"), L.T("連線分頁；再按一次離開"), "Ctrl Alt Enter"));
        Group(L.T("首頁與檔案分頁"),
            (L.T("搜尋伺服器"), L.T("首頁"), "Ctrl F"),
            (L.T("關閉分頁"), L.T("檔案分頁"), "Ctrl W"),
            (L.T("重開剛關掉的分頁"), null, "Ctrl Shift T"));
        Group(L.T("SSH 終端機"),
            (L.T("複製"), null, "Ctrl Shift C"),
            (L.T("貼上"), null, "Ctrl Shift V"),
            (L.T("搜尋內容"), null, "Ctrl Shift F"),
            (L.T("AI 助理"), null, "Ctrl Shift A"),
            (L.T("字級放大、縮小、還原"), null, "Ctrl + ／ - ／ 0"));
    }

    internal static void Bind(System.Windows.Controls.Primitives.ToggleButton toggle, Option option, RoutedEventHandler changed)
    {
        toggle.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new Binding(nameof(Option.IsChecked)) { Source = option, Mode = BindingMode.TwoWay });
        toggle.Click += changed;
    }

    void Sections_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != Sections || Pages == null || Sections.SelectedIndex < 0) return; // 畫面還沒建好，或正在搜尋
        if (SearchBox.Text.Length > 0) SearchBox.Clear(); // 會放回原樣並顯示這一頁
        else ShowPage();
    }

    void ShowPage()
    {
        for (int i = 0; i < Pages.Children.Count; i++) Pages.Children[i].Visibility = i == Sections.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        PageScroll.ScrollToTop();
    }

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            SearchBox.Focus();
            SearchBox.SelectAll();
            return;
        }
        if (e.Key != Key.Escape || new[] { Languages, Themes, UiFonts, CodeFonts, TerminalSizes, WatchInterval }.Any(b => b.IsDropDownOpen) || AiForm.IsDropDownOpen) return;
        e.Handled = true;
        if (SearchBox.Text.Length > 0) SearchBox.Clear(); // 先清掉搜尋，再按一次才關閉
        else Close();
    }
}
