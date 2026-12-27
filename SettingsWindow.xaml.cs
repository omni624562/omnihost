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
    }

    internal static void Bind(System.Windows.Controls.Primitives.ToggleButton toggle, Option option, RoutedEventHandler changed)
    {
        toggle.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new Binding(nameof(Option.IsChecked)) { Source = option, Mode = BindingMode.TwoWay });
        toggle.Click += changed;
    }

    void Sections_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != Sections || Pages == null) return; // 畫面還沒建好
        for (int i = 0; i < Pages.Children.Count; i++) Pages.Children[i].Visibility = i == Sections.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        PageScroll.ScrollToTop();
    }

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || new[] { Languages, Themes, Titles, UiFonts, CodeFonts, TerminalSizes }.Any(b => b.IsDropDownOpen)) return;
        e.Handled = true;
        Close();
    }
}
