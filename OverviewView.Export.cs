using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;

namespace OmniHost;

/// <summary>主機總覽：把目前列出的結果存成 CSV。</summary>
public partial class OverviewView
{
    void Export_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { Title = L.T("匯出主機總覽"), Filter = "CSV (*.csv)|*.csv", FileName = "omnihost-overview-" + _asked.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture) + ".csv" };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        try { File.WriteAllText(dlg.FileName, Csv(Visible(), _asked), new UTF8Encoding(true)); } // 有 BOM，Excel 才知道是 UTF-8
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MessageBox.Show(Window.GetWindow(this)!, ex.Message, L.T("匯出主機總覽"), MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    internal static string Csv(IEnumerable<Row> rows, DateTime asked)
    {
        static string Number(double v) => v < 0 ? "" : v.ToString("0.#", CultureInfo.InvariantCulture);
        static string Cell(string text)
        {
            // 有些內容是主機回報的：開頭是這些字時 Excel 會當成公式執行
            if (text.Length > 0 && "=+-@\t\r".Contains(text[0])) text = "'" + text;
            return text.IndexOfAny(['"', ',', '\n', '\r']) < 0 ? text : "\"" + text.Replace("\"", "\"\"") + "\"";
        }
        var lines = new List<string[]>
        {
            new[] { L.T("主機"), L.T("位址"), L.T("群組"), "CPU (%)", L.T("記憶體") + " (%)", L.T("最滿的磁碟"), L.T("最滿的磁碟") + " (%)", L.T("所有磁碟"), L.T("開機天數"), L.T("失敗的服務"), L.T("需要重新開機"),
                    L.T("可以更新的套件"), L.T("安全性更新"), L.T("憑證到期日"), L.T("說明"), L.T("查詢時間") },
        };
        foreach (var row in rows.OrderBy(r => r.Rank).ThenBy(r => r.Server.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            bool ok = row.Status != null;
            lines.Add(
            [
                row.Server.DisplayName, row.Server.Address, row.Server.Group, ok ? Number(row.Cpu) : "", ok ? Number(row.Memory) : "", row.Fullest?.Mount ?? "", row.Fullest is { } d ? Number(d.Percent) : "",
                string.Join("; ", row.Disks.Select(x => $"{x.Mount} {x.Percent}%")), ok ? Number(Math.Floor(row.Status!.UptimeSeconds / 86400)) : "", string.Join("; ", row.Failed), row.NeedsReboot ? L.T("是") : "",
                ok ? row.Updates.Count.ToString(CultureInfo.InvariantCulture) : "", ok ? row.Updates.Count(p => p.Security).ToString(CultureInfo.InvariantCulture) : "",
                string.Join("; ", row.Certs.Where(c => c.Ends != null).Select(c => (c.Site.Length > 0 ? c.Site : c.Name) + " " + c.Ends!.Value.LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))),
                row.Problem, asked.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            ]);
        }
        return string.Concat(lines.Select(l => string.Join(",", l.Select(Cell)) + "\r\n"));
    }
}
