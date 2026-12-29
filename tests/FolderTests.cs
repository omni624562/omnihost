using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using OmniHost;

/// <summary>SFTP 分頁：連子資料夾一起比較、傳勾選的檔案，以及在遠端找檔案。</summary>
static class FolderTests
{
    const uint Day = 1_700_000_000;
    static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);
    static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    static Button Button(Window d, string name) => (Button)T.Fld(d, name)!;
    static string Text(object d, string name) => ((TextBlock)T.Fld(d, name)!).Text;
    static string Tr(string key, params object[] args)
    {
        var parts = T.Tr(key).Split("||");
        return string.Format(parts.Length > 1 && args.OfType<int>().FirstOrDefault() == 1 ? parts[0] : parts[^1], args);
    }

    static void Folders(params string[] paths) { foreach (string p in paths) MiniSftp.Files[p] = new() { Dir = true }; }
    static void Remote(string path, string data, int later = 0) => MiniSftp.Files[path] = new() { Data = Bytes(data), Time = (uint)(Day + later) };
    static string Remote(string path) => MiniSftp.Files.TryGetValue(path, out var n) ? Encoding.UTF8.GetString(n.Data) : "沒有";
    static void Local(string file, string data, int later = 0)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, data);
        File.SetLastWriteTimeUtc(file, DateTimeOffset.FromUnixTimeSeconds(Day + later).UtcDateTime);
    }

    static async Task<FolderDiffDialog> Open(MainWindow w, SftpView view)
    {
        T.Inv(view, "CompareFolders_Click", null, null);
        var d = w.OwnedWindows.OfType<FolderDiffDialog>().Single();
        await T.Until(() => ((UIElement)T.Fld(d, "Picks")!).IsEnabled || !Text(d, "EmptyText").Contains(T.Tr("比較中…")), 20);
        return d;
    }

    static List<FolderTree.Pair> Rows(FolderDiffDialog d) => [.. ((ListView)T.Fld(d, "List")!).Items.Cast<FolderTree.Pair>()];
    static async Task Finish(SftpView view) { await Task.Delay(200); await T.Until(() => !view.Transferring, 30); await Task.Delay(300); }

    public static async Task Run(MainWindow w, SftpView view, string root)
    {
        T.Section("比較整個資料夾");
        string dir = Path.Combine(root, "tree");
        Folders("/tree", "/tree/css", "/tree/img", "/tree/img/icons", "/tree/private", "/tree/both", "/tree/loop");
        Local(Path.Combine(dir, "same.txt"), "same"); Remote("/tree/same.txt", "same");
        Local(Path.Combine(dir, "css", "site.css"), "new local", 500); Remote("/tree/css/site.css", "old");
        Local(Path.Combine(dir, "css", "sent.css"), "1234", 500); Remote("/tree/css/sent.css", "1234");
        Local(Path.Combine(dir, "img", "icons", "a.svg"), "old"); Remote("/tree/img/icons/a.svg", "new remote", 500);
        Local(Path.Combine(dir, "deep", "er", "local.txt"), "mine");
        Remote("/tree/img/icons/only:remote.svg", "theirs"); // Windows 不能用的檔名
        Local(Path.Combine(dir, "both"), "file"); // 左邊是檔案，右邊是資料夾
        Remote("/tree/both/inside.txt", "x");
        Local(Path.Combine(dir, "private", "x.txt"), "x"); Remote("/tree/private/y.txt", "y");
        Local(Path.Combine(dir, ".env"), "secret");
        Local(Path.Combine(dir, "hidden.ini"), "h"); Remote("/tree/hidden.ini", "different");
        File.SetAttributes(Path.Combine(dir, "hidden.ini"), FileAttributes.Hidden);
        MiniSftp.Files["/tree/current.txt"] = new() { Link = "/tree/same.txt" };
        MiniSftp.Files["/tree/loop/up"] = new() { Link = "/tree" };
        MiniSftp.Denied = "/tree/private";
        await (Task)T.Inv(view, "ShowLocalAsync", dir)!;
        await (Task)T.Inv(view, "ShowRemoteAsync", "/tree")!;
        var toggle = (System.Windows.Controls.Primitives.ToggleButton)T.Fld(view, "CompareToggle")!;
        toggle.IsChecked = true;
        try
        {
            var d = await Open(w, view);
            string Line(FolderTree.Pair p) => p.Path + "=" + p.Difference;
            T.Eq(string.Join(" ", Rows(d).Select(Line).Order(StringComparer.Ordinal)),
                "both/inside.txt=Kind both=Kind css/site.css=Newer current.txt=Only deep/er/local.txt=Only img/icons/a.svg=Older img/icons/only:remote.svg=Only",
                "子資料夾裡的也比；相同的、隱藏的、讀不到的資料夾都不列");
            T.Has(Text(d, "Summary"), Tr("{0} 個不同", 7), "統計：" + Text(d, "Summary"));
            string foot = Text(d, "Footnote");
            T.Ok(foot.Contains(Tr("有 {0} 個資料夾沒有權限讀取，沒有比。", 1)) && foot.Contains(Tr("有 {0} 個連結或特殊檔案沒有比。", 1)) && foot.Contains(T.Tr("沒有比隱藏檔。")), "說清楚哪些沒有比：" + foot);
            var time = (System.Windows.Controls.Primitives.ToggleButton)T.Fld(d, "ShowTime")!;
            T.Eq((string)time.Content, Tr("也列出只有時間不同的（{0}）", 1), "只有時間不同的先不列，寫出幾個");
            time.IsChecked = true;
            T.Inv(d, "ShowTime_Click", null, null);
            T.Ok(Rows(d).Any(p => p.Path == "css/sent.css"), "按了才列");
            time.IsChecked = false;
            T.Inv(d, "ShowTime_Click", null, null);
            T.Ok(!Button(d, "ToRight").IsEnabled && !Button(d, "ToLeft").IsEnabled, "還沒勾選就不能傳");
            Click(Button(d, "PickRight"));
            T.Eq(string.Join(",", Rows(d).Where(p => p.Picked).Select(p => p.Path).Order(StringComparer.Ordinal)), "current.txt,img/icons/a.svg,img/icons/only:remote.svg", "勾選右邊較新的和只有右邊有的");
            Click(Button(d, "PickLeft"));
            T.Eq(string.Join(",", Rows(d).Where(p => p.Picked).Select(p => p.Path).Order(StringComparer.Ordinal)), "css/site.css,deep/er/local.txt", "改勾選左邊較新的，不含類型不同的");
            T.Eq((string)Button(d, "ToRight").Content, Tr("上傳勾選的（{0}）→", 2), "按鈕寫出幾個");
            await Task.Delay(300);
            T.Shot(d, "folders");
            Appearance.Set(new("dark"));
            await Task.Delay(500);
            T.Shot(d, "folders-dark");
            Appearance.Set(new());

            // 上傳：先問要不要覆寫
            var bot = new DialogBot(w, "folders-overwrite", T.IdYes);
            Click(Button(d, "ToRight"));
            await bot.Done(3);
            await Finish(view);
            T.Ok(!d.IsVisible, "開始傳就關掉視窗");
            T.Ok(string.Join("", bot.Texts).Contains("css/site.css") && !string.Join("", bot.Texts).Contains("local.txt"), "只問已經有的");
            T.Eq(Remote("/tree/css/site.css") + "|" + Remote("/tree/deep/er/local.txt") + "|" + Remote("/tree/img/icons/a.svg"), "new local|mine|new remote", "放到相同的子資料夾，沒有的先建立，沒勾的不動");

            // 下載：不能用的檔名換掉；選「否」就跳過已經有的
            d = await Open(w, view);
            Click(Button(d, "PickRight"));
            bot = new DialogBot(w, "folders-skip", T.IdNo);
            Click(Button(d, "ToLeft"));
            await bot.Done(3);
            await Finish(view);
            T.Eq(File.ReadAllText(Path.Combine(dir, "img", "icons", "a.svg")) + "|" + File.ReadAllText(Path.Combine(dir, "current.txt")) + "|" + string.Join(",", Directory.GetFiles(Path.Combine(dir, "img", "icons")).Select(File.ReadAllText).Order()),
                "old|same|old,theirs", "選「否」就只下載還沒有的；連結下載的是檔案內容");
            T.Ok((string)T.Inv(view, "LocalTarget", dir, "../../a/..")! is var safe && Path.GetFullPath(safe).StartsWith(dir + Path.DirectorySeparatorChar), "主機給的路徑有「..」也不會跑出資料夾");

            for (int i = 0; i < 400; i++) MiniSftp.Files["/tree/img/many" + i.ToString("000") + ".png"] = new() { Data = new byte[i] };
            d = await Open(w, view);
            Click(Button(d, "PickRight"));
            var many = Rows(d).Where(p => p.Picked).Select(p => p.Path).ToList();
            T.Eq(string.Join(",", many.Where(p => !p.Contains("/many"))) + " " + many.Count(p => p.Contains("/many")), "img/icons/a.svg,img/icons/only:remote.svg 400", "很多檔案一次勾選；上次跳過的還在");
            await Task.Delay(300);
            T.Shot(d, "folders-many");
            T.Inv(w, "CloseViewers");
            T.Ok(!d.IsVisible, "閒置鎖定時會關掉");
        }
        finally { MiniSftp.Denied = ""; toggle.IsChecked = false; }
        await Find(w, view);
    }

    static async Task Find(MainWindow w, SftpView view)
    {
        T.Section("在遠端找檔案");
        Folders("/etc2", "/etc2/nginx", "/etc2/logrotate.d", "/etc2/.cache", "/etc2/private");
        Remote("/etc2/nginx/nginx.conf", "conf"); Remote("/etc2/logrotate.d/nginx", "rotate"); Remote("/etc2/.cache/NGINX.old", "x"); Remote("/etc2/hosts", "x");
        MiniSftp.Files["/etc2/nginx/again"] = new() { Link = "/etc2" };
        MiniSftp.Denied = "/etc2/private";
        try
        {
            await (Task)T.Inv(view, "ShowRemoteAsync", "/etc2")!;
            var filter = (TextBox)T.Fld(view, "RemoteFilter")!;
            var link = (Button)T.Fld(view, "FindLink")!;
            T.Ok(!link.IsVisible, "沒打字時不顯示");
            filter.Text = "nginx";
            w.UpdateLayout();
            T.Ok(link.IsVisible && Text(view, "FindLinkText") == Tr("在 {0} 和子資料夾裡找「{1}」", "/etc2", "nginx"), "篩選打了字，可以連子資料夾一起找");
            await Task.Delay(300);
            T.Shot(w, "find-link");
            Click(link);
            var d = w.OwnedWindows.OfType<FindFilesDialog>().Single();
            async Task Done() { await Task.Delay(100); await T.Until(() => (string)Button(d, "FindButton").Content == T.Tr("尋找"), 20); }
            await Done();
            var list = (ListView)T.Fld(d, "List")!;
            string Found() => string.Join(",", list.Items.Cast<FileItem>().Select(i => i.FullPath).Order(StringComparer.Ordinal));
            T.Eq(Found(), "/etc2/.cache/NGINX.old,/etc2/logrotate.d/nginx,/etc2/nginx,/etc2/nginx/nginx.conf", "子資料夾、隱藏的都找，不分大小寫，不跟著連結繞圈");
            T.Eq(Text(d, "Summary"), Tr("找到 {0} 個。", 4) + Tr("有 {0} 個資料夾沒有權限讀取，沒有找。", 1) + T.Tr("按兩下會跳到它所在的資料夾。"), "找到幾個、幾個資料夾讀不到");
            T.Eq(string.Join(",", list.Items.Cast<FileItem>().Select(i => i.RemoteFolder).Distinct().Order(StringComparer.Ordinal)), "/etc2,/etc2/.cache,/etc2/logrotate.d,/etc2/nginx", "寫出在哪個資料夾");
            await Task.Delay(300);
            T.Shot(d, "find");
            var name = (TextBox)T.Fld(d, "NameBox")!;
            name.Text = "*.conf";
            Click(Button(d, "FindButton"));
            await Done();
            T.Eq(Found(), "/etc2/nginx/nginx.conf", "可以用 *");
            name.Text = "none";
            Click(Button(d, "FindButton"));
            await Done();
            T.Eq(Text(d, "EmptyText"), Tr("沒有名稱包含「{0}」的項目", "none"), "沒有找到的說明");
            name.Text = "nginx.old";
            Click(Button(d, "FindButton"));
            await Done();
            list.SelectedIndex = 0;
            Click(Button(d, "GoButton"));
            var remote = (ListView)T.Fld(view, "RemoteList")!;
            await T.Until(() => (remote.SelectedItem as FileItem)?.Name == "NGINX.old", 10);
            T.Ok(!d.IsVisible && (string)T.Fld(view, "_remotePath")! == "/etc2/.cache" && (remote.SelectedItem as FileItem)?.Name == "NGINX.old" && filter.Text == "", "前往：打開所在的資料夾並選取");
            // 隱藏的資料夾裡的一般檔案也到得了；分頁關掉時視窗一起關
            await (Task)T.Inv(view, "GoToAsync", "/etc2/nginx/nginx.conf")!;
            T.Eq((remote.SelectedItem as FileItem)?.Name ?? "", "nginx.conf", "到另一個資料夾");
            T.Ok(FolderTree.Matches("a.log", "?.LOG") && !FolderTree.Matches("a.log.1", "*.log") && FolderTree.Matches("a+b(1)", "+b("), "萬用字元與特殊符號");
        }
        finally { MiniSftp.Denied = ""; }
    }

    /// <summary>左邊也是主機時，直接在兩台之間傳。</summary>
    public static async Task BetweenHosts(MainWindow w, SftpView view)
    {
        T.Section("兩台主機比較整個資料夾");
        Folders("/one", "/one/a", "/one/a/b", "/two", "/two/only");
        Remote("/one/a/b/deep.txt", "deep"); Remote("/one/same.txt", "s"); Remote("/two/same.txt", "s"); Remote("/two/only/right.txt", "right");
        await (Task)T.Inv(view, "ShowLocalAsync", "/one")!;
        await (Task)T.Inv(view, "ShowRemoteAsync", "/two")!;
        var toggle = (System.Windows.Controls.Primitives.ToggleButton)T.Fld(view, "CompareToggle")!;
        toggle.IsChecked = true;
        var d = await Open(w, view);
        T.Eq(string.Join(",", Rows(d).Select(p => p.Path)), "a/b/deep.txt,only/right.txt", "兩邊各有的都列出來");
        Click(Button(d, "PickLeft"));
        T.Eq((string)Button(d, "ToRight").Content, Tr("把勾選的傳到右邊（{0}）→", 1), "按鈕換成傳到右邊");
        T.Shot(d, "folders-hosts");
        Click(Button(d, "ToRight"));
        await Finish(view);
        d = await Open(w, view);
        Click(Button(d, "PickRight"));
        Click(Button(d, "ToLeft"));
        await Finish(view);
        T.Eq(Remote("/two/a/b/deep.txt") + "|" + Remote("/one/only/right.txt"), "deep|right", "兩個方向都放到相同的子資料夾：" + Text(view, "TransferText"));
        toggle.IsChecked = false;
    }
}
