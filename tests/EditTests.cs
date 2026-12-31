using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using OmniHost;

/// <summary>SFTP 分頁會動到遠端檔案的功能：刪除、直接編輯後存回。用記憶體裡的測試伺服器。</summary>
static class EditTests
{
    static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);
    static string? Remote(string path) { lock (MiniSftp.Files) return MiniSftp.Files.TryGetValue(path, out var n) ? Encoding.UTF8.GetString(n.Data) : null; }

    public static async Task Run(MainWindow w)
    {
        var server = T.Servers(w).Single(s => s.Kind == ServerKind.Ssh);
        MiniSftp.Files["/home/keep.txt"] = new() { Data = Bytes("keep") };
        var trust = new DialogBot(w, "trust", T.IdYes);
        var view = await SftpTests.Open(w, server);
        await trust.Done(1);
        string local = Directory.CreateDirectory(Path.Combine(T.Out, "local")).FullName;
        await (Task)T.Inv(view, "ShowLocalAsync", local)!; // 截圖不拍使用者的資料夾
        await Compare(w, view, local);
        await DiffTests.Run(w, view, local);
        await FolderTests.Run(w, view, local);
        await (Task)T.Inv(view, "ShowLocalAsync", local)!;
        await (Task)T.Inv(view, "ShowRemoteAsync", "/home")!;
        await Tail(w, server, view);
        T.Section("傳到多台主機的選單");
        File.WriteAllText(Path.Combine(local, "one.txt"), "1");
        await (Task)T.Inv(view, "ShowLocalAsync", local)!;
        var mine = (ListView)T.Fld(view, "LocalList")!;
        mine.SelectedItem = mine.Items.Cast<FileItem>().Single(i => i.Name == "one.txt");
        _ = w.Dispatcher.BeginInvoke(() => T.Inv(view, "LocalUploadMany_Click", null, null));
        await T.Until(() => w.OwnedWindows.OfType<MultiRunDialog>().Any(d => d.IsLoaded), 5);
        var many = w.OwnedWindows.OfType<MultiRunDialog>().Single();
        T.Ok(((TextBox)T.Fld(many.View, "CommandBox")!).Text == "/home" && ((TextBlock)T.Fld(many.View, "FilesText")!).Text.Contains("one.txt"), "帶入選取的檔案和目前的遠端資料夾");
        many.Close();
        await Delete(w, view);
        await Edit(w, server, view, local);
    }

    static string Text(SftpView view) => ((TextBlock)T.Fld(view, "TransferText")!).Text;
    static ListView List(SftpView view) => (ListView)T.Fld(view, "RemoteList")!;
    static FileItem? Item(SftpView view, string name) => List(view).Items.Cast<FileItem>().SingleOrDefault(i => i.Name == name);
    static Task Show(SftpView view, string path) => (Task)T.Inv(view, "ShowRemoteAsync", path)!;

    static async Task Compare(MainWindow w, SftpView view, string root)
    {
        T.Section("比較兩邊的資料夾");
        string dir = Directory.CreateDirectory(Path.Combine(root, "site")).FullName;
        const uint day = 1_700_000_000;
        void Local(string name, int size, int later) { string f = Path.Combine(dir, name); File.WriteAllBytes(f, new byte[size]); File.SetLastWriteTimeUtc(f, DateTimeOffset.FromUnixTimeSeconds(day + later).UtcDateTime); }
        void Remote(string name, int size) => MiniSftp.Files["/site/" + name] = new() { Data = new byte[size], Time = day };
        MiniSftp.Files["/site"] = new() { Dir = true };
        MiniSftp.Files["/site/img"] = new() { Dir = true };
        Directory.CreateDirectory(Path.Combine(dir, "img"));
        Local("same.css", 10, 1); Remote("same.css", 10);
        Local("index.html", 20, 500); Remote("index.html", 15);
        Local("data.json", 20, -500); Remote("data.json", 15);
        Local("sent.js", 30, -500); Remote("sent.js", 30);
        Local("size.txt", 31, 0); Remote("size.txt", 30);
        Local("new.css", 5, 0);
        Remote("old.txt", 5);
        Local("secret.ini", 5, 0); Remote("secret.ini", 5);
        File.SetAttributes(Path.Combine(dir, "secret.ini"), FileAttributes.Hidden);
        Local(".env", 5, 0); Remote(".env", 5); // 遠端預設不列出「.」開頭的
        await (Task)T.Inv(view, "ShowLocalAsync", dir)!;
        await Show(view, "/site");
        var mine = (ListView)T.Fld(view, "LocalList")!;
        var toggle = (System.Windows.Controls.Primitives.ToggleButton)T.Fld(view, "CompareToggle")!;
        string Marks(ListView list) => string.Join(" ", list.Items.Cast<FileItem>().OrderBy(i => i.Name, StringComparer.Ordinal).Select(i => i.Name + "=" + i.Difference));
        string text() => ((TextBlock)T.Fld(view, "CompareText")!).Text;
        void Click(string name) => ((Button)T.Fld(view, name)!).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        T.Ok(mine.Items.Cast<FileItem>().All(i => i.DifferenceText == ""), "沒按「比較」時沒有標示");
        toggle.IsChecked = true;
        T.Eq(Marks(mine), ".env=Same data.json=Older img=Folder index.html=Newer new.css=Only same.css=Same sent.js=Time size.txt=Size", "本機這邊的標示");
        T.Eq(Marks(List(view)), "data.json=Newer img=Folder index.html=Older old.txt=Only same.css=Same secret.ini=None sent.js=Time size.txt=Size", "遠端這邊的標示；本機的隱藏檔不說成沒有");
        T.Eq(text(), T.Tr("{0} 項不同").Split("||")[^1].Replace("{0}", "5") + T.Tr("，") + T.Tr("{0} 項只有時間不同").Split("||")[0].Replace("{0}", "1"), "統計");
        await Task.Delay(300);
        T.Shot(w, "compare");
        Appearance.Set(new("dark"));
        await Task.Delay(300);
        T.Shot(w, "compare-dark");
        Appearance.Set(new());
        Click("PickUpload");
        T.Eq(string.Join(",", mine.SelectedItems.Cast<FileItem>().Select(i => i.Name).Order()), "index.html,new.css", "選取要上傳的：較新的和只有這邊的");
        Click("PickDownload");
        T.Ok(string.Join(",", List(view).SelectedItems.Cast<FileItem>().Select(i => i.Name).Order()) == "data.json,old.txt" && mine.SelectedItems.Count == 0, "選取要下載的，另一邊取消選取");
        var hide = (System.Windows.Controls.Primitives.ToggleButton)T.Fld(view, "OnlyDifferent")!;
        hide.IsChecked = true;
        T.Ok(!Marks(mine).Contains("same.css") && Marks(mine).Contains("sent.js") && Marks(mine).Contains("img"), "隱藏相同的：不確定的還看得到");
        hide.IsChecked = false;
        MiniSftp.Files["/site/new.css"] = new() { Data = new byte[5], Time = day };
        await Show(view, "/site");
        T.Has(Marks(mine), "new.css=Same", "遠端重新整理，本機的標示也更新");
        await (Task)T.Inv(view, "ShowLocalAsync", "")!;
        T.Ok(text() == T.Tr("請先在左邊打開要比較的資料夾") && List(view).Items.Cast<FileItem>().All(i => i.Difference == Difference.None), "左邊是磁碟清單時不比");
        await (Task)T.Inv(view, "ShowLocalAsync", dir)!;
        toggle.IsChecked = false;
        T.Ok(mine.Items.Cast<FileItem>().Concat(List(view).Items.Cast<FileItem>()).All(i => i.Difference == Difference.None), "關掉比較，標示消失");
        await (Task)T.Inv(view, "ShowLocalAsync", root)!;
        await Show(view, "/home");
    }

    static async Task Tail(MainWindow w, ServerProfile server, SftpView view)
    {
        T.Section("即時查看記錄檔");
        T.Eq(SshView.TailCommand("/var/log/it's $(reboot).log"), "tail -n 200 -F -- '/var/log/it'\\''s $(reboot).log'", "檔名包在引號裡，不會被當成指令");
        MiniSftp.Files["/home/app.log"] = new() { Data = Bytes("x") };
        MiniSftp.Files["/home/bad\rname"] = new() { Data = Bytes("x") };
        await Show(view, "/home");
        Visibility Offered(string name)
        {
            List(view).SelectedItem = Item(view, name);
            T.Inv(view, "RemoteMenu_Opened", null, null);
            return ((MenuItem)T.Fld(view, "RemoteMenuTail")!).Visibility;
        }
        MiniSftp.Files["/home/dir"] = new() { Dir = true };
        await Show(view, "/home");
        T.Ok(Offered("app.log") == Visibility.Visible && Offered("dir") == Visibility.Collapsed && Offered("bad\rname") == Visibility.Collapsed, "只有檔案能看；檔名有控制字元的不行");
        MiniSftp.Files.Remove("/home/bad\rname");
        MiniSftp.Files.Remove("/home/dir");

        server.StartupCommand = "cd /srv";
        server.KeepSession = true;
        async Task<object> Opened(Action open)
        {
            lock (MiniSsh.Typed) MiniSsh.Typed.Clear();
            open();
            object? Found() => T.Tabs(w).SingleOrDefault(t => T.Fld(t, "View") is SshView { State: SessionState.Connected });
            await T.Until(() => Found() != null && MiniSsh.TypedText.EndsWith('\r'), 20);
            await Task.Delay(300);
            return Found()!;
        }
        List(view).SelectedItem = Item(view, "app.log");
        var tab = await Opened(() => T.Inv(view, "RemoteTail_Click", null, null));
        T.Eq(MiniSsh.TypedText, "tail -n 200 -F -- '/home/app.log'\r", "開一個終端機分頁直接執行，不跑登入後的指令、不進 tmux");
        T.Eq(((TextBlock)T.Fld(tab, "Title")!).Text, "app.log · " + server.DisplayName, "分頁名稱寫出檔名");
        T.Ok(T.Tabs(w).IndexOf(tab) == T.Tabs(w).FindIndex(t => T.Fld(t, "View") == view) + 1, "放在檔案分頁旁邊");
        T.Shot(w, "tail");
        tab = await Opened(() => T.Inv(w, "ReconnectTab", tab));
        T.Eq(MiniSsh.TypedText, "tail -n 200 -F -- '/home/app.log'\r", "重新連線後繼續看同一個檔案");
        T.Ok(T.Inv(w, "OpenTerminal", server) == null, "不當成這台的終端機：按磚會另外開");
        server.StartupCommand = "";
        server.KeepSession = false;
        _ = T.Inv(w, "ConnectToAsync", server, false, null, "x", 0, -1, true, null, null, 0, null);
        await T.Until(() => T.Tabs(w).Count(t => T.Fld(t, "View") is SshView { State: SessionState.Connected }) == 2, 20);
        T.Eq(((TextBlock)T.Fld(T.Tabs(w)[^1], "Title")!).Text, server.DisplayName, "另外開的終端機還是第一個，沒有編號");
        T.Inv(w, "CloseTab", T.Tabs(w)[^1]);
        T.Inv(w, "CloseTab", tab);
        T.Inv(w, "SelectTab", T.Tabs(w).Single(t => T.Fld(t, "View") == view));
    }

    static async Task Delete(MainWindow w, SftpView view)
    {
        T.Section("刪除遠端項目");
        foreach (string dir in new[] { "/home/old", "/home/old/sub", "/home/old-2" }) MiniSftp.Files[dir] = new() { Dir = true };
        foreach (string file in new[] { "/home/a.txt", "/home/old/1.txt", "/home/old/sub/2.txt", "/home/old/.hidden", "/home/old-2/3.txt" }) MiniSftp.Files[file] = new() { Data = Bytes("x") };
        await Show(view, "/home");
        async Task<string> Pick(int answer, params string[] names)
        {
            List(view).SelectedItems.Clear();
            foreach (string name in names) List(view).SelectedItems.Add(Item(view, name));
            var bot = new DialogBot(w, "delete", answer);
            T.Inv(view, "RemoteDelete_Click", null, null);
            string text = (await bot.Done()).FirstOrDefault() ?? "";
            await T.Until(() => !view.Transferring, 10);
            await Task.Delay(300);
            return text;
        }
        string before = string.Join(",", MiniSftp.Files.Keys);
        string ask = await Pick(T.IdCancel, "old", "a.txt");
        T.Ok(ask.Contains("/home") && ask.Contains(T.Tr("，資料夾會連同裡面的內容一起刪除。")), "刪除前先確認：" + T.OneLine(ask));
        T.Eq(string.Join(",", MiniSftp.Files.Keys), before, "按取消就不刪");

        ask = await Pick(T.IdYes, "a.txt");
        T.Lacks(ask, T.Tr("，資料夾會連同裡面的內容一起刪除。"), "只選檔案時不提資料夾");
        T.Ok(Remote("/home/a.txt") == null && Item(view, "a.txt") == null && Item(view, "old") != null, "刪掉檔案，清單也更新：" + Text(view));

        await Pick(T.IdYes, "old");
        T.Ok(!MiniSftp.Files.Keys.Any(k => k == "/home/old" || k.StartsWith("/home/old/")), "刪掉資料夾和裡面的內容，包含隱藏檔與子資料夾");
        T.Ok(Remote("/home/old-2/3.txt") == "x" && Remote("/home/keep.txt") == "keep", "名稱相近的資料夾和其他檔案不動");

        // 有一項刪不掉：寫出是哪一個，不說成完成
        MiniSftp.Files["/home/locked.txt"] = new() { Data = Bytes("x") };
        MiniSftp.Locked = "/home/locked.txt";
        await Show(view, "/home");
        await Pick(T.IdYes, "locked.txt");
        T.Ok(Text(view).Contains("locked.txt") && Remote("/home/locked.txt") != null && Item(view, "locked.txt") != null, "刪不掉時寫出是哪個檔案：" + Text(view));
        MiniSftp.Locked = "";
    }

    static async Task Edit(MainWindow w, ServerProfile server, SftpView view, string local)
    {
        T.Section("編輯遠端檔案後存回");
        EditorStore.Save(Environment.ProcessPath!); // 假的編輯程式：測試程式自己，參數不對會馬上結束，不開視窗
        const string path = "/home/app.conf";
        MiniSftp.Files[path] = new() { Data = Bytes("a=1\n") };
        MiniSftp.Files["/home/photo.bin"] = new() { Data = [1, 0, 2, 0] };
        await Show(view, "/home");
        Task Open(string name) => (Task)T.Inv(view, "EditAsync", Item(view, name)!)!;
        RemoteEdit Now() => RemoteEdits.Find(view.ServerKey, path)!;
        // 存檔後每秒檢查一次、連續兩次相同才存回
        async Task Save(string text) { await File.WriteAllTextAsync(Now().LocalPath, text); }
        Task<bool> Sent(string text) => T.Until(() => Remote(path) == text && !Now().Busy, 10);

        await Open("photo.bin");
        T.Ok(RemoteEdits.Find(view.ServerKey, "/home/photo.bin") == null, "不是文字檔就不開啟：" + Text(view));
        await Open("app.conf");
        T.Ok(Now() is { } e && File.ReadAllText(e.LocalPath) == "a=1\n" && Path.GetFileName(e.LocalPath) == "app.conf", "下載到暫存資料夾，檔名不變");
        T.Eq(Item(view, "app.conf")!.EditText, T.Tr("編輯中"), "清單標出編輯中");
        string temp = Path.GetDirectoryName(Now().LocalPath)!;

        await Save("a=2\n");
        T.Ok(await Sent("a=2\n"), "存檔後自動存回伺服器：" + Text(view));
        T.Ok(!Now().HasUnsent() && Item(view, "app.conf")!.EditText == T.Tr("編輯中"), "存回後沒有「未存回」");
        await Task.Delay(200);
        T.Shot(w, "sftp-edit");
        await Save("");
        T.Ok(await Sent(""), "清空的檔案也會存回");
        await Save("a=2\n");
        await Sent("a=2\n");

        // 編輯時，伺服器上的檔案被別人改過
        void Other() { lock (MiniSftp.Files) MiniSftp.Files[path] = new() { Data = Bytes("other"), Time = 1_700_009_999 }; }
        Other();
        var bot = new DialogBot(w, "edit-conflict", T.IdCancel);
        await Save("a=3\n");
        var texts = await bot.Done(10);
        T.Ok(texts.Count == 1 && texts[0].Contains("app.conf") && Remote(path) == "other", "伺服器上的檔案被改過：先問，按取消就不蓋掉");
        T.Ok(Now().HasUnsent() && Item(view, "app.conf")!.EditText == T.Tr("未存回") && File.ReadAllText(Now().LocalPath) == "a=3\n", "修改還在這台電腦上，標出「未存回」");
        bot = new DialogBot(w, "edit-overwrite", T.IdYes);
        await Save("a=33\n");
        await bot.Done(10);
        T.Ok(await Sent("a=33\n"), "選「用我的版本覆寫」才蓋掉");

        lock (MiniSftp.Files) MiniSftp.Files.Remove(path);
        bot = new DialogBot(w, "edit-missing", T.IdYes);
        await Save("a=4\n");
        await bot.Done(10);
        T.Ok(await Sent("a=4\n"), "伺服器上的檔案不見了：同意後重新建立");

        // 存到一半失敗（遠端已經清空），把內容改回原樣再存：還是要存回去
        MiniSftp.Full = path;
        bot = new DialogBot(w, "edit-full", T.IdOk);
        await Save("a=5\n");
        await bot.Done(10);
        MiniSftp.Full = "";
        T.Ok(Remote(path) == "" && Now().HasUnsent(), "（準備）存到一半失敗，遠端的檔案變成空的");
        bot = new DialogBot(w, "edit-full-2", T.IdYes);
        await Save("a=4\n");
        T.Ok(Now().HasUnsent(), "改回原樣也不算和伺服器一致");
        T.Ok(await Sent("a=4\n"), "再存檔就把好的內容存回去");
        await bot.Done();

        // 分頁關掉時存檔：先提醒，重新連線後自動存回
        T.Inv(w, "CloseTab", T.Tabs(w).Single(t => T.Fld(t, "View") == view));
        bot = new DialogBot(w, "edit-offline", T.IdOk);
        await Save("a=55\n");
        texts = await bot.Done(10);
        T.Ok(texts.Count == 1 && texts[0].Contains("app.conf") && Remote(path) == "a=4\n", "檔案分頁沒有連線時存檔：提醒還沒存回");
        view = await SftpTests.Open(w, server);
        await (Task)T.Inv(view, "ShowLocalAsync", local)!;
        T.Ok(await Sent("a=55\n"), "重新連線後自動存回");

        // 結束編輯：有沒存回的修改要先問
        Other();
        bot = new DialogBot(w, "edit-conflict-2", T.IdCancel);
        await Save("a=6\n");
        await bot.Done(10);
        List(view).SelectedItem = Item(view, "app.conf");
        bot = new DialogBot(w, "edit-end", T.IdCancel);
        T.Inv(view, "RemoteEndEdit_Click", null, null);
        await bot.Done();
        T.Ok(Now() != null && File.Exists(Now().LocalPath), "有修改沒存回時先問，按取消就繼續編輯");
        string mine = Now().LocalPath, extra = Path.Combine(temp, "copy.conf");
        File.WriteAllText(extra, "save as");
        bot = new DialogBot(w, "edit-end-2", T.IdYes);
        T.Inv(view, "RemoteEndEdit_Click", null, null);
        await bot.Done();
        T.Ok(Now() == null && !File.Exists(mine) && Remote(path) == "other", "放棄修改：刪掉暫存檔，伺服器上的檔案不動");
        T.Ok(File.Exists(extra), "用編輯程式另存在同一個資料夾的檔案留著");
        T.Eq(Item(view, "app.conf")!.EditText, "", "清單不再標示");
        T.Inv(w, "CloseTab", T.Tabs(w).Single(t => T.Fld(t, "View") == view));
        bot = new DialogBot(w, "edit-close", T.IdCancel);
        w.Close();
        texts = await bot.Done(1);
        T.Ok(w.IsVisible && texts.Count == 1 && texts[0].Contains(extra), "關閉 OmniHost 時列出這個檔案：" + T.OneLine(texts.FirstOrDefault() ?? ""));
        RemoteEdits.CleanUp();
        T.Ok(File.Exists(extra), "關閉後還在");
        File.Delete(extra);
        RemoteEdits.CleanUp();
        T.Ok(!Directory.Exists(temp), "沒有東西要留時整個清掉");
    }
}
