using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using OmniHost;

/// <summary>搜尋工作階段記錄。只用測試自己寫的檔案，不看使用者的記錄。</summary>
static class LogTests
{
    public static async Task Run(MainWindow w)
    {
        T.Section("搜尋工作階段記錄");
        string folder = Directory.CreateDirectory(Path.Combine(T.Out, "logs")).FullName;
        void Log(string name, DateTime end, params string[] lines)
        {
            string path = Path.Combine(folder, name);
            File.WriteAllText(path, string.Join("\r\n", lines) + "\r\n", new UTF8Encoding(true));
            File.SetLastWriteTime(path, end);
        }
        string[] rest = [.. Enumerable.Range(1, 40).Select(i => $"Dec 27 21:{i:00}:00 web-1 systemd[1]: Started session {i}.")];
        Log("web-1_20261227_210533.txt", new(2026, 12, 27, 22, 14, 0), ["# pi@web-1  2026/12/27 21:05:33 開始記錄", .. rest,
            "pi@web-1:~$ sudo systemctl restart nginx", "Job for nginx.service failed.", "pi@web-1:~$ sudo nginx -t",
            "nginx: [emerg] bind() to 0.0.0.0:80 failed (98: Address already in use)", "nginx: configuration file test failed", .. rest, "pi@web-1:~$ exit"]);
        Log("web_db_20261226_090000_2.txt", new(2026, 12, 27, 1, 30, 0), "$ tail /var/log/app.log", "ADDRESS ALREADY IN USE", "ok");
        Log("nas_20261225_080000.txt", new(2026, 12, 25, 8, 5, 0), "$ df -h", "/dev/sda1 41% /");
        Log("筆記.txt", DateTime.Now, "address already in use");
        // 正在記錄中的檔案：被別的程式開著也讀得到
        using var open = new StreamWriter(new FileStream(Path.Combine(folder, "nas_20261228_100000.txt"), FileMode.Create, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        open.WriteLine("address already in use (nas)");

        var dlg = new LogSearchDialog(folder) { Owner = w, ShowActivated = false };
        dlg.Show();
        var box = (TextBox)T.Fld(dlg, "SearchBox")!;
        var hosts = (ComboBox)T.Fld(dlg, "HostBox")!;
        var files = (ListBox)T.Fld(dlg, "Files")!;
        var lines = (ListBox)T.Fld(dlg, "Lines")!;
        string Summary() => ((TextBlock)T.Fld(dlg, "Summary")!).Text;
        string Empty() => ((TextBlock)T.Fld(dlg, "EmptyText")!) is { IsVisible: true } t ? t.Text : "";
        async Task Search(string text) { box.Text = text; await Task.Delay(50); await T.Until(() => !(bool)T.Prop(dlg, "Busy")!, 10); dlg.UpdateLayout(); }
        string Found(int n, int hits) => T.Tr("在 {0} 個記錄檔裡找到 {1} 處").Split("||")[n == 1 ? 0 : ^1].Replace("{0}", n.ToString()).Replace("{1}", hits.ToString());
        T.Eq(string.Join(",", hosts.Items.Cast<string>()), T.Tr("所有主機") + ",nas,web_db,web-1", "列出有記錄的主機，不是記錄檔的不算");
        T.Eq(Empty(), "", "有記錄檔時不顯示教學");
        await Search("address already in use");
        T.Eq(Summary(), Found(4, 3), "找到幾處，不分大小寫");
        T.Eq(string.Join("|", files.Items.Cast<LogSearchDialog.Row>().Select(r => r.Host + " " + r.When)), "nas 2026/12/28 10:00–" + File.GetLastWriteTime(Path.Combine(folder, "nas_20261228_100000.txt")).ToString(DateTime.Now.Date == new DateTime(2026, 12, 28) ? "HH:mm" : "MM/dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) +
            "|web-1 2026/12/27 21:05–22:14|web_db 2026/12/26 09:00–12/27 01:30", "新的在前，寫出主機和時間");
        T.Has(((Marked)lines.SelectedItem).Text, "(nas)", "打開就在第一處；記錄中的檔案也讀得到");
        T.Inv(dlg, "Next_Click", null, null);
        T.Ok(files.SelectedIndex == 1 && lines.Items.Count == 87 && ((Marked)lines.SelectedItem).Text.StartsWith("nginx: [emerg]"), "這個檔案沒有下一處了：到下一個檔案");
        dlg.UpdateLayout();
        T.Ok(lines.ItemContainerGenerator.ContainerFromIndex(lines.SelectedIndex - 5) != null && lines.ItemContainerGenerator.ContainerFromIndex(lines.SelectedIndex) is ListBoxItem { IsVisible: true }, "前後幾行也看得到");
        T.Eq(((Marked)lines.SelectedItem).Marks.Single(), (48, 22), "標出符合的字");
        await Task.Delay(300);
        T.Shot(dlg, "log-search");
        lines.SelectedItems.Clear();
        lines.SelectedItems.Add(lines.Items[43]);
        lines.SelectedItems.Add(lines.Items[41]);
        T.Eq((string)T.Inv(dlg, "SelectedText")!, "pi@web-1:~$ sudo systemctl restart nginx" + Environment.NewLine + "pi@web-1:~$ sudo nginx -t", "複製選取的行，照原本的順序");
        T.Inv(dlg, "Previous_Click", null, null);
        T.Eq(files.SelectedIndex, 0, "上一處：回到前一個檔案");
        hosts.SelectedItem = "web_db";
        await T.Until(() => !(bool)T.Prop(dlg, "Busy")!, 10);
        T.Eq(Summary() + files.Items.Count, Found(1, 1) + "1", "只看一台主機");
        await Search("no such text");
        T.Ok(Empty() == T.Tr("找不到「{0}」").Replace("{0}", "no such text") && files.Items.Count == 0 && lines.Items.Count == 0 && !((StackPanel)T.Fld(dlg, "Actions")!).IsEnabled, "找不到時說明，按鈕不能按");
        await Search("");
        T.Ok(files.Items.Count == 0 && Empty() == "", "清掉文字就回到開頭");
        dlg.Close();
        dlg = new LogSearchDialog(Path.Combine(folder, "沒有")) { Owner = w, ShowActivated = false };
        dlg.Show();
        dlg.UpdateLayout();
        T.Has(Empty(), T.Tr("連線後自動記錄終端機輸出"), "還沒有記錄：說明怎麼打開");
        dlg.Close();
        var item = ((Button)T.Fld(w, "SettingsButton")!).ContextMenu!.Items.OfType<MenuItem>().Select(m => (string)m.Header).ToList();
        T.Eq(item.IndexOf(T.Tr("搜尋工作階段記錄…")), item.IndexOf(T.Tr("連線記錄…")) + 1, "在選單的「連線記錄…」下面");
    }
}
