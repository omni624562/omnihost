using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;

namespace OmniHost;

/// <summary>搜尋設定：把各頁符合的設定列在一起，開關和選單可以直接在結果裡改。</summary>
public partial class SettingsWindow
{
    int _before; // 開始搜尋前在哪一頁，清掉搜尋文字就回去

    void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        string[] terms = SearchBox.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0)
        {
            Filter(null);
            if (Sections.SelectedIndex < 0) Sections.SelectedIndex = _before;
            else ShowPage();
            return;
        }
        if (Sections.SelectedIndex >= 0) { _before = Sections.SelectedIndex; Sections.SelectedIndex = -1; }
        Filter(terms);
        PageScroll.ScrollToTop();
    }

    /// <summary>不搬動設定，只把不符合的藏起來；null = 全部放回原樣。</summary>
    void Filter(string[]? terms)
    {
        SettingSearch.SetTerms(Pages, terms);
        int found = 0;
        for (int i = 0; i < Pages.Children.Count; i++)
        {
            var page = (Panel)Pages.Children[i];
            var section = (ListBoxItem)Sections.Items[i];
            string name = AutomationProperties.GetName(section), group = "";
            var path = page.Children.OfType<TextBlock>().FirstOrDefault(t => t.Tag == section) ?? AddPath(page, section, i);
            int here = 0;
            foreach (FrameworkElement part in page.Children)
            {
                if (part == path) continue;
                bool show = terms == null && !SettingSearch.GetOnly(part);
                if (part is TextBlock title && title.Style == FindResource("GroupTitle")) group = title.Text;
                if (part is Border { Child: Panel list } && list.Children.OfType<FrameworkElement>().Any(r => Words(r).Length > 0))
                {
                    int rows = 0;
                    foreach (FrameworkElement row in list.Children)
                    {
                        bool match = terms == null || Words(row) is { Length: > 0 } words && SettingSearch.Match($"{name} {group} {words}", terms);
                        row.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                        if (!match) continue;
                        var line = new Thickness(0, rows++ == 0 ? 0 : 1, 0, 0); // 每張卡片的第一列上面沒有分隔線
                        if (row is Border b) b.BorderThickness = line; else ((Control)row).BorderThickness = line;
                    }
                    if (terms != null) show = rows > 0;
                    here += rows;
                }
                part.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            }
            if (terms != null) page.Visibility = here > 0 ? Visibility.Visible : Visibility.Collapsed;
            path.Visibility = terms != null ? Visibility.Visible : Visibility.Collapsed;
            found += here;
        }
        Found.Visibility = terms != null ? Visibility.Visible : Visibility.Collapsed;
        if (terms != null) Found.Text = found > 0 ? L.F($"找到 {found} 項") : L.F($"找不到「{SearchBox.Text.Trim()}」");
    }

    static string Words(FrameworkElement row) => row is HeaderedContentControl c ? $"{c.Header} {c.Tag} {SettingSearch.GetWords(row)}" : SettingSearch.GetWords(row);

    /// <summary>結果上面的「程式 › 外觀」，按下去就到那一頁。</summary>
    TextBlock AddPath(Panel page, ListBoxItem section, int index)
    {
        string group = (string)Sections.Items.Cast<ListBoxItem>().Take(index + 1).Last(s => s.Tag != null).Tag;
        var link = new Hyperlink(new Run($"{group} › {AutomationProperties.GetName(section)}")) { TextDecorations = null };
        link.Click += (_, _) => Sections.SelectedIndex = index;
        var path = new TextBlock(link) { Tag = section, FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 0, 0, 8) };
        page.Children.Insert(0, path);
        return path;
    }

    void GoAi_Click(object sender, RoutedEventArgs e) => Sections.SelectedIndex = Pages.Children.IndexOf((UIElement)AiForm.Parent);
}
