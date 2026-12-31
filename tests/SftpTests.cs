using System.IO;
using System.Windows;
using System.Windows.Controls;
using OmniHost;

/// <summary>SFTP 分頁：上傳下載中斷後接續、修改權限。用記憶體裡的測試伺服器。</summary>
static class SftpTests
{
    const int MB = 1024 * 1024;

    internal static async Task<SftpView> Open(MainWindow w, ServerProfile server)
    {
        var before = T.Tabs(w).Select(t => T.Fld(t, "View")).ToList();
        _ = T.Inv(w, "ConnectToAsync", server, true, null, "x", 0, -1, true, null, null, 0, null);
        SftpView? view = null;
        await T.Until(() => (view = T.Tabs(w).Select(t => T.Fld(t, "View")).Except(before).OfType<SftpView>().FirstOrDefault()) is { State: SessionState.Connected } v &&
            (string)T.Fld(v, "_remotePath")! == "/home", 30);
        await Task.Delay(300);
        return view!;
    }

    static async Task Lists(MainWindow w, SftpView view)
    {
        T.Section("排序、篩選與常用路徑");
        void Add(string name, int size, uint day) => MiniSftp.Files["/logs/" + name] = new() { Data = new byte[size], Time = 1_700_000_000 + day * 86400 };
        MiniSftp.Files["/logs"] = new() { Dir = true };
        MiniSftp.Files["/logs/z_dir"] = new() { Dir = true };
        Add("b.log", 10, 3); Add("a.log", 300, 1); Add("C.txt", 20, 2); Add(".hidden.log", 1, 9);
        await (Task)T.Inv(view, "ShowLocalAsync", Path.Combine(T.Out, "from"))!; // 截圖不拍使用者的資料夾
        await (Task)T.Inv(view, "ShowRemoteAsync", "/logs")!;
        var list = (ListView)T.Fld(view, "RemoteList")!;
        var header = (Grid)T.Fld(view, "RemoteHeader")!;
        var filter = (TextBox)T.Fld(view, "RemoteFilter")!;
        string Names() => string.Join(",", list.Items.Cast<FileItem>().Select(i => i.Name));
        void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        void Sort(int column) => Click((Button)header.Children[column]);
        T.Eq(Names(), "z_dir,a.log,b.log,C.txt", "預設依名稱，資料夾在前");
        Sort(1);
        T.Eq(Names(), "z_dir,a.log,C.txt,b.log", "按「大小」：最大的在前，資料夾還是在前");
        T.Eq((string)((Button)header.Children[1]).Content, T.Tr("大小") + " ↓", "標題有箭頭");
        Sort(1);
        T.Eq(Names(), "z_dir,b.log,C.txt,a.log", "再按一次反向");
        Sort(2);
        T.Eq(Names(), "z_dir,b.log,C.txt,a.log", "按「修改時間」：最新的在前");
        list.SelectAll();
        filter.Text = "LOG";
        T.Eq(Names(), "b.log,a.log", "篩選不分大小寫，隱藏檔不會跑出來");
        T.Eq(list.SelectedItems.Count, 2, "被篩掉的不再是選取狀態");
        await (Task)T.Inv(view, "ShowRemoteAsync", "/logs")!;
        T.Eq(Names(), "b.log,a.log", "重新整理後排序和篩選都還在");
        await Task.Delay(200);
        T.Shot(w, "sftp-filter");
        filter.Text = "nothing";
        T.Ok(((TextBlock)T.Fld(view, "RemoteNoMatch")!).IsVisible, "沒有符合的有說明");
        await (Task)T.Inv(view, "ShowRemoteAsync", "/logs/z_dir")!;
        T.Ok(filter.Text == "" && !((TextBlock)T.Fld(view, "RemoteNoMatch")!).IsVisible, "換資料夾就清掉篩選");

        var button = (Button)T.Fld(view, "PlacesButton")!;
        List<MenuItem> Menu() { Click(button); return [.. button.ContextMenu!.Items.OfType<MenuItem>()]; }
        string Text(MenuItem m) => m.Header switch { TextBlock t => t.Text, StackPanel p => string.Join("|", p.Children.OfType<TextBlock>().Select(t => t.Text)), var h => (string)h };
        void Pick(string text) { Menu().Single(m => Text(m) == T.Tr(text)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); button.ContextMenu!.IsOpen = false; }
        Pick("加入目前的資料夾");
        await (Task)T.Inv(view, "ShowRemoteAsync", "/logs")!;
        Pick("加入目前的資料夾");
        T.Eq(string.Join(",", view.Profile.RemotePlaces), "/logs/z_dir,/logs", "加入兩個常用路徑");
        T.Has(File.ReadAllText(Path.Combine(T.Data, "servers.json")), "/logs/z_dir", "存進伺服器清單");
        var menu = Menu();
        T.Ok(menu.Count == 7 && menu[4].IsChecked && !menu[0].IsEnabled && Text(menu[5]) == T.Tr("移除目前的資料夾"), "目前的資料夾打勾，可以移除");
        await Task.Delay(400);
        T.Shot(((System.Windows.Interop.HwndSource)PresentationSource.FromVisual(button.ContextMenu!)!).Handle, "places-menu");
        button.ContextMenu!.IsOpen = false;
        Pick("/logs/z_dir");
        await T.Until(() => (string)T.Fld(view, "_remotePath")! == "/logs/z_dir");
        T.Eq((string)T.Fld(view, "_remotePath")!, "/logs/z_dir", "按一下就切換過去");
        Pick("移除目前的資料夾");
        T.Eq(string.Join(",", view.Profile.RemotePlaces), "/logs", "移除");

        // 左右資料夾
        string left = Path.Combine(T.Out, "from"), other = Directory.CreateDirectory(Path.Combine(T.Out, "local")).FullName;
        async Task Remember(string name)
        {
            var click = w.Dispatcher.InvokeAsync(() => Pick("記住目前左右兩邊…"));
            NameDialog? d = null;
            await T.Until(() => (d = Application.Current.Windows.OfType<NameDialog>().FirstOrDefault(x => x.IsLoaded)) != null, 5);
            await Task.Delay(300);
            if (name.Length > 3) T.Shot(d!, "pair-name");
            ((TextBox)T.Fld(d!, "NameBox")!).Text = name;
            T.Inv(d!, "Ok_Click", null, null);
            await click;
        }
        await (Task)T.Inv(view, "ShowRemoteAsync", "/logs")!;
        await Remember("官網 logs");
        await (Task)T.Inv(view, "ShowLocalAsync", other)!;
        await (Task)T.Inv(view, "ShowRemoteAsync", "/logs/z_dir")!;
        await Remember("B");
        T.Ok(view.Profile.FolderPairs is [{ Name: "官網 logs", Right: "/logs", Side: null } first, { Name: "B" }] && first.Left == left, "記住兩組左右資料夾");
        T.Has(File.ReadAllText(Path.Combine(T.Data, "servers.json")), "FolderPairs", "左右資料夾存進伺服器清單");
        menu = Menu();
        T.Ok(Text(menu[1]).StartsWith("官網 logs|") && Text(menu[1]).EndsWith("　↔　/logs") && (string)menu[1].ToolTip == left + "　↔　/logs" && !menu[1].IsChecked && menu[2].IsChecked, "選單列出名稱和兩邊的資料夾，目前這組打勾");
        await Task.Delay(400);
        T.Shot(((System.Windows.Interop.HwndSource)PresentationSource.FromVisual(button.ContextMenu!)!).Handle, "pairs-menu");
        menu[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        button.ContextMenu!.IsOpen = false;
        T.Ok(await T.Until(() => (string)T.Fld(view, "_remotePath")! == "/logs" && (string)T.Fld(view, "_localPath")! == left, 10), "按一下兩邊一起切過去");
        T.Ok(!Menu().Any(m => Text(m) == T.Tr("記住目前左右兩邊…")), "已經記住的這組不能再記一次");
        button.ContextMenu!.IsOpen = false;
        Pick("移除目前這組");
        T.Eq(view.Profile.FolderPairs!.Single().Name, "B", "移除目前這組，另一組還在");
        view.Profile.FolderPairs!.Insert(0, new("不見了", Path.Combine(T.Out, "no-such-folder"), "/logs/z_dir"));
        var no = new DialogBot(w, "pair-missing", T.IdNo);
        await (Task)T.Inv(view, "OpenPairAsync", view.Profile.FolderPairs[0])!;
        await no.Done(1);
        T.Ok(((TextBlock)T.Fld(view, "TransferText")!).Text.Contains("no-such-folder") && (string)T.Fld(view, "_remotePath")! == "/logs" && view.Profile.FolderPairs.Count == 2, "這台電腦沒有那個資料夾：說明原因，兩邊都不動，選否就留著");
        view.Profile.FolderPairs[0] = view.Profile.FolderPairs[0] with { Side = Guid.NewGuid() };
        var yes = new DialogBot(w, "pair-no-host", T.IdYes);
        await (Task)T.Inv(view, "OpenPairAsync", view.Profile.FolderPairs[0])!;
        await yes.Done(1);
        T.Eq(((TextBlock)T.Fld(view, "TransferText")!).Text, T.Tr("「{0}」左邊的主機已經不在清單裡").Replace("{0}", "不見了"), "左邊的主機已經刪除：說明原因");
        T.Eq(view.Profile.FolderPairs!.Single().Name, "B", "選是就移除");
        T.Inv(view, "SavePairs", new List<ServerProfile.FolderPair>());
        T.Ok(view.Profile.FolderPairs == null, "全部移除後不留空的設定");
        await (Task)T.Inv(view, "ShowLocalAsync", left)!;
        await (Task)T.Inv(view, "ShowRemoteAsync", "/logs/z_dir")!;
        var edit = new LinesDialog("places", "hint", ["/logs"]) { Owner = w, ShowActivated = false };
        edit.Show();
        ((TextBox)T.Fld(edit, "Box")!).Text = "/a\r\n\r\n/b";
        T.Ok(string.Join(",", edit.Lines) == "/a,/b" , "管理視窗一行一個");
        edit.Close();
    }

    public static async Task Run(MainWindow w)
    {
        var server = T.Servers(w).Single(s => s.Kind == ServerKind.Ssh);
        var bot = new DialogBot(w, "trust", T.IdYes);
        var view = await Open(w, server);
        await bot.Done(1);
        string local = Directory.CreateDirectory(Path.Combine(T.Out, "local")).FullName, from = Directory.CreateDirectory(Path.Combine(T.Out, "from")).FullName;
        byte[] big = new byte[14 * MB], small = new byte[3000];
        new Random(1).NextBytes(big);
        new Random(2).NextBytes(small);
        string Text() => ((TextBlock)T.Fld(view, "TransferText")!).Text;
        Button Resume() => (Button)T.Fld(view, "ResumeButton")!;
        Task Transfer(string name, params object?[] args) => (Task)T.Inv(view, name, args)!;
        async Task Idle() { await T.Until(() => !view.Transferring, 40); await Task.Delay(300); }
        void Click() => Resume().RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

        T.Section("下載中斷後接續");
        MiniSftp.Files["/home/a.bin"] = new() { Data = small };
        MiniSftp.Files["/home/big.bin"] = new() { Data = big, Time = 1_600_000_123 };
        await (Task)T.Inv(view, "ShowRemoteAsync", "/home")!;
        await (Task)T.Inv(view, "ShowLocalAsync", local)!;
        List<FileItem> Items(params string[] names) => ((List<FileItem>)T.Fld(view, "_remoteItems")!).Where(i => names.Contains(i.Name)).ToList();
        File.WriteAllText(Path.Combine(local, "keep.txt"), "x");
        MiniSftp.DropAfter = 6 * MB;
        await Transfer("DownloadAsync", Items("a.bin", "big.bin"));
        await T.Until(() => view.State == SessionState.Ended, 20);
        T.Eq(view.State, SessionState.Ended, "下載到一半斷線");
        T.Ok(File.Exists(Path.Combine(local, "a.bin")) && !File.Exists(Path.Combine(local, "big.bin")) && File.Exists(Path.Combine(local, "big.bin.part")), "完成的已存好，做到一半的留著暫存檔");
        long have = new FileInfo(Path.Combine(local, "big.bin.part")).Length;
        T.Log($"  已下載 {have} 位元組");
        T.Inv(w, "CloseTab", T.Tabs(w)[^1]);
        view = await Open(w, server);
        T.Ok(Resume().Visibility == Visibility.Visible && Text() == T.Tr("上次下載到 {0} 沒有完成").Replace("{0}", local), "重新連線後可以接續：" + Text());
        await (Task)T.Inv(view, "ShowLocalAsync", local)!; // 截圖不拍使用者的資料夾
        await Task.Delay(200);
        T.Shot(w, "sftp-resume");
        MiniSftp.ReadBytes = 0;
        Click();
        await Idle();
        T.Ok(File.ReadAllBytes(Path.Combine(local, "big.bin")).AsSpan().SequenceEqual(big) && !File.Exists(Path.Combine(local, "big.bin.part")), "接續後內容正確，暫存檔不見了");
        long Seconds(string file) => new DateTimeOffset(File.GetLastWriteTimeUtc(file)).ToUnixTimeSeconds();
        T.Ok(Seconds(Path.Combine(local, "a.bin")) == 1_700_000_000 && Seconds(Path.Combine(local, "big.bin")) == 1_600_000_123, "下載和接續後，修改時間和遠端一樣");
        T.Ok(new[] { "a.bin", "big.bin" }.All(n => File.ReadAllText(Path.Combine(local, n) + ":Zone.Identifier").Contains("ZoneId=3")), "下載的檔案標上「來自網路」");
        T.Ok(have > MB && MiniSftp.ReadBytes <= big.Length - have + MB, $"只下載剩下的部分（{MiniSftp.ReadBytes} 位元組）");
        T.Eq(Resume().Visibility, Visibility.Collapsed, "完成後按鈕收起來");

        T.Section("接續前，遠端的檔案換成大小相同的另一份");
        byte[] other = new byte[big.Length];
        new Random(3).NextBytes(other);
        File.Delete(Path.Combine(local, "big.bin"));
        MiniSftp.DropAfter = 6 * MB;
        await Transfer("DownloadAsync", Items("big.bin"));
        await T.Until(() => view.State == SessionState.Ended, 20);
        MiniSftp.Files["/home/big.bin"] = new() { Data = other, Time = 1_600_000_999 };
        T.Inv(w, "CloseTab", T.Tabs(w)[^1]);
        view = await Open(w, server);
        await (Task)T.Inv(view, "ShowLocalAsync", local)!;
        Click();
        await Idle();
        T.Ok(File.ReadAllBytes(Path.Combine(local, "big.bin")).AsSpan().SequenceEqual(other), "從頭下載，不會把新舊內容接在一起：" + Text());
        T.Ok(!File.Exists(Path.Combine(local, "big.bin.part")), "暫存檔不見了");
        MiniSftp.Files["/home/big.bin"] = new() { Data = big, Time = 1_600_000_123 };

        T.Section("下載時名稱重複");
        MiniSftp.Files["/home/dup"] = new() { Dir = true };
        foreach (string name in new[] { "Makefile", "makefile", "B.part", "b", "mine" }) MiniSftp.Files["/home/dup/" + name] = new() { Data = System.Text.Encoding.UTF8.GetBytes(name) };
        string dup = Directory.CreateDirectory(Path.Combine(local, "dup")).FullName;
        File.WriteAllText(Path.Combine(dup, "mine.part"), "user");
        await (Task)T.Inv(view, "ShowRemoteAsync", "/home")!;
        var over = new DialogBot(w, "dup-over", T.IdYes);
        await Transfer("DownloadAsync", Items("dup"));
        await over.Done(1);
        await Idle();
        string Got(string name) => File.Exists(Path.Combine(dup, name)) ? File.ReadAllText(Path.Combine(dup, name)) : "";
        T.Ok(Got("Makefile") == "Makefile" && Got("makefile (2)") == "makefile", "只差大小寫的兩個檔案都在：" + string.Join("、", Directory.GetFiles(dup).Select(Path.GetFileName)));
        T.Ok(Got("B.part") == "B.part" && Got("b") == "b", "名稱剛好是暫存檔的檔案沒有被蓋掉");
        T.Ok(Got("mine.part") == "user" && Got("mine") == "mine", "使用者自己的 .part 檔沒有被動到");
        T.Has(Text(), T.Tr("；{0} 個檔案的名稱重複，已在名稱後面加上編號").Split("||")[0].Replace("{0}", "1"), "說明改了名稱");
        foreach (string k in MiniSftp.Files.Keys.Where(k => k.StartsWith("/home/dup")).ToList()) MiniSftp.Files.Remove(k);
        await (Task)T.Inv(view, "ShowRemoteAsync", "/home")!;

        T.Section("上傳中斷後接續");
        string folder = Directory.CreateDirectory(Path.Combine(from, "site")).FullName;
        File.WriteAllBytes(Path.Combine(folder, "a.txt"), small);
        File.WriteAllBytes(Path.Combine(folder, "b.iso"), big);
        File.SetLastWriteTimeUtc(Path.Combine(folder, "a.txt"), DateTimeOffset.FromUnixTimeSeconds(1_500_000_001).UtcDateTime);
        File.SetLastWriteTimeUtc(Path.Combine(folder, "b.iso"), DateTimeOffset.FromUnixTimeSeconds(1_500_000_002).UtcDateTime);
        MiniSftp.DropAfter = 8 * MB;
        await Transfer("UploadAsync", new List<string> { folder });
        await T.Until(() => view.State == SessionState.Ended, 20);
        int sent = MiniSftp.Files["/home/site/b.iso"].Data.Length;
        T.Ok(sent > 5 * MB && sent < big.Length, $"上傳到一半斷線（{sent} 位元組）");
        T.Inv(w, "CloseTab", T.Tabs(w)[^1]);
        view = await Open(w, server);
        MiniSftp.Written = 0;
        Click();
        await Idle();
        T.Ok(MiniSftp.Files["/home/site/b.iso"].Data.AsSpan().SequenceEqual(big) && MiniSftp.Files["/home/site/a.txt"].Data.AsSpan().SequenceEqual(small), "接續後內容正確：" + Text());
        T.Eq(MiniSftp.Written, (long)(big.Length - (sent - 4 * MB)), "只傳剩下的部分，加上往回重傳的 4 MB");

        T.Ok(MiniSftp.Files["/home/site/a.txt"].Time == 1_500_000_001 && MiniSftp.Files["/home/site/b.iso"].Time == 1_500_000_002, "上傳和接續後，修改時間和本機一樣");

        // 取消後，遠端的檔案被別人換掉：內容接不起來就從頭傳
        string iso = Path.Combine(folder, "b.iso");
        MiniSftp.Files.Remove("/home/b.iso");
        MiniSftp.DropAfter = -1;
        MiniSftp.Hold = true;
        var upload = Transfer("UploadAsync", new List<string> { iso });
        await T.Until(() => MiniSftp.Files.TryGetValue("/home/b.iso", out var n) && n.Data.Length > 5 * MB, 20);
        T.Inv(view, "CancelTransfer_Click", null, null);
        MiniSftp.Hold = false;
        await upload;
        await Idle();
        T.Ok(Resume().Visibility == Visibility.Visible, "取消後也可以接續：" + Text());
        MiniSftp.Files["/home/b.iso"].Data = new byte[6 * MB];
        MiniSftp.Written = 0;
        Click();
        await Idle();
        T.Ok(MiniSftp.Files["/home/b.iso"].Data.AsSpan().SequenceEqual(big) && MiniSftp.Written == big.Length, "遠端的內容接不起來時從頭傳");

        MiniSftp.FixedTime = true;
        await Transfer("UploadAsync", new List<string> { Path.Combine(from, "site", "a.txt") });
        await Idle();
        MiniSftp.FixedTime = false;
        T.Ok(MiniSftp.Files["/home/a.txt"].Data.AsSpan().SequenceEqual(small) && Resume().Visibility == Visibility.Collapsed && MiniSftp.Files["/home/a.txt"].Time > 1_700_000_000, "主機不讓改時間：檔案照樣傳好，不算失敗：" + Text());

        await Lists(w, view);

        T.Section("遠端檔案的權限");
        MiniSftp.Files["/home/a.bin"].Mode = Convert.ToInt32("4755", 8);
        await (Task)T.Inv(view, "ShowRemoteAsync", "/home")!;
        T.Eq(Items("a.bin")[0].Mode, Convert.ToInt32("4755", 8), "讀得到目前的權限（含 setuid）");
        T.Eq(Items("big.bin")[0].Mode, Convert.ToInt32("644", 8), "一般檔案");
        var d = new ModeDialog("a.bin", [Convert.ToInt32("4755", 8)], false) { Owner = w, ShowActivated = false };
        d.Show();
        var boxes = (CheckBox[])T.Fld(d, "_boxes")!;
        var number = (TextBox)T.Fld(d, "NumberBox")!;
        T.Eq(string.Concat(boxes.Select(b => b.IsChecked == true ? 1 : 0)) + number.Text, "1111011014755", "勾選與數字一致");
        boxes[8].IsChecked = false;
        boxes[8].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        T.Ok(number.Text == "4754" && d.Mode == Convert.ToInt32("4754", 8), "改勾選，數字跟著變，setuid 保留");
        number.Text = "640";
        T.Eq(string.Concat(boxes.Select(b => b.IsChecked == true ? 1 : 0)), "110100000", "改數字，勾選跟著變");
        number.Text = "689";
        T.Ok(!((Button)T.Fld(d, "OkButton")!).IsEnabled, "不對的數字不能按確定");
        number.Text = "640";
        await Task.Delay(200);
        T.Shot(d, "mode");
        d.Close();
        var two = new ModeDialog("x", [Convert.ToInt32("755", 8), Convert.ToInt32("644", 8)], true) { Owner = w, ShowActivated = false };
        two.Show();
        T.Shot(two, "mode-many");
        two.Close();
        await (Task)T.Inv(view, "SetModeAsync", Items("a.bin", "big.bin"), Convert.ToInt32("600", 8))!;
        T.Ok(MiniSftp.Files["/home/a.bin"].Mode == Convert.ToInt32("600", 8) && MiniSftp.Files["/home/big.bin"].Mode == Convert.ToInt32("600", 8), "兩個檔案都改了：" + Text());
        await (Task)T.Inv(view, "SetModeAsync", Items("a.bin"), Convert.ToInt32("1777", 8))!;
        T.Eq(MiniSftp.Files["/home/a.bin"].Mode, Convert.ToInt32("1777", 8), "四位數的權限");
        T.Inv(w, "CloseTab", T.Tabs(w)[^1]);
    }

    /// <summary>兩台主機之間傳檔。測試伺服器的檔案是共用的，所以左右看到的是同一份：剛好也能測「其實是同一台」。</summary>
    public static async Task RunRelay(MainWindow w)
    {
        var server = T.Servers(w).Single(s => s.Kind == ServerKind.Ssh);
        Directory.CreateDirectory(Path.Combine(T.Out, "from"));
        var bot = new DialogBot(w, "trust", T.IdYes);
        await Open(w, server);
        await bot.Done(1);
        T.Inv(w, "CloseTab", T.Tabs(w)[^1]);
        await BetweenHosts(w, server);
    }

    static async Task BetweenHosts(MainWindow w, ServerProfile server)
    {
        T.Section("兩台主機之間傳檔");
        var other = new ServerProfile { Kind = ServerKind.Ssh, Name = "web_1", Group = "測試", Host = "localhost", Port = server.Port, User = "t", RememberPassword = true };
        T.Servers(w).Add(other);
        CredentialStore.Save(other.KeyHost, other.Port, other.User, "x");
        var view = await Open(w, server);
        try
        {
            string Text() => ((TextBlock)T.Fld(view, "TransferText")!).Text;
            string Path() => (string)T.Fld(view, "_localPath")!;
            string Content(string name) => (string)((Button)T.Fld(view, name)!).Content;
            var left = (ListView)T.Fld(view, "LocalList")!;
            var right = (ListView)T.Fld(view, "RemoteList")!;
            var side = (Button)T.Fld(view, "SideButton")!;
            Task Go(string method, string path) => (Task)T.Inv(view, method, path)!;
            async Task Send(string button, ListView list, params string[] names)
            {
                list.UnselectAll();
                foreach (var i in list.Items.Cast<FileItem>().Where(i => names.Contains(i.Name)).ToList()) list.SelectedItems.Add(i);
                ((Button)T.Fld(view, button)!).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                await Task.Delay(100);
                await T.Until(() => !view.Transferring && side.IsEnabled, 40);
                await Task.Delay(300);
            }
            List<MenuItem> Menu() { side.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); return [.. side.ContextMenu!.Items.OfType<MenuItem>()]; }
            byte[] big = new byte[9 * MB], script = "echo hi\n"u8.ToArray();
            new Random(3).NextBytes(big);
            foreach (string dir in new[] { "/src", "/src/app", "/src/app/sub", "/dst" }) MiniSftp.Files[dir] = new() { Dir = true };
            MiniSftp.Files["/src/app/big.bin"] = new() { Data = big, Time = 1_600_000_005 };
            MiniSftp.Files["/src/app/sub/run.sh"] = new() { Data = script, Time = 1_600_000_006 };
            MiniSftp.Files["/src/app/empty"] = new();
            MiniSftp.Files["/src/.env"] = new() { Data = script };

            await Go("ShowLocalAsync", System.IO.Path.Combine(T.Out, "from"));
            var menu = Menu();
            T.Eq(string.Join("|", menu.Select(m => (string)m.Header + (m.IsChecked ? "✓" : ""))), T.Tr("這台電腦") + "✓|測試|web__1", "左邊可以選這台電腦或其他主機");
            var trust = new DialogBot(w, "side-files-trust", T.IdYes);
            menu[^1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            side.ContextMenu!.IsOpen = false;
            T.Ok(await T.Until(() => T.Fld(view, "_side") != null && Path() == "/home", 20), "左邊連上另一台，打開它的家目錄：" + Text());
            await trust.Done();
            T.Ok(Content("UploadButton") == T.Tr("傳到右邊 →") && Content("DownloadButton") == T.Tr("← 傳到左邊") && !((Button)T.Fld(view, "LocalDeleteButton")!).IsVisible, "按鈕換成傳到右邊、傳到左邊");

            await Go("ShowLocalAsync", "/src");
            await Go("ShowRemoteAsync", "/dst");
            T.Eq(string.Join(",", left.Items.Cast<FileItem>().Select(i => i.Name)), "app", "左邊也不顯示隱藏檔");
            // 左右資料夾也記得左邊是哪一台
            var pair = new ServerProfile.FolderPair("兩台", "/src", "/dst", other.Id);
            await (Task)T.Inv(view, "OpenSideAsync", (object?)null)!;
            await Go("ShowLocalAsync", System.IO.Path.Combine(T.Out, "from"));
            await Go("ShowRemoteAsync", "/home");
            await (Task)T.Inv(view, "OpenPairAsync", pair)!;
            T.Ok(T.Fld(view, "_side") != null && Path() == "/src" && (string)T.Fld(view, "_remotePath")! == "/dst", "左邊是另一台主機的組合：會先連上那一台再切過去");
            left.SelectAll();
            T.Has(Content("UploadButton"), "1", "按鈕寫出選了幾項");
            MiniSftp.Hold = true;
            _ = Send("UploadButton", left, "app");
            await T.Until(() => Text().Contains("big.bin"), 20);
            await Task.Delay(1500);
            T.Has(Text(), T.Tr("正在從 {0} 傳到 {1}").Replace("{0}", "web_1").Replace("{1}", server.DisplayName), "傳輸列寫出從哪一台到哪一台");
            T.Ok(!side.IsEnabled, "傳輸中不能換主機");
            T.Shot(w, "sftp-two-hosts");
            MiniSftp.Hold = false;
            T.Ok(await T.Until(() => !view.Transferring && side.IsEnabled, 40), "傳完了：" + Text());
            await Task.Delay(300);
            T.Ok(MiniSftp.Files["/dst/app/big.bin"].Data.AsSpan().SequenceEqual(big) && MiniSftp.Files["/dst/app/sub/run.sh"].Data.AsSpan().SequenceEqual(script) && MiniSftp.Files["/dst/app/empty"].Data.Length == 0, "資料夾裡的內容完全相同");
            T.Ok(MiniSftp.Files["/dst/app/big.bin"].Time == 1_600_000_005 && MiniSftp.Files["/dst/app/sub/run.sh"].Time == 1_600_000_006, "兩台之間傳檔也保留修改時間");
            T.Eq(string.Join(",", right.Items.Cast<FileItem>().Select(i => i.Name)), "app", "右邊的清單更新了");

            // 右邊傳到左邊
            await Go("ShowLocalAsync", "/src/app/sub");
            await Go("ShowRemoteAsync", "/dst/app");
            await Send("DownloadButton", right, "big.bin");
            T.Ok(MiniSftp.Files["/src/app/sub/big.bin"].Data.AsSpan().SequenceEqual(big), "右邊的檔案傳到左邊：" + Text());

            // 同名先問；兩邊其實是同一台的同一個檔案時，內容不能被清掉
            await Go("ShowLocalAsync", "/dst/app");
            var bot = new DialogBot(w, "side-files-same", T.IdYes);
            await Send("UploadButton", left, "big.bin");
            await bot.Done(1);
            T.Ok(MiniSftp.Files["/dst/app/big.bin"].Data.AsSpan().SequenceEqual(big), "左右是同一個檔案時，內容還在");

            // 取消
            MiniSftp.Files.Remove("/home/big.bin"); // 前面的測試留下的：同名會先問，傳輸就不會開始
            await Go("ShowRemoteAsync", "/home");
            MiniSftp.Hold = true;
            _ = Send("UploadButton", left, "big.bin");
            await T.Until(() => MiniSftp.Files.TryGetValue("/home/big.bin", out var f) && f.Data.Length > 6 * MB, 20);
            T.Inv(view, "CancelTransfer_Click", null, null);
            await Task.Delay(300);
            MiniSftp.Hold = false;
            T.Ok(await T.Until(() => !view.Transferring && side.IsEnabled, 20) && T.Fld(view, "_side") != null && Text().StartsWith(T.Tr("已取消{0}").Replace("{0}", T.Tr("傳輸"))), "可以取消，兩邊都還連著：" + Text());
            string cancelled = Text();
            T.Inv(view, "ReportProgress", "big.bin", 1L);
            T.Eq(Text(), cancelled, "晚到的進度不會蓋掉結果");

            // 接續：只傳剩下的
            var resume = (Button)T.Fld(view, "ResumeButton")!;
            bool Same(string path) => MiniSftp.Files[path].Data.AsSpan().SequenceEqual(big);
            async Task Resume()
            {
                MiniSftp.Written = 0;
                resume.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                await Task.Delay(200);
                await T.Until(() => !view.Transferring && side.IsEnabled && !resume.IsVisible, 40);
                await Task.Delay(300);
            }
            T.Ok(resume.IsVisible && !Same("/home/big.bin"), "取消後可以接續");
            await Resume();
            T.Eq(MiniSftp.Files["/home/big.bin"].Time, 1_600_000_005u, "接續後也保留修改時間");
            T.Ok(Same("/home/big.bin") && MiniSftp.Written is > 0 and < 8 * MB && !resume.IsVisible, $"接續後內容完全相同，只傳了 {MiniSftp.Written / MB} MB：" + Text());

            // 傳到左邊，左邊那台中途斷線：按「接續」會先連回去；資料夾裡做完的檔案不重傳
            foreach (string f in MiniSftp.Files.Keys.Where(k => k.StartsWith("/dst/")).ToList()) MiniSftp.Files.Remove(f);
            MiniSftp.Files["/src/app/a-first.bin"] = new() { Data = big[..(3 * MB)] };
            MiniSftp.Files.Remove("/src/app/sub/big.bin");
            await Go("ShowLocalAsync", "/dst");
            await Go("ShowRemoteAsync", "/src");
            MiniSftp.Hold = true;
            _ = Send("DownloadButton", right, "app");
            await T.Until(() => MiniSftp.Files.TryGetValue("/dst/app/big.bin", out var f) && f.Data.Length > 6 * MB, 20);
            MiniSftp.DropAfter = 0;
            MiniSftp.Hold = false;
            T.Ok(await T.Until(() => !view.Transferring && T.Fld(view, "_side") == null && resume.IsVisible, 20) && view.State == SessionState.Connected, "左邊斷線後可以接續：" + Text());
            bool firstDone = MiniSftp.Files.TryGetValue("/dst/app/a-first.bin", out var first) && first.Data.Length == 3 * MB;
            await Resume();
            T.Ok(T.Fld(view, "_side") != null && Path() == "/dst", "先連回左邊那一台，回到原本的資料夾：" + Path());
            T.Ok(Same("/dst/app/big.bin") && MiniSftp.Files["/dst/app/sub/run.sh"].Data.AsSpan().SequenceEqual(script) && MiniSftp.Files["/dst/app/a-first.bin"].Data.Length == 3 * MB, "接續後全部傳完，內容完全相同：" + Text());
            T.Ok(MiniSftp.Written < (firstDone ? 10 : 13) * MB, $"做完的不重傳，只傳了 {MiniSftp.Written / MB} MB");

            await FolderTests.BetweenHosts(w, view);

            // 接續前目的地的檔案被換掉：從頭傳，不會接出壞掉的檔案
            await Go("ShowLocalAsync", "/src/app");
            await Go("ShowRemoteAsync", "/home");
            MiniSftp.Files.Remove("/home/big.bin");
            MiniSftp.Hold = true;
            _ = Send("UploadButton", left, "big.bin");
            await T.Until(() => MiniSftp.Files.TryGetValue("/home/big.bin", out var f) && f.Data.Length > 6 * MB, 20);
            T.Inv(view, "CancelTransfer_Click", null, null);
            await Task.Delay(300);
            MiniSftp.Hold = false;
            await T.Until(() => !view.Transferring && side.IsEnabled, 20);
            MiniSftp.Files["/home/big.bin"].Data = new byte[7 * MB];
            await Resume();
            T.Ok(Same("/home/big.bin"), "目的地的檔案被換掉時從頭傳：" + Text());

            // 傳到右邊，右邊斷線：重新連線後的新分頁接手
            MiniSftp.Files.Remove("/home/big.bin");
            MiniSftp.Hold = true;
            _ = Send("UploadButton", left, "big.bin");
            await T.Until(() => MiniSftp.Files.TryGetValue("/home/big.bin", out var f) && f.Data.Length > 6 * MB, 20);
            MiniSftp.DropAfter = 0;
            MiniSftp.Hold = false;
            T.Ok(await T.Until(() => view.State == SessionState.Ended, 20), "右邊斷線，分頁結束");
            T.Inv(w, "CloseTab", T.Tabs(w).Single(t => T.Fld(t, "View") == view));
            view = await Open(w, server);
            (left, right, side, resume) = ((ListView)T.Fld(view, "LocalList")!, (ListView)T.Fld(view, "RemoteList")!, (Button)T.Fld(view, "SideButton")!, (Button)T.Fld(view, "ResumeButton")!);
            T.Eq(Text(), T.Tr("上次從 {0} 傳到 {1} 沒有完成").Replace("{0}", "web_1").Replace("{1}", server.DisplayName), "重新連線後說明上次沒傳完");
            T.Shot(w, "sftp-two-hosts-resume");
            await Resume();
            T.Ok(Same("/home/big.bin") && MiniSftp.Written < 8 * MB && T.Fld(view, "_side") != null, "新分頁接續完成：" + Text());
            MiniSftp.Files.Remove("/src/app/a-first.bin");
            await Go("ShowLocalAsync", "/src/app");

            await Task.Delay(300);
            var log = ConnectionLog.Load().Entries.Last(e => e.Server == other.Id);
            T.Ok(ConnectionLog.IsActive(log), "左邊那一台也有連線記錄");
            await (Task)T.Inv(view, "OpenSideAsync", (object?)null)!;
            T.Ok(T.Fld(view, "_side") == null && Path().Contains('\\') && Content("UploadButton") == T.Tr("上傳 →") && view.State == SessionState.Connected && !ConnectionLog.IsActive(log), "換回這台電腦");

            // 傳到一半左邊那台斷線：說明原因、換回這台電腦，右邊不受影響
            await (Task)T.Inv(view, "OpenSideAsync", other)!;
            await Go("ShowLocalAsync", "/src/app");
            MiniSftp.Files.Remove("/home/big.bin");
            MiniSftp.DropAfter = 0;
            await Send("UploadButton", left, "big.bin");
            T.Ok(await T.Until(() => T.Fld(view, "_side") == null && Path().Contains('\\'), 20) && !view.Transferring && view.State == SessionState.Connected && right.Items.Count > 0, "左邊斷線：傳輸停下來，右邊還連著：" + Text());
        }
        finally
        {
            MiniSftp.Hold = false;
            T.Inv(w, "CloseTab", T.Tabs(w).Single(t => T.Fld(t, "View") == view));
            T.Servers(w).Remove(other);
            CredentialStore.Delete(other.KeyHost, other.Port);
        }
    }
}
