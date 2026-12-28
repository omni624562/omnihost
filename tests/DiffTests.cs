using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using OmniHost;

/// <summary>比較兩個檔案的內容。</summary>
static class DiffTests
{
    /// <summary>左行號:右行號，空白 = 那一邊沒有，= 是相同的行。</summary>
    static string Pairs(string a, string b)
    {
        string[] left = TextDiff.Lines(a), right = TextDiff.Lines(b);
        return string.Join(" ", TextDiff.Compare(left, right, out _).Select(r => (r.Left < 0 ? "" : r.Left + 1) + (r.Same ? "=" : ":") + (r.Right < 0 ? "" : r.Right + 1)));
    }

    public static void Unit()
    {
        T.Section("比較檔案內容：對照");
        T.Eq(Pairs("a\nb\nc\n", "a\nb\nc\n"), "1=1 2=2 3=3", "完全相同");
        T.Eq(Pairs("a\nb\nc\n", "a\nB\nc\n"), "1=1 2:2 3=3", "改了一行：左右並排");
        T.Eq(Pairs("a\nc\n", "a\nb\nc\n"), "1=1 :2 2=3", "右邊多一行");
        T.Eq(Pairs("a\nb\nc\n", "a\nc\n"), "1=1 2: 3=2", "左邊多一行");
        T.Eq(Pairs("a\nb\nc\nd\ne\n", "a\nc\nX\nd\nY\nZ\ne\n"), "1=1 2: 3=2 :3 4=4 :5 :6 5=7", "好幾處：中間相同的行都對得起來");
        T.Eq(Pairs("", "a\nb\n"), ":1 :2", "左邊是空的");
        T.Eq(Pairs("", ""), "", "兩邊都是空的");
        T.Eq(Pairs("a\r\nb\r\n", "a\nb"), "1=1 2=2", "只有換行不同：每一行都相同");
        T.Eq(TextDiff.Changed("    worker_connections 768;", "    worker_connections 4096;"), ((23, 3), (23, 4)), "標出一行裡真正不同的字");
        T.Eq(TextDiff.Changed("  abc", "  xyz"), default, "整行都不同就不標");
        T.Eq(TextDiff.Changed("a😀b", "a😁b"), ((1, 2), (1, 2)), "表情符號不會被拆成一半");
        // 隨機內容：每一行都要出現一次、順序不變，標成相同的內容真的相同
        var random = new Random(7);
        bool fine = true;
        for (int n = 0; n < 300 && fine; n++)
        {
            string[] Make() => [.. Enumerable.Range(0, random.Next(30)).Select(_ => ((char)('a' + random.Next(4))).ToString())];
            string[] a = Make(), b = Make();
            var rows = TextDiff.Compare(a, b, out _);
            int Longest() // 最多能對上幾行
            {
                var best = new int[a.Length + 1, b.Length + 1];
                for (int i = 1; i <= a.Length; i++) for (int j = 1; j <= b.Length; j++) best[i, j] = a[i - 1] == b[j - 1] ? best[i - 1, j - 1] + 1 : Math.Max(best[i - 1, j], best[i, j - 1]);
                return best[a.Length, b.Length];
            }
            fine = rows.Where(r => r.Left >= 0).Select(r => r.Left).SequenceEqual(Enumerable.Range(0, a.Length)) && rows.Where(r => r.Right >= 0).Select(r => r.Right).SequenceEqual(Enumerable.Range(0, b.Length)) &&
                   rows.Where(r => r.Same).All(r => a[r.Left] == b[r.Right]) && rows.Count(r => r.Same) == Longest();
        }
        T.Ok(fine, "300 組隨機內容：每一行都在、順序不變、對上最多行");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        string[] big = [.. Enumerable.Range(0, 60_000).Select(i => "left " + i)], other = [.. Enumerable.Range(0, 60_000).Select(i => "right " + i)];
        T.Eq(TextDiff.Compare(big, other, out bool rough).Count, 60_000, "六萬行全部不同：依行號對照");
        T.Ok(rough && clock.Elapsed.TotalSeconds < 10, $"不會算很久：{clock.ElapsedMilliseconds} ms");
        T.Eq(TextDiff.Decode([0xEF, 0xBB, 0xBF, .. "中"u8]) + TextDiff.Decode(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("文")).ToArray()) + TextDiff.Decode([0xA4, 0xA4, 0xA4, 0xE5]), "中文中文", "UTF-8、UTF-16、Big5 都讀得懂");
        T.Ok(TextDiff.Decode([0xFF, 0x41]) != TextDiff.Decode([0xFD, 0x41]), "看不懂的編碼：不同的內容不會看起來一樣");
    }

    public static async Task Run(MainWindow w, SftpView view, string local)
    {
        T.Section("比較檔案內容");
        const string before = "user www-data;\nworker_processes auto;\npid /run/nginx.pid;\n\nevents {\n    worker_connections 768;\n}\n\nhttp {\n    sendfile on;\n    tcp_nopush on;\n    types_hash_max_size 2048;\n    include /etc/nginx/mime.types;\n    default_type application/octet-stream;\n    ssl_protocols TLSv1 TLSv1.1 TLSv1.2;\n    access_log /var/log/nginx/access.log;\n    gzip on;\n    include /etc/nginx/conf.d/*.conf;\n}\n";
        string after = before.Replace("768", "4096").Replace("TLSv1 TLSv1.1 TLSv1.2", "TLSv1.2 TLSv1.3").Replace("    gzip on;\n", "    gzip on;\n    gzip_types text/css application/json;\n");
        string folder = Directory.CreateDirectory(Path.Combine(T.Out, "設定")).FullName;
        void Local(string name, string text) => File.WriteAllText(Path.Combine(folder, name), text);
        Local("nginx.conf", before);
        Local("only-here.txt", "x");
        Local("other.conf", after);
        Local("same.txt", "a\r\nb\r\n");
        MiniSftp.Files["/etc"] = new() { Dir = true };
        MiniSftp.Files["/etc/nginx.conf"] = new() { Data = Encoding.UTF8.GetBytes(after) };
        MiniSftp.Files["/etc/same.txt"] = new() { Data = "a\nb\n"u8.ToArray() };
        MiniSftp.Files["/etc/photo.bin"] = new() { Data = [1, 0, 2, 0] };
        await (Task)T.Inv(view, "ShowLocalAsync", folder)!;
        await (Task)T.Inv(view, "ShowRemoteAsync", "/etc")!;
        var left = (ListView)T.Fld(view, "LocalList")!;
        var right = (ListView)T.Fld(view, "RemoteList")!;
        void Pick(ListView list, string? name) => list.SelectedItem = list.Items.Cast<FileItem>().SingleOrDefault(i => i.Name == name);
        string Text() => ((TextBlock)T.Fld(view, "TransferText")!).Text;
        bool Offered(string menu) { T.Inv(view, menu + "_Opened", null, null); return ((MenuItem)T.Fld(view, menu + "Diff")!).Visibility == Visibility.Visible; }
        async Task<FileDiffDialog?> Open(string method)
        {
            T.Inv(view, method, null, null);
            FileDiffDialog? d = null;
            await T.Until(() => (d = w.OwnedWindows.OfType<FileDiffDialog>().FirstOrDefault(x => x.IsLoaded)) != null || Text().StartsWith(T.Tr("無法比較：{0}").Replace("{0}", "")), 10);
            d?.UpdateLayout();
            return d;
        }

        Pick(left, "only-here.txt"); Pick(right, null);
        T.Ok(!Offered("LocalMenu"), "右邊沒有同名檔案、也沒選：沒有這個選項");
        Pick(left, null); Pick(right, "nginx.conf");
        T.Ok(Offered("RemoteMenu"), "左邊有同名檔案：可以比較");
        var remote = MiniSftp.Files["/etc/nginx.conf"].Data;
        var dlg = (await Open("RemoteDiff_Click"))!;
        var list = (ListBox)T.Fld(dlg, "List")!;
        List<FileDiffDialog.Line> Lines() => [.. list.Items.Cast<FileDiffDialog.Line>()];
        T.Eq(dlg.Title, T.Tr("比較 {0}").Replace("{0}", "nginx.conf"), "標題是檔名");
        string Count(int n) => T.Tr("{0} 處不同").Split("||")[n == 1 ? 0 : ^1].Replace("{0}", n.ToString());
        T.Eq(((TextBlock)T.Fld(dlg, "Summary")!).Text, Count(3), "幾處不同");
        var changed = Lines().Where(l => !l.Same).ToList();
        T.Eq(string.Join(",", changed.Select(l => l.LeftNumber + ":" + l.RightNumber)), "6:6,15:15,:18", "左右的行號");
        T.Ok(changed[0].Left!.Text.Substring(changed[0].Left!.Marks[0].Start, changed[0].Left!.Marks[0].Length) == "768" && changed[2].Left == null, "標出改過的字；左邊沒有的那一行留空");
        string Skipped(int n) => T.Tr("⋯ 相同的 {0} 行").Split("||")[^1].Replace("{0}", n.ToString());
        T.Eq(string.Join(",", Lines().Where(l => l.IsFold).Select(l => l.Skipped)), string.Join(",", Skipped(2), Skipped(2)), "相同的行收起來");
        T.Eq(list.SelectedIndex, Lines().FindIndex(l => !l.Same), "打開就在第一處");
        T.Inv(dlg, "Next_Click", null, null);
        T.Eq(((FileDiffDialog.Line)list.SelectedItem).LeftNumber, "15", "下一處");
        T.Inv(dlg, "Previous_Click", null, null);
        T.Inv(dlg, "Previous_Click", null, null);
        T.Eq(((FileDiffDialog.Line)list.SelectedItem).RightNumber, "18", "第一處再往上：到最後一處");
        await Task.Delay(300);
        T.Shot(dlg, "diff");
        Appearance.Set(new("dark"));
        await Task.Delay(600);
        T.Shot(dlg, "diff-dark");
        Appearance.Set(new());
        var near = (System.Windows.Controls.Primitives.ToggleButton)T.Fld(dlg, "OnlyNear")!;
        near.IsChecked = false;
        T.Inv(dlg, "OnlyNear_Click", null, null);
        T.Ok(Lines().Count == 20 && Lines().All(l => !l.IsFold) && ((FileDiffDialog.Line)list.SelectedItem).RightNumber == "18", "顯示全部的行，停在同一處");
        dlg.Close();
        T.Ok(File.ReadAllText(Path.Combine(folder, "nginx.conf")) == before && MiniSftp.Files["/etc/nginx.conf"].Data == remote, "兩邊的檔案都沒有更改");

        Pick(left, "other.conf"); Pick(right, "nginx.conf");
        dlg = (await Open("LocalDiff_Click"))!;
        T.Ok(dlg.Title == T.Tr("比較 {0} 和 {1}").Replace("{0}", "other.conf").Replace("{1}", "nginx.conf") && ((TextBlock)T.Fld(dlg, "Summary")!).Text == T.Tr("內容完全相同") && !((UIElement)T.Fld(dlg, "Moves")!).IsVisible, "左右各選一個：名稱不同也能比");
        dlg.Close();
        Pick(left, "same.txt"); Pick(right, null);
        dlg = (await Open("LocalDiff_Click"))!;
        T.Eq(((TextBlock)T.Fld(dlg, "Summary")!).Text, T.Tr("文字相同，只有換行或編碼不同"), "只有換行不同時說清楚");
        T.Inv(w, "CloseViewers");
        T.Ok(!dlg.IsVisible, "閒置鎖定時會關掉，不留在畫面上");
        Pick(right, "photo.bin");
        T.Ok(await Open("RemoteDiff_Click") == null && Text().Contains(T.Tr("「{0}」不是文字檔").Replace("{0}", "photo.bin")), "不是文字檔：說明原因：" + Text());
    }
}
