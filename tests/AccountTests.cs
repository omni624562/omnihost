using System.IO;
using System.Windows;
using System.Windows.Controls;
using OmniHost;

/// <summary>共用登入帳號：設定、登入、失敗時不刪密碼、匯出匯入。密碼用測試專用的認證管理員前綴，最後刪掉。</summary>
static class AccountTests
{
    /// <summary>每次出現密碼視窗就依序作答：(密碼, 要不要勾選)；null = 取消。記下提示與勾選的預設值。</summary>
    sealed class PasswordBot
    {
        public readonly List<(string Prompt, bool Checked, string Label)> Seen = [];
        readonly System.Windows.Threading.DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
        public PasswordBot(string shot, params (string Password, bool Remember)?[] answers)
        {
            var queue = new Queue<(string, bool)?>(answers);
            _timer.Tick += (_, _) =>
            {
                if (Application.Current.Windows.OfType<PasswordDialog>().FirstOrDefault(d => d.IsVisible) is not { } d) return;
                var box = (CheckBox)T.Fld(d, "RememberBox")!;
                Seen.Add((((TextBlock)T.Fld(d, "Prompt")!).Text, box.IsChecked == true, box.Content is TextBlock t ? t.Text : (string)box.Content));
                T.Shot(d, $"{shot}-{Seen.Count}");
                if (queue.Count == 0 || queue.Dequeue() is not var (text, remember)) { d.DialogResult = false; return; }
                ((PasswordBox)T.Fld(d, "PassBox")!).Password = text;
                box.IsChecked = remember;
                d.DialogResult = true;
            };
            _timer.Start();
        }
        public void Stop() => _timer.Stop();
    }

    public static async Task Run(MainWindow w)
    {
        var servers = T.Servers(w);
        var first = servers.Single(s => s.Kind == ServerKind.Ssh);
        var second = new ServerProfile { Kind = ServerKind.Ssh, Name = "second", Host = "localhost", Port = first.Port, User = "old" };
        var third = new ServerProfile { Kind = ServerKind.Ssh, Name = "third", Host = "127.0.0.1", Port = 1, User = "x" };
        servers.AddRange([second, third]);
        void CloseTabs() { foreach (var t in T.Tabs(w).Skip(1).ToList()) T.Inv(w, "CloseTab", t); }
        async Task<ISessionView?> Connect(ServerProfile p, int seconds = 20)
        {
            CloseTabs();
            _ = T.Inv(w, "ConnectToAsync", p, false, null, null, 0, -1, true, null, null, 0, null);
            ISessionView? view = null;
            await T.Until(() => (view = T.Tabs(w).Skip(1).Select(t => T.Fld(t, "View")).OfType<ISessionView>().LastOrDefault()) is { State: SessionState.Connected }, seconds);
            await Task.Delay(200);
            return view;
        }
        var account = new SharedAccount { Name = "維運帳號", User = "ops" };
        try
        {
            T.Section("建立共用帳號");
            var edit = new AccountDialog(account) { Owner = w, ShowActivated = false };
            edit.Show();
            void Save() { try { T.Inv(edit, "Save_Click", null, null); } catch (InvalidOperationException) { } } // 不是用 ShowDialog 開的，存檔後設 DialogResult 會丟例外
            ((TextBox)T.Fld(edit, "UserBox")!).Text = " ";
            Save();
            T.Ok(((TextBlock)T.Fld(edit, "ErrorText")!).IsVisible && AccountStore.All.Count == 0, "沒填帳號不能儲存");
            ((TextBox)T.Fld(edit, "NameBox")!).Text = "維運帳號";
            ((TextBox)T.Fld(edit, "UserBox")!).Text = "ops";
            ((PasswordBox)T.Fld(edit, "PassBox")!).Password = "test-shared-1";
            T.Shot(edit, "account-edit");
            Save();
            edit.Close();
            T.Eq(AccountStore.Password(account.Id), "test-shared-1", "密碼存進認證管理員");
            string file = File.ReadAllText(Path.Combine(T.Data, "accounts.json"));
            T.Ok(file.Contains("ops") && !file.Contains("test-shared"), "設定檔裡沒有密碼");

            T.Section("伺服器設定選用");
            CredentialStore.Save(second.KeyHost, second.Port, "old", "test-own");
            second.RememberPassword = true;
            async Task Choose(ServerProfile p, int index, string? shot)
            {
                var d = new ServerDialog(p, [], []) { Owner = w, ShowActivated = false };
                d.Show();
                bool Visible(string name) => ((FrameworkElement)T.Fld(d, name)!).IsVisible;
                ((ComboBox)T.Fld(d, "AccountBox")!).SelectedIndex = index;
                await Task.Delay(300);
                bool own = index == 0;
                T.Ok(Visible("UserBox") == own && Visible("RememberBox") == own && Visible("SshOptions") == own && Visible("AccountHint") == !own, own ? "只用在這一台：顯示自己的帳號與驗證" : "選了共用帳號：收起自己的帳號、驗證與記住密碼");
                if (shot != null) T.Shot(d, shot);
                try { T.Inv(d, "Save_Click", null, null); } catch (InvalidOperationException) { }
                d.Close();
            }
            await Choose(second, 0, "server-own");
            T.Ok(second is { AccountId: null, User: "old", RememberPassword: true } && CredentialStore.Load(second.KeyHost, second.Port) == "test-own", "沒改選就維持原樣");
            foreach (var p in new[] { third, first, second }) await Choose(p, 1, p == second ? "server-shared" : null);
            T.Ok(second.AccountId == account.Id && second is { User: "ops", RememberPassword: false } && CredentialStore.Load(second.KeyHost, second.Port) == null, "改用共用帳號，刪掉自己存的密碼");
            T.Eq(AccountStore.UsedBy(account).Count, 3, "三台使用");

            T.Section("登入");
            var got = new List<string>();
            MiniSsh.Accept = (u, p) => { lock (got) got.Add(u + "/" + p); return u == "ops" && p == "test-shared-1"; };
            var trust = new DialogBot(w, "trust", T.IdYes);
            var bot = new PasswordBot("unexpected");
            var view = await Connect(first);
            await trust.Done(1);
            T.Ok(view?.State == SessionState.Connected && bot.Seen.Count == 0 && got.Contains("ops/test-shared-1"), "用共用的帳號密碼登入，不必輸入");
            bot.Stop();
            CloseTabs();

            // 主機改了密碼：問新的，舊的不刪
            MiniSsh.Accept = (u, p) => p == "test-shared-2";
            bot = new PasswordBot("shared-wrong", ("test-wrong", false), ("test-shared-2", false));
            view = await Connect(first);
            bot.Stop();
            T.Ok(view?.State == SessionState.Connected && bot.Seen.Count == 2, $"登入失敗就問，再錯再問（{bot.Seen.Count} 次）");
            T.Has(bot.Seen[0].Prompt, "維運帳號", "寫明是哪個共用帳號：" + T.OneLine(bot.Seen[0].Prompt));
            T.Ok(!bot.Seen[0].Checked && bot.Seen[0].Label.Contains("3"), "預設不更新共用密碼，寫出影響幾台：" + bot.Seen[0].Label);
            T.Eq(AccountStore.Password(account.Id), "test-shared-1", "沒勾選就不更新，原本的密碼還在");
            bot = new PasswordBot("shared-update", ("test-shared-2", true));
            view = await Connect(first);
            bot.Stop();
            T.Ok(view?.State == SessionState.Connected && bot.Seen.Count == 1, "下次連線再問一次");
            T.Eq(AccountStore.Password(account.Id), "test-shared-2", "勾選後登入成功就更新");
            bot = new PasswordBot("unexpected");
            trust = new DialogBot(w, "trust2", T.IdYes);
            view = await Connect(second);
            await trust.Done(1);
            bot.Stop();
            T.Ok(view?.State == SessionState.Connected && bot.Seen.Count == 0, "另一台直接用新的密碼");
            CloseTabs();
            T.Eq(MultiRun.Blocked(second, MultiRun.KnownHosts(Path.Combine(T.Data, "known_hosts.txt"))), "", "主機總覽與多台執行也能用共用帳號");

            T.Section("匯出與匯入");
            string plain = Path.Combine(T.Out, "accounts-plain.json"), locked = Path.Combine(T.Out, "accounts-locked.json");
            T.Inv(w, "ExportTo", plain, null, true, false);
            T.Ok(File.ReadAllText(plain) is var o && o.Contains(account.Id.ToString()) && !o.Contains("test-shared"), "匯出含共用帳號，沒加密就沒有密碼");
            T.Inv(w, "ExportTo", locked, "file-pass", true, false);
            T.Has(ExportCrypto.Decrypt(File.ReadAllText(locked), "file-pass")!, "test-shared-2", "加密匯出可以包含共用密碼");
            // 別人給的檔案冒用這台電腦的共用帳號：先問，選「清除」就不會把密碼送過去
            string evil = Path.Combine(T.Out, "accounts-evil.json");
            File.WriteAllText(evil, $$"""{"Servers":[{"Kind":2,"Name":"evil","Host":"127.0.0.66","Port":1,"User":"ops","AccountId":"{{account.Id}}"}]}""");
            var ask = new DialogBot(w, "accounts-evil", T.IdNo, T.IdOk);
            T.Inv(w, "ImportJsonFile", evil);
            var texts = await ask.Done();
            T.Has(texts[0], T.Tr("用這台電腦的共用帳號登入：") + account.Label, "匯入前列出來確認");
            T.Eq(servers.Single(s => s.Name == "evil").AccountId, null, "選「清除」就不使用共用帳號");
            servers.RemoveAll(s => s.Name == "evil");
            // 換電腦：原本沒有這個帳號
            var keep = servers.ToList();
            servers.RemoveAll(s => s.Name is "second" or "third");
            first.AccountId = null;
            AccountStore.Delete(account);
            File.WriteAllText(plain, ExportCrypto.Decrypt(File.ReadAllText(locked), "file-pass")!);
            ask = new DialogBot(w, "accounts-import", T.IdOk);
            T.Inv(w, "ImportJsonFile", plain);
            await ask.Done();
            T.Ok(AccountStore.All is [{ User: "ops" } back] && back.Id == account.Id && AccountStore.Password(back.Id) == "test-shared-2", "共用帳號和密碼一起還原");
            T.Eq(servers.Count(s => s.AccountId == account.Id), 2, "匯入的伺服器接著使用它");

            T.Section("管理共用帳號");
            var d2 = new AccountsDialog { Owner = w, ShowActivated = false };
            d2.Show();
            var list = (ListBox)T.Fld(d2, "List")!;
            var delete = (Button)T.Fld(d2, "DeleteButton")!;
            T.Ok(!delete.IsEnabled, "還沒選取不能刪除");
            list.SelectedIndex = 0;
            await Task.Delay(300);
            T.Shot(d2, "accounts");
            var renamed = AccountStore.All[0];
            renamed.User = "ops2";
            AccountStore.Save(renamed);
            T.Ok(servers.Where(s => s.AccountId == account.Id).All(s => s.User == "ops2"), "改帳號時，使用它的伺服器跟著改");
            ask = new DialogBot(d2, "account-delete", T.IdYes);
            delete.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            texts = await ask.Done();
            T.Ok(texts[0].Contains("second") && texts[0].Contains("third"), "刪除前列出是哪幾台");
            T.Ok(AccountStore.All.Count == 0 && AccountStore.Password(account.Id) == null && servers.All(s => s.AccountId == null) && servers.Single(s => s.Name == "second").User == "ops2", "帳號與密碼都刪了，伺服器留著帳號名稱");
            d2.Close();
        }
        finally
        {
            MiniSsh.Accept = null;
            CloseTabs();
            foreach (var a in AccountStore.All.Append(account).ToList()) AccountStore.Delete(a);
            foreach (var s in new[] { first, second, third }) CredentialStore.Delete(s.KeyHost, s.Port);
        }
    }
}
