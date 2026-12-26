using System.IO;
using System.Windows;
using System.Windows.Controls;
using OmniHost;

/// <summary>SFTP 分頁：上傳下載中斷後接續、修改權限。用記憶體裡的測試伺服器。</summary>
static class SftpTests
{
    const int MB = 1024 * 1024;

    static async Task<SftpView> Open(MainWindow w, ServerProfile server)
    {
        var before = T.Tabs(w).Select(t => T.Fld(t, "View")).ToList();
        _ = T.Inv(w, "ConnectToAsync", server, true, null, "x", 0, -1, true, null, null, 0);
        SftpView? view = null;
        await T.Until(() => (view = T.Tabs(w).Select(t => T.Fld(t, "View")).Except(before).OfType<SftpView>().FirstOrDefault()) is { State: SessionState.Connected } v &&
            (string)T.Fld(v, "_remotePath")! == "/home", 30);
        await Task.Delay(300);
        return view!;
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
        MiniSftp.Files["/home/big.bin"] = new() { Data = big };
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
        T.Ok(have > MB && MiniSftp.ReadBytes <= big.Length - have + MB, $"只下載剩下的部分（{MiniSftp.ReadBytes} 位元組）");
        T.Eq(Resume().Visibility, Visibility.Collapsed, "完成後按鈕收起來");

        T.Section("上傳中斷後接續");
        string folder = Directory.CreateDirectory(Path.Combine(from, "site")).FullName;
        File.WriteAllBytes(Path.Combine(folder, "a.txt"), small);
        File.WriteAllBytes(Path.Combine(folder, "b.iso"), big);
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

        // 取消後，遠端的檔案被別人換掉：內容接不起來就從頭傳
        string iso = Path.Combine(folder, "b.iso");
        MiniSftp.Files.Remove("/home/b.iso");
        MiniSftp.DropAfter = -1;
        MiniSftp.Slow = true;
        var upload = Transfer("UploadAsync", new List<string> { iso });
        await T.Until(() => MiniSftp.Files.TryGetValue("/home/b.iso", out var n) && n.Data.Length > 5 * MB, 20);
        T.Inv(view, "CancelTransfer_Click", null, null);
        await upload;
        MiniSftp.Slow = false;
        await Idle();
        T.Ok(Resume().Visibility == Visibility.Visible, "取消後也可以接續");
        MiniSftp.Files["/home/b.iso"].Data = new byte[6 * MB];
        MiniSftp.Written = 0;
        Click();
        await Idle();
        T.Ok(MiniSftp.Files["/home/b.iso"].Data.AsSpan().SequenceEqual(big) && MiniSftp.Written == big.Length, "遠端的內容接不起來時從頭傳");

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
}
