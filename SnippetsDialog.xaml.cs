using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace OmniHost;

/// <summary>編輯 SSH 指令片段：左邊是清單，右邊填選取的那一個。按「儲存」才會寫入。</summary>
public partial class SnippetsDialog : Window
{
    public sealed record Row(Snippet Item, string Title, string Group, bool IsCommand) // 需為 public，WPF 繫結才讀得到
    {
        public override string ToString() => Title; // 螢幕朗讀
    }

    /// <summary>照顯示的順序；同一群組的一定排在一起。</summary>
    List<Snippet> _items = Snippet.InOrder(SnippetStore.Load());
    bool _filling;

    public SnippetsDialog()
    {
        InitializeComponent();
        Refresh(_items.FirstOrDefault());
        Fill();
        Loaded += (_, _) => { if (_items.Count == 0) AddButton.Focus(); else List.Focus(); };
    }

    Snippet? Selected => (List.SelectedItem as Row)?.Item;

    /// <summary>重列左邊的清單並選取一項；不動右邊的欄位。</summary>
    void Refresh(Snippet? select)
    {
        _items = Snippet.InOrder(_items);
        var rows = _items.Select(s => new Row(s, s.Name.Length > 0 ? s.Name : s.Command.Trim().Length > 0 ? s.Command : L.T("（新的指令片段）"),
                                              s.Group.Length > 0 ? s.Group : L.T("未分組"), s.Name.Length == 0 && s.Command.Trim().Length > 0)).ToList();
        var view = new ListCollectionView(rows);
        if (_items.Any(s => s.Group.Length > 0)) view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Row.Group)));
        _filling = true;
        List.ItemsSource = view;
        List.SelectedItem = rows.Find(r => r.Item == select);
        _filling = false;
        if (List.SelectedItem != null) List.ScrollIntoView(List.SelectedItem);
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpButton.IsEnabled = Neighbor(-1) >= 0;
        DownButton.IsEnabled = Neighbor(1) >= 0;
        DeleteButton.IsEnabled = Fields.IsEnabled = Selected != null;
    }

    /// <summary>把選取的那一個填到右邊的欄位。</summary>
    void Fill()
    {
        _filling = true;
        GroupBox.ItemsSource = _items.Select(s => s.Group).Where(g => g.Length > 0).Distinct().ToList();
        (NameBox.Text, GroupBox.Text, CommandBox.Text) = (Selected?.Name ?? "", Selected?.Group ?? "", Selected?.Command ?? "");
        ErrorText.Visibility = Visibility.Collapsed;
        _filling = false;
    }

    void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_filling) return;
        Fill();
        UpButton.IsEnabled = Neighbor(-1) >= 0;
        DownButton.IsEnabled = Neighbor(1) >= 0;
        DeleteButton.IsEnabled = Fields.IsEnabled = Selected != null;
    }

    void Field_Changed(object sender, TextChangedEventArgs e)
    {
        if (_filling || Selected is not { } s) return;
        string group = GroupBox.Text.Trim();
        if ((s.Name, s.Group, s.Command) == (NameBox.Text.Trim(), group, CommandBox.Text)) return;
        if (s.Group != group) // 換群組時排到那一群的最後，原本群組的順序不變
        {
            _items.Remove(s);
            _items.Add(s);
        }
        (s.Name, s.Group, s.Command) = (NameBox.Text.Trim(), group, CommandBox.Text);
        ErrorText.Visibility = Visibility.Collapsed;
        Refresh(s);
    }

    /// <summary>同一群組裡的上一個（-1）或下一個（1）；沒有就回傳 -1。</summary>
    int Neighbor(int step)
    {
        if (Selected is not { } s) return -1;
        int i = _items.IndexOf(s) + step;
        return i >= 0 && i < _items.Count && _items[i].Group == s.Group ? i : -1;
    }

    void Up_Click(object sender, RoutedEventArgs e) => Move(-1);
    void Down_Click(object sender, RoutedEventArgs e) => Move(1);

    void Move(int step)
    {
        if (Selected is not { } s || Neighbor(step) is not (>= 0 and var to)) return;
        _items.Remove(s);
        _items.Insert(to, s);
        Refresh(s);
    }

    void Add_Click(object sender, RoutedEventArgs e)
    {
        var added = new Snippet { Group = Selected?.Group ?? "" }; // 接在選取的後面、同一個群組
        _items.Insert(Selected is { } s ? _items.IndexOf(s) + 1 : _items.Count, added);
        Refresh(added);
        Fill();
        NameBox.Focus();
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } s) return;
        int i = _items.IndexOf(s);
        _items.RemoveAt(i);
        Refresh(_items.Count > 0 ? _items[Math.Min(i, _items.Count - 1)] : null);
        Fill();
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        _items.RemoveAll(s => s.Name.Length == 0 && s.Command.Trim().Length == 0); // 新增後什麼都沒填的
        if (_items.Find(s => s.Command.Trim().Length == 0) is { } missing)
        {
            Refresh(missing);
            Fill();
            ErrorText.Visibility = Visibility.Visible;
            CommandBox.Focus();
            return;
        }
        SnippetStore.Save(_items);
        DialogResult = true;
    }
}
