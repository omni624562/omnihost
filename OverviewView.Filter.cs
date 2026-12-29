using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace OmniHost;

/// <summary>主機總覽：用名稱、群組或「只看要注意的」篩選。只影響列出和匯出哪些，查詢時還是全部都查。</summary>
public partial class OverviewView
{
    /// <summary>重新列出群組，保留選好的那一個。</summary>
    void FillGroups()
    {
        var groups = _servers.Select(s => s.Group).Distinct().OrderBy(g => g.Length == 0).ThenBy(g => g, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (GroupBox.Items.Count > 0 && groups.SequenceEqual(GroupBox.Items.Cast<ComboBoxItem>().Skip(1).Select(i => (string)i.Tag))) return;
        string? chosen = (GroupBox.SelectedItem as ComboBoxItem)?.Tag as string;
        GroupBox.Items.Clear();
        GroupBox.Items.Add(new ComboBoxItem { Content = L.T("所有群組") });
        foreach (string g in groups) GroupBox.Items.Add(new ComboBoxItem { Content = new TextBlock { Text = g.Length > 0 ? g : L.T("未分組") }, Tag = g });
        GroupBox.SelectedIndex = chosen == null ? 0 : groups.IndexOf(chosen) + 1;
        GroupBox.Visibility = groups.Count < 2 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>符合篩選的主機；「只看要注意的」時，還在查的也先列著。</summary>
    List<Row> Visible()
    {
        string text = SearchBox.Text.Trim();
        string? group = (GroupBox.SelectedItem as ComboBoxItem)?.Tag as string;
        return [.. _rows.Where(r => (group == null || r.Server.Group == group) && (OnlyAttention.IsChecked != true || ShowChanges.IsChecked == true || r.Rank is <= 2 or 4) &&
                                    (r.Server.DisplayName.Contains(text, StringComparison.CurrentCultureIgnoreCase) || r.Server.Address.Contains(text, StringComparison.OrdinalIgnoreCase)))];
    }

    void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        SearchHint.Visibility = SearchBox.Text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        Show(_summary);
    }

    void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || SearchBox.Text.Length == 0) return;
        SearchBox.Clear();
        e.Handled = true;
    }
}
