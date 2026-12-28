using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace OmniHost;

/// <summary>連線組合：一組伺服器的分頁，在首頁按一下就全部打開。</summary>
public sealed class ConnectionSet
{
    public string Name { get; set; } = "";
    /// <summary>依分頁順序，每個是伺服器的 Id，檔案分頁後面加「:f」，右邊有分割窗格的加「:s」和右邊那一台的 Id（和設定檔裡上次的分頁相同）。</summary>
    public List<string> Tabs { get; set; } = [];
}

/// <summary>首頁上的一個組合。</summary>
public sealed record SetCard(ConnectionSet Set, string Name, string Detail);

/// <summary>組合存在 %APPDATA%\OmniHost\sets.json。</summary>
static class SetStore
{
    static readonly string FilePath = AppPaths.File("sets.json");
    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static List<ConnectionSet> Load()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<List<ConnectionSet>>(File.ReadAllText(FilePath)) ?? [] : []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    public static void Save(List<ConnectionSet> sets)
    {
        try
        {
            File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(sets, Options)); // 寫完整了才換過去
            File.Move(FilePath + ".tmp", FilePath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

public partial class MainWindow
{
    readonly List<ConnectionSet> _sets = SetStore.Load();
    readonly System.Collections.ObjectModel.ObservableCollection<object> _setCards = [];

    static string LeftKey(Tab t) => t.View!.Profile.Id.ToString("N") + (t.View is SftpView ? ":f" : "");

    /// <summary>還沒連上、右邊還沒開的，也記得右邊是哪一台。</summary>
    string TabKey(Tab t) => LeftKey(t) + ((t.Split is { State: not SessionState.Ended } s ? s.Profile.Id : t.Right) is { } right && _servers.Any(x => x.Id == right) ? $":s{right:N}" : "");

    /// <summary>TabKey 的反向；伺服器已經刪除時是 null。</summary>
    (ServerProfile Server, bool Files, ServerProfile? Right)? FindTab(string key)
    {
        var f = key.Split(':');
        if (!Guid.TryParse(f[0], out var id) || _servers.FirstOrDefault(s => s.Id == id) is not { } p) return null;
        bool files = f.Length > 1 && f[1] == "f";
        if (files && !p.HasFiles) return null;
        var right = f.Length > 1 && f[1].StartsWith('s') && Guid.TryParse(f[1][1..], out var r) && p.Kind == ServerKind.Ssh ? _servers.FirstOrDefault(s => s.Id == r && s.Kind == ServerKind.Ssh) : null;
        return (p, files, right);
    }

    /// <summary>可以存進組合的分頁：開著的、在伺服器清單裡的；即時查看檔案的不算。</summary>
    List<Tab> SavableTabs() => [.. _tabs.Where(t => t.View is { State: not SessionState.Ended } and not SshView { TailPath: not null } && _servers.Contains(t.View.Profile))];

    void RefreshSets(bool searching)
    {
        string Detail(ConnectionSet set) => string.Join(L.T("、"), set.Tabs.Select(FindTab).OfType<(ServerProfile Server, bool Files, ServerProfile? Right)>()
            .Select(t => TabTitle(t.Server, t.Files) + (t.Right != null && t.Right != t.Server ? " ｜ " + t.Right.DisplayName : "")));
        Sync(_setCards, searching ? [] : [.. _sets.Select(s => new SetCard(s, s.Name, Detail(s) is { Length: > 0 } d ? d : L.T("裡面的伺服器都已刪除")))]);
        SetSection.Visibility = _setCards.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void SaveSets()
    {
        SetStore.Save(_sets);
        RefreshServers();
    }

    /// <summary>詢問名稱；和別的組合同名時先問要不要取代。取消是 null。</summary>
    string? AskSetName(string title, string initial, ConnectionSet? self)
    {
        var dlg = new NameDialog(title, L.T("組合的名稱"), initial) { Owner = this };
        if (dlg.ShowDialog() != true) return null;
        if (_sets.Find(s => s != self && s.Name == dlg.Value) is { } same)
        {
            if (ConfirmDialog.Ask(this, title, L.F($"已經有「{dlg.Value}」這個組合。要取代它嗎？"), L.T("取代")) != MessageBoxResult.Yes) return null;
            if (self != null) _sets.Remove(same);
        }
        return dlg.Value;
    }

    void SaveTabsAsSet()
    {
        var tabs = SavableTabs().Select(TabKey).ToList();
        if (tabs.Count == 0 || AskSetName(L.T("把目前的分頁存成組合"), "", null) is not { } name) return;
        if (_sets.Find(s => s.Name == name) is { } same) same.Tabs = tabs;
        else _sets.Add(new ConnectionSet { Name = name, Tabs = tabs });
        SaveSets();
        SetStatus(L.F($"已存成組合「{name}」，在首頁按一下就全部打開"), DotOk);
    }

    void Set_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is SetCard c) _ = OpenSetAsync(c.Set);
    }

    /// <summary>打開組合裡的每一個分頁；已經開著的不重複開。最後切到第一個。</summary>
    async Task OpenSetAsync(ConnectionSet set)
    {
        var before = _tabs.ToList();
        var open = OpenTabsOf(set);
        for (int i = 0; i < open.Length; i++)
        {
            if (FindTab(set.Tabs[i]) is not { } t) continue;
            if (open[i] is { } tab)
            {
                if (t.Right == null || tab.Split != null) continue;
                tab.Right = t.Right.Id; // 左邊開著、右邊還沒開：補開右邊；還在連線的等登入後再開
                OpenRight(tab);
                continue;
            }
            _nextRight = t.Right?.Id;
            // 都還沒開：和按磚一樣，關機中的電腦會先問要不要開機
            if (!t.Files && !_tabs.Any(x => x.View?.Profile == t.Server)) ConnectServer(t.Server);
            else _ = ConnectToAsync(t.Server, t.Files, select: false);
            _nextRight = null;
        }
        // 終端機要看得到才量得出大小、才會連線：新開的輪流顯示一下。使用者自己切到別的分頁就不再動
        foreach (var tab in _tabs.Except(before).Where(t => t.View is SshView).ToList())
        {
            SelectTab(tab);
            var view = (SshView)tab.View!;
            for (int i = 0; i < 200 && _active == tab && view.State == SessionState.Connecting && !view.PageReady; i++) await Task.Delay(50);
            if (_active != tab) return;
        }
        if (OpenTabsOf(set).FirstOrDefault(t => t != null) is { } first) SelectTab(first);
    }

    /// <summary>組合裡的每一項目前是哪個分頁（null = 沒開）。先找完全相同的，再找左邊相同的；一個分頁只算一次。</summary>
    Tab?[] OpenTabsOf(ConnectionSet set)
    {
        var rest = SavableTabs();
        var found = new Tab?[set.Tabs.Count];
        void Match(Func<string, Tab, bool> same)
        {
            for (int i = 0; i < found.Length; i++)
                if (found[i] == null && rest.Find(t => same(set.Tabs[i], t)) is { } tab) { found[i] = tab; rest.Remove(tab); }
        }
        Match((key, t) => key == TabKey(t));
        Match((key, t) => key == LeftKey(t));
        Match((key, t) => t.Split == null && key.StartsWith(LeftKey(t) + ":s", StringComparison.Ordinal));
        return found;
    }

    void SetMenu_Opened(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)sender;
        if (menu.DataContext is not SetCard { Set: var set }) return;
        menu.Items.Clear();
        MenuItem Item(string glyph, string text, Action click, bool enabled = true)
        {
            var item = new MenuItem { Header = text, Icon = MenuIcon.Of(glyph), IsEnabled = enabled };
            item.Click += (_, _) => Dispatcher.BeginInvoke(click); // 等選單關好
            menu.Items.Add(item);
            return item;
        }
        Item("\uE8A7", L.T("全部打開"), () => _ = OpenSetAsync(set));
        var now = SavableTabs().Select(TabKey).ToList();
        Item("\uE72C", L.T("改成目前開著的分頁"), () =>
        {
            if (ConfirmDialog.Ask(this, L.T("改成目前開著的分頁"), L.F($"要把組合「{set.Name}」的內容換成目前開著的 {now.Count} 個分頁嗎？"), L.T("更換")) != MessageBoxResult.Yes) return;
            set.Tabs = now;
            SaveSets();
        }, now.Count > 0);
        Item("\uE8AC", L.T("重新命名…"), () =>
        {
            if (AskSetName(L.T("重新命名"), set.Name, set) is not { } name) return;
            set.Name = name;
            SaveSets();
        });
        menu.Items.Add(new Separator());
        Item("\uE74D", L.T("刪除"), () =>
        {
            if (ConfirmDialog.Ask(this, L.T("刪除組合"), L.F($"要刪除組合「{set.Name}」嗎？裡面的伺服器不會刪除。"), L.T("刪除")) != MessageBoxResult.Yes) return;
            _sets.Remove(set);
            SaveSets();
        }).SetResourceReference(ForegroundProperty, "SystemFillColorCriticalBrush");
    }
}
