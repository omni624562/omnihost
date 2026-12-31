using System.IO;
using System.Windows;

namespace OmniHost;

/// <summary>匯出與匯入伺服器清單（本程式的檔案、OpenSSH、PuTTY、.rdp）。</summary>
public partial class MainWindow
{
    // ── 匯出／匯入伺服器清單 ─────────────────────────────

    /// <summary>匯出檔的內容：伺服器、SSH tunnel、指令片段與連線組合。登入密碼存在認證管理員，只有加密匯出時可以選擇包含。</summary>
    sealed class ExportFile
    {
        public int Version { get; set; } = 1;
        public List<ServerProfile> Servers { get; set; } = [];
        public List<TunnelProfile> Tunnels { get; set; } = [];
        /// <summary>伺服器用到的共用登入帳號。</summary>
        public List<SharedAccount> Accounts { get; set; } = [];
        public List<Snippet> Snippets { get; set; } = [];
        /// <summary>連線組合；裡面的分頁用 Servers 的識別碼。</summary>
        public List<ConnectionSet> Sets { get; set; } = [];
        /// <summary>外觀和「連線」分區的開關；匯出時可以選擇不包含。</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ExportSettings? Settings { get; set; }
        /// <summary>伺服器、tunnel 或共用帳號的識別碼 → 登入密碼。</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<Guid, string>? Passwords { get; set; }
    }

    sealed class ExportSettings
    {
        public Appearance.Settings Appearance { get; set; } = new();
        /// <summary>開關的名稱（見 Carried）→ 開或關。</summary>
        public Dictionary<string, bool> Switches { get; set; } = [];
    }

    /// <summary>跟著匯出檔走的開關：終端機、遠端桌面與背景分頁提醒。安全、語言、AI 與關閉視窗的方式由每台電腦自己決定。</summary>
    (string Name, Option Option, RoutedEventHandler Changed)[] Carried =>
        [(nameof(FollowWindowSize), FollowWindowSize, FollowWindowSize_Click), (nameof(ClipboardSync), ClipboardSync, (_, _) => SaveSettings()), (nameof(ShowHostStatus), ShowHostStatus, ShowHostStatus_Click),
         (nameof(TerminalMenuOn), TerminalMenuOn, TerminalMenuOn_Click), (nameof(TabAlerts), TabAlerts, TabAlerts_Click)];

    static readonly System.Text.Json.JsonSerializerOptions ExportOptions = new() { WriteIndented = true };
    /// <summary>匯入時不接受把文字欄位寫成 null 的檔案（當成格式錯誤）；程式裡這些欄位一律不是 null。</summary>
    static readonly System.Text.Json.JsonSerializerOptions ImportOptions = new() { RespectNullableAnnotations = true };

    void ExportServers_Click(object sender, RoutedEventArgs e)
    {
        var options = new ExportDialog(_servers.Count, _tunnels.Count, SnippetStore.Load().Count, _sets.Count) { Owner = DialogOwner };
        if (options.ShowDialog() != true) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = L.T("匯出伺服器清單"), Filter = L.T("OmniHost 伺服器清單 (*.json)|*.json"),
            FileName = L.F($"OmniHost 伺服器清單 {DateTime.Now:yyyyMMdd}.json"),
        };
        if (dlg.ShowDialog(DialogOwner) == true) ExportTo(dlg.FileName, options.Password, options.IncludePasswords, options.IncludeSettings);
    }

    /// <summary>寫出匯出檔。password = null 時不加密，也一定不含登入密碼。</summary>
    void ExportTo(string path, string? password, bool includePasswords, bool includeSettings)
    {
        var file = new ExportFile { Servers = _servers, Tunnels = _tunnels, Accounts = AccountStore.All.FindAll(a => AccountStore.UsedBy(a).Count > 0), Snippets = SnippetStore.Load(), Sets = _sets };
        if (includeSettings) file.Settings = new() { Appearance = Appearance.Current, Switches = Carried.ToDictionary(c => c.Name, c => c.Option.IsChecked) };
        if (password != null && includePasswords)
        {
            file.Passwords = [];
            foreach (var s in _servers.Where(s => s.RememberPassword))
                if (CredentialStore.Load(s.KeyHost, s.Port) is { } saved) file.Passwords[s.Id] = saved;
            foreach (var t in _tunnels.Where(t => t.RememberPassword))
                if (CredentialStore.Load(t.Host, t.Port) is { } saved) file.Passwords[t.Id] = saved;
            foreach (var a in file.Accounts)
                if (AccountStore.Password(a.Id) is { } saved) file.Passwords[a.Id] = saved;
        }
        string text = System.Text.Json.JsonSerializer.Serialize(file, ExportOptions);
        try
        {
            File.WriteAllText(path, password == null ? text : ExportCrypto.Encrypt(text, password));
            SetSettingsStatus(file.Passwords is { } p ? L.F($"已加密匯出 {_servers.Count} 台伺服器、{_tunnels.Count} 台跳板主機，包含 {p.Count} 組登入密碼")
                      : password != null ? L.F($"已加密匯出 {_servers.Count} 台伺服器、{_tunnels.Count} 台跳板主機（不含登入密碼）")
                      : L.F($"已匯出 {_servers.Count} 台伺服器、{_tunnels.Count} 台跳板主機（不含密碼）"), DotOk);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(DialogOwner, ex.Message, L.T("匯出失敗"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>匯入：加入清單裡還沒有的伺服器與 tunnel（類型、主機、Port、帳號、經由都相同的伺服器視為已存在）。</summary>
    void ImportServers_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.T("匯入伺服器清單"),
            Filter = L.T("伺服器清單或遠端桌面檔 (*.json;*.rdp)|*.json;*.rdp|OmniHost 伺服器清單 (*.json)|*.json|遠端桌面連線 (*.rdp)|*.rdp"),
            Multiselect = true,
        };
        if (dlg.ShowDialog(DialogOwner) != true) return;
        if (dlg.FileNames.Any(f => f.EndsWith(".rdp", StringComparison.OrdinalIgnoreCase)))
        {
            ImportRdpFiles(dlg.FileNames);
            return;
        }
        if (dlg.FileNames.Length > 1)
        {
            MessageBox.Show(DialogOwner, L.T("伺服器清單（.json）一次只能匯入一個檔案。"), L.T("匯入"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ImportJsonFile(dlg.FileName);
    }

    void ImportJsonFile(string path)
    {
        ExportFile? file;
        try
        {
            string text = File.ReadAllText(path);
            if (ExportCrypto.IsEncrypted(text))
            {
                if (DecryptExport(text, Path.GetFileName(path)) is not { } plain) return; // 使用者取消
                text = plain;
            }
            file = System.Text.Json.JsonSerializer.Deserialize<ExportFile>(text, ImportOptions);
            file?.Servers.RemoveAll(s => s is null); // 清單裡的 null 不算一台
            file?.Tunnels.RemoveAll(t => t is null);
            file?.Accounts.RemoveAll(a => a is null);
            file?.Snippets.RemoveAll(s => s is null);
            file?.Sets.RemoveAll(s => s is null || s.Name.Trim().Length == 0);
            if (file != null && file.Servers.Select(s => s.Host + s.User).Concat(file.Tunnels.Select(t => t.Host + t.User)).Concat(file.Accounts.Select(a => a.User)).Any(x => x.Any(char.IsControl)))
                throw new System.Text.Json.JsonException(L.T("主機或帳號裡有換行或看不見的字元。"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            MessageBox.Show(DialogOwner, L.T("無法讀取這個檔案：") + ex.Message, L.T("匯入失敗"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // 只加入還沒有的指令片段；一個片段只能有一行，看不見的控制字元不收
        var snippets = SnippetStore.Load();
        var newSnippets = (file?.Snippets ?? []).Where(s => !string.IsNullOrWhiteSpace(s.Command) && !(s.Name + s.Group + s.Command).Any(x => char.IsControl(x) && x != '\t'))
                                                .DistinctBy(s => s.Command).Where(s => !snippets.Any(x => x.Command == s.Command)).ToList();
        // 和這台電腦不同的才問要不要套用
        var look = file?.Settings is { } fs ? Appearance.Checked(fs.Appearance) : Appearance.Current;
        var switches = Carried.Where(c => file?.Settings?.Switches.TryGetValue(c.Name, out bool on) == true && on != c.Option.IsChecked).ToList();
        bool settings = look != Appearance.Current || switches.Count > 0;
        if (file == null || (file.Servers.Count == 0 && file.Tunnels.Count == 0 && file.Snippets.Count == 0 && !settings))
        {
            MessageBox.Show(DialogOwner, L.T("這個檔案裡沒有伺服器。"), L.T("匯入"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ServerProfile? Same(ServerProfile s) =>
            _servers.Find(x => x.Kind == s.Kind && x.Port == s.Port && x.TunnelId == s.TunnelId &&
                              string.Equals(x.Host, s.Host, StringComparison.OrdinalIgnoreCase) &&
                              string.Equals(x.User, s.User, StringComparison.OrdinalIgnoreCase));
        bool Exists(ServerProfile s) => Same(s) != null;
        if (!ConfirmImport(file.Servers.Where(s => !Exists(s)).ToList(), file.Tunnels.Where(t => !_tunnels.Any(x => x.Id == t.Id)).ToList(),
                           L.T("匯入伺服器清單"))) return;
        // 名稱可能和指令做的事不同，所以兩個都列出來
        static string Describe(Snippet s)
        {
            string title = string.Join(" / ", new[] { s.Group, s.Name }.Where(x => x.Length > 0));
            return (title.Length > 0 ? ImportReview.Visible(title) + "\n    " : "") + ImportReview.Visible(s.Command);
        }
        // 指令片段點一下就會在遠端執行：全部列出來，確認過才加入
        if (newSnippets.Count > 0)
        {
            var answer = ConfirmDialog.Ask(DialogOwner, L.T("匯入伺服器清單"), L.F($"檔案裡有 {newSnippets.Count} 個這台電腦沒有的指令片段。加入後，在選單點一下就會在遠端執行："),
                                           L.T("加入"), L.T("不加入指令片段"), L.T("不匯入"), mono: string.Join("\n", newSnippets.Select(Describe)), after: L.T("來源不明或看不懂上面的內容時，請不要加入。"));
            if (answer is not (MessageBoxResult.Yes or MessageBoxResult.No)) return;
            if (answer == MessageBoxResult.No) newSnippets.Clear();
        }
        if (settings)
        {
            var answer = ConfirmDialog.Ask(DialogOwner, L.T("匯入伺服器清單"), L.T("檔案裡有外觀和開關的設定，要套用到這台電腦嗎？\n\n會換掉這台電腦目前的外觀、字型和「連線」的開關。不套用也會匯入伺服器。"),
                                           L.T("套用"), L.T("不套用"), L.T("不匯入"));
            if (answer is not (MessageBoxResult.Yes or MessageBoxResult.No)) return;
            settings = answer == MessageBoxResult.Yes;
        }
        int addedT = 0, addedS = 0, skipped = 0, restored = 0;
        // 只還原這次加入的項目；這台電腦已經存了同一台主機的密碼時，保留原本的
        void Restore(Guid id, string host, int port, string user, bool remember)
        {
            if (remember && file.Passwords?.GetValueOrDefault(id) is { } saved && CredentialStore.Load(host, port) == null && CredentialStore.Save(host, port, user, saved)) restored++;
        }
        foreach (var t in file.Tunnels)
        {
            if (_tunnels.Any(x => x.Id == t.Id)) { skipped++; continue; }
            _tunnels.Add(t);
            Restore(t.Id, t.Host, t.Port, t.User, t.RememberPassword);
            addedT++;
        }
        foreach (var a in file.Accounts.Where(a => file.Servers.Any(s => s.AccountId == a.Id && !Exists(s)) && AccountStore.Find(a.Id) == null).ToList())
        {
            AccountStore.Save(a);
            if (file.Passwords?.GetValueOrDefault(a.Id) is { } saved && AccountStore.SavePassword(a, saved)) restored++;
        }
        var ids = new Dictionary<Guid, Guid>(); // 檔案裡的伺服器 → 這台電腦的（已經有的是另一個識別碼）
        foreach (var s in file.Servers)
        {
            if (Same(s) is { } same) { ids[s.Id] = same.Id; skipped++; continue; }
            Guid inFile = s.Id;
            if (_servers.Any(x => x.Id == inFile)) s.Id = Guid.NewGuid(); // 匯出後改過主機的同一台：當成另一台，識別碼不能重複
            ids[inFile] = s.Id;
            if (AccountStore.Find(s.AccountId) is { } account) s.User = account.User; else s.AccountId = null; // 找不到共用帳號就各自輸入密碼
            if (s.TunnelId is { } tid && !_tunnels.Any(x => x.Id == tid)) s.TunnelId = null; // 找不到 tunnel 就改直接連線
            _servers.Add(s);
            Restore(inFile, s.KeyHost, s.Port, s.User, s.RememberPassword);
            addedS++;
        }
        if (newSnippets.Count > 0) SnippetStore.Save([.. snippets, .. newSnippets]);
        int addedSets = 0;
        // 右邊窗格的識別碼也要換；檔案裡沒有那一台就只開左邊
        string Suffix(string s) => !s.StartsWith('s') ? ":" + s : Guid.TryParse(s[1..], out var right) && ids.TryGetValue(right, out var id) ? $":s{id:N}" : "";
        foreach (var set in file.Sets.Where(s => !_sets.Any(x => x.Name == s.Name)).DistinctBy(s => s.Name).ToList()) // 同名的保留這台電腦的
        {
            var tabs = set.Tabs.Where(t => t != null).Select(t => t.Split(':', 2)).Where(t => Guid.TryParse(t[0], out var id) && ids.ContainsKey(id))
                               .Select(t => ids[Guid.Parse(t[0])].ToString("N") + (t.Length > 1 ? Suffix(t[1]) : "")).ToList();
            if (tabs.Count == 0) continue;
            _sets.Add(new ConnectionSet { Name = set.Name, Tabs = tabs });
            addedSets++;
        }
        if (settings)
        {
            Appearance.Set(look);
            foreach (var (_, option, changed) in switches) { option.IsChecked = !option.IsChecked; changed(this, new()); }
            _settings?.Refresh();
        }
        SetStore.Save(_sets);
        ServerStore.Save(_servers);
        TunnelStore.Save(_tunnels);
        RefreshServers();
        _ = CheckOnlineAsync();
        MessageBox.Show(DialogOwner, L.F($"已加入 {addedS} 台伺服器、{addedT} 台跳板主機") + (skipped > 0 ? L.F($"，略過 {skipped} 項已存在的。") : L.T("。")) +
                              (newSnippets.Count + addedSets > 0 ? "\n" + L.F($"另外加入 {newSnippets.Count} 個指令片段、{addedSets} 個連線組合。") : "") +
                              (settings ? "\n" + L.T("已套用外觀和開關的設定。") : "") +
                              (file.Passwords != null ? "\n\n" + L.F($"已還原 {restored} 組登入密碼。") : L.T("\n\n檔案裡沒有登入密碼，第一次連線時需要再輸入。")),
                        L.T("匯入伺服器清單"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>詢問檔案密碼並解密，密碼不對就再問；取消時回傳 null。</summary>
    string? DecryptExport(string text, string name)
    {
        string prompt = L.F($"「{name}」有加密，請輸入匯出時設定的檔案密碼。");
        for (string problem = ""; ; problem = L.T("密碼不對，或檔案已經損壞。") + "\n")
        {
            var dlg = new PasswordDialog(problem + prompt, false, showRemember: false) { Owner = DialogOwner, Title = L.T("匯入伺服器清單"), ShowActivated = DialogOwner.IsActive };
            dlg.OkButton.Content = L.T("開啟");
            if (dlg.ShowDialog() != true) return null;
            if (ExportCrypto.Decrypt(text, dlg.Password) is { } plain) return plain;
        }
    }

    /// <summary>
    /// 要匯入的伺服器若帶有連線時會自動生效的設定（見 ImportReview），先列出來請使用者決定：
    /// 是 = 照原樣匯入、否 = 匯入但清除這些設定、取消 = 不匯入（回傳 false）。
    /// 項目多的時候分成幾個視窗問，每個回答只管那個視窗列出來的項目（沒列出來的不會被「是」一起放行）。
    /// tunnels 是這次會一起加入的 SSH tunnel。
    /// </summary>
    bool ConfirmImport(List<ServerProfile> incoming, List<TunnelProfile> tunnels, string title)
    {
        foreach (var s in incoming) ImportReview.Normalize(s);
        var entries = ImportReview.Find(incoming, tunnels);
        var clear = new List<ImportReview.Entry>();
        int pages = (entries.Count + ImportReview.PageSize - 1) / ImportReview.PageSize;
        for (int page = 0; page < pages; page++)
        {
            var shown = entries.Skip(page * ImportReview.PageSize).Take(ImportReview.PageSize).ToList();
            var answer = ConfirmDialog.Ask(DialogOwner, pages > 1 ? title + L.F($"（第 {page + 1}／{pages} 頁）") : title, ImportReview.Describe(shown, entries.Count),
                                           L.T("照原樣匯入"), L.T("清除這些設定後匯入"), L.T("不匯入"));
            if (answer is not (MessageBoxResult.Yes or MessageBoxResult.No)) return false;
            if (answer == MessageBoxResult.No) clear.AddRange(shown);
        }
        foreach (var entry in clear) entry.Clear();
        return true;
    }

    void ImportOpenSsh_Click(object sender, RoutedEventArgs e)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path = System.IO.Path.Combine(home, ".ssh", "config");
        if (!File.Exists(path))
        {
            MessageBox.Show(DialogOwner, L.T("找不到 OpenSSH 的設定檔：") + "\n" + path, L.T("從 OpenSSH 設定檔匯入"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        List<ServerProfile> found;
        try { found = SshImport.FromOpenSsh(File.ReadAllText(path), home); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(DialogOwner, L.F($"讀不到設定檔：{ex.Message}"), L.T("從 OpenSSH 設定檔匯入"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ImportSshServers(found, L.T("從 OpenSSH 設定檔匯入"), L.T("設定檔裡沒有寫明名稱的 Host。"),
                         L.T("只匯入主機、Port、帳號與金鑰檔；ProxyJump、轉送等其他設定沒有匯入。"));
    }

    void ImportPutty_Click(object sender, RoutedEventArgs e)
    {
        var (found, noUser) = SshImport.FromPutty();
        ImportSshServers(found, L.T("從 PuTTY 匯入"), L.T("這台電腦的 PuTTY 沒有儲存 SSH 工作階段。"),
                         L.T("只匯入主機、Port 與帳號；PuTTY 格式（.ppk）的金鑰檔沒有匯入，這些伺服器會用密碼登入。") +
                         (noUser > 0 ? "\n" + L.F($"另外有 {noUser} 個工作階段沒有設定帳號，沒有匯入。") : ""));
    }

    /// <summary>把從別的 SSH 用戶端讀到的伺服器加入清單：同主機、Port、帳號的 SSH 伺服器已存在就略過；加入前列出名稱讓使用者確認。</summary>
    void ImportSshServers(List<ServerProfile> found, string title, string none, string note)
    {
        var loaded = new List<ServerProfile>();
        foreach (var s in found)
            if (!_servers.Concat(loaded).Any(x => x.Kind == ServerKind.Ssh && x.Port == s.Port && x.TunnelId == null &&
                                                  string.Equals(x.Host, s.Host, StringComparison.OrdinalIgnoreCase) &&
                                                  string.Equals(x.User, s.User, StringComparison.OrdinalIgnoreCase))) loaded.Add(s);
        int skipped = found.Count - loaded.Count;
        if (loaded.Count == 0)
        {
            MessageBox.Show(DialogOwner, found.Count == 0 ? none : L.F($"找到的 {found.Count} 台都已經在清單裡了。"), title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string names = string.Join("\n", loaded.Take(15).Select(s => "・" + s.DisplayName + (s.Name.Length > 0 ? "　" + s.Address : ""))) + (loaded.Count > 15 ? "\n…" : "");
        if (ConfirmDialog.Ask(DialogOwner, title, L.F($"找到 {loaded.Count} 台可以加入的 SSH 伺服器：") + "\n\n" + names +
                              (skipped > 0 ? "\n\n" + L.F($"另外 {skipped} 台已經在清單裡，會略過。") : ""),
                              L.T("加入清單"), after: note, defaultYes: true) != MessageBoxResult.Yes) return;
        if (!ConfirmImport(loaded, [], title)) return;
        _servers.AddRange(loaded);
        ServerStore.Save(_servers);
        RefreshServers();
        _ = CheckOnlineAsync();
        SetSettingsStatus(L.F($"已加入 {loaded.Count} 台 SSH 伺服器"), DotOk);
    }

    /// <summary>匯入 Windows 遠端桌面的 .rdp 檔（可一次選多個）；同主機、Port、帳號的 RDP 伺服器已存在就略過。</summary>
    void ImportRdpFiles(string[] files)
    {
        int added = 0, skipped = 0, failed = 0;
        var loaded = new List<ServerProfile>();
        foreach (var f in files.Where(f => f.EndsWith(".rdp", StringComparison.OrdinalIgnoreCase)))
        {
            if (RdpFileImport.Load(f) is not { } s) { failed++; continue; }
            if (_servers.Concat(loaded).Any(x => x.Kind == ServerKind.Rdp && x.Port == s.Port && x.TunnelId == null &&
                                  string.Equals(x.Host, s.Host, StringComparison.OrdinalIgnoreCase) &&
                                  string.Equals(x.User, s.User, StringComparison.OrdinalIgnoreCase))) { skipped++; continue; }
            loaded.Add(s);
        }
        if (!ConfirmImport(loaded, [], L.T("匯入遠端桌面檔"))) return;
        _servers.AddRange(loaded);
        added = loaded.Count;
        if (added > 0)
        {
            ServerStore.Save(_servers);
            RefreshServers();
            _ = CheckOnlineAsync();
        }
        MessageBox.Show(DialogOwner, L.F($"已加入 {added} 台遠端桌面伺服器") + (skipped > 0 ? L.F($"，略過 {skipped} 台已存在的") : "") +
                              (failed > 0 ? L.F($"，{failed} 個檔案讀不到主機") : "") + L.T("。\n\n密碼不會從 .rdp 檔匯入，第一次連線時需要再輸入。"),
                        L.T("匯入遠端桌面檔"), MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
