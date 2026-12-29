using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace OmniHost;

/// <summary>主機總覽：可以更新的套件。只看主機上次檢查更新的結果，不連到套件來源，也不更新。</summary>
public partial class OverviewView
{
    /// <summary>Old 是空的代表套件工具沒有列出現在的版本（dnf、yum）。</summary>
    internal sealed record Package(string Name, string Old, string New, bool Security);

    const string UpdateMark = "omnihost-updates", SecurityMark = "omnihost-security";

    /// <summary>Debian、Ubuntu 用 apt，RHEL 系列用 dnf 或 yum；-C 是只用快取。最多等 10 秒。</summary>
    const string Updates = "timeout -s KILL 10 sh -c 'export LC_ALL=C; if command -v apt >/dev/null; then apt list --upgradable; " +
        "elif command -v dnf >/dev/null; then dnf -q -C list --upgrades; echo " + SecurityMark + "; dnf -q -C updateinfo list --security; " +
        "elif command -v yum >/dev/null; then yum -q -C list updates; echo " + SecurityMark + "; yum -q -C updateinfo list security; fi 2>/dev/null'";

    // nginx/jammy-updates,jammy-security 1.18.0-6ubuntu14.5 amd64 [upgradable from: 1.18.0-6ubuntu14.4]
    [GeneratedRegex(@"^([^/\s]+)/(\S+) (\S+) \S+ \[upgradable from: ([^\]]+)\]")] private static partial Regex AptLine();
    // kernel.x86_64  5.14.0-503.el9  baseos
    [GeneratedRegex(@"^(\S+)\.(x86_64|noarch|aarch64|i[3-6]86|ppc64le|s390x|armv7hl|riscv64)\s+(\d\S*)\s+\S+$")] private static partial Regex RpmLine();
    // RHSA-2024:1234 Important/Sec. kernel-5.14.0-503.el9.x86_64
    [GeneratedRegex(@"\s(\S+)-[^-\s]+-[^-\s]+\.[^.\s]+$")] private static partial Regex AdvisoryLine();

    /// <summary>安全性更新在前，再依名稱。</summary>
    internal static List<Package> Packages(string output)
    {
        var parts = output.Replace("\r", "").Split(SecurityMark, 2);
        var urgent = parts.Length < 2 ? [] : parts[1].Split('\n').Select(l => AdvisoryLine().Match(l)).Where(m => m.Success).Select(m => m.Groups[1].Value).ToHashSet();
        var found = new List<Package>();
        // 名稱太長時 yum 會把後面的欄位換到下一行，開頭是空白
        foreach (string line in Regex.Replace(parts[0], @"\n[ \t]+", " ").Split('\n').Select(l => l.Trim()))
            if (AptLine().Match(line) is { Success: true } a)
                found.Add(new(a.Groups[1].Value, a.Groups[4].Value, a.Groups[3].Value, a.Groups[2].Value.Split(',').Any(s => s.EndsWith("-security", StringComparison.Ordinal))));
            else if (RpmLine().Match(line) is { Success: true } r)
                found.Add(new(r.Groups[1].Value, "", r.Groups[3].Value, urgent.Contains(r.Groups[1].Value)));
        return [.. found.DistinctBy(p => (p.Name, p.New)).OrderByDescending(p => p.Security).ThenBy(p => p.Name, StringComparer.Ordinal)];
    }

    /// <summary>「12 個套件可以更新，其中 3 個是安全性更新」；一般的顏色，不算要注意。</summary>
    TextBlock UpdateNote(Row row)
    {
        int all = row.Updates.Count, security = row.Updates.Count(p => p.Security);
        string text = security > 0 ? L.F($"{all} 個套件可以更新，其中 {security} 個是安全性更新") : L.F($"{all} 個套件可以更新");
        var note = new TextBlock { FontSize = 12, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
        note.Inlines.Add(Link(row.Server, "updates", text, L.T("按一下看有哪些套件"), true, b => _ = ExpandAsync(b, row.Server, "updates", L.T("可以更新的套件"), null, _ => PackagesView(row.Updates))));
        Color(note, "TextFillColorSecondaryBrush");
        return note;
    }

    static (UIElement, string) PackagesView(List<Package> packages, string? note = null)
    {
        const int shown = 8;
        var view = new StackPanel();
        Grid Line(Package p)
        {
            var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            // 視窗拉寬時欄位不再變寬，名稱和版本才不會離太遠
            foreach (var (width, most) in new[] { (new GridLength(1, GridUnitType.Star), 280), (new GridLength(2, GridUnitType.Star), 520), (new GridLength(80), 80) }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width, MaxWidth = most });
            string[] cells = [p.Name, Versions(p), p.Security ? L.T("安全性") : ""];
            for (int i = 0; i < cells.Length; i++)
            {
                var t = new TextBlock { Text = cells[i], FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 10, 0) };
                t.SetResourceReference(TextBlock.FontFamilyProperty, "CodeFont"); // 三欄同一種字型，上下才會對齊
                if (i == 0) t.ToolTip = cells[i];
                if (i == 1)
                {
                    t.TextWrapping = TextWrapping.Wrap; // 版本放不下就換行，不要切掉
                    MarkChange(t, p);
                }
                if (i > 0) Color(t, i == 1 ? "TextFillColorSecondaryBrush" : "SystemFillColorCautionBrush");
                Grid.SetColumn(t, i);
                grid.Children.Add(t);
            }
            return grid;
        }
        foreach (var p in packages.Take(shown)) view.Children.Add(Line(p));
        if (packages.Count > shown)
        {
            var link = new Hyperlink(new Run(L.F($"再列出其他 {packages.Count - shown} 個")));
            link.SetResourceReference(TextElement.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
            var more = new TextBlock(link) { FontSize = 12.5, Margin = new Thickness(0, 4, 0, 2), HorizontalAlignment = HorizontalAlignment.Left };
            link.Click += (_, _) =>
            {
                int at = view.Children.IndexOf(more);
                view.Children.RemoveAt(at);
                foreach (var p in packages.Skip(shown)) view.Children.Insert(at++, Line(p));
            };
            view.Children.Add(more);
        }
        if (note != "") view.Children.Add(Note(note ?? L.T("這是主機上次檢查更新的結果，可能不是最新的。")));
        return (view, string.Join("\n", packages.Select(p => p.Name + "\t" + Versions(p) + (p.Security ? "\t" + L.T("安全性") : ""))));
    }

    /// <summary>兩個版本號通常只差一小段，把那一段標出來。</summary>
    static void MarkChange(TextBlock t, Package p)
    {
        if (p.Old.Length == 0 || p.Old == p.New) return;
        var (start, end) = Difference(p.Old, p.New);
        Run Part(string version, bool isNew)
        {
            var run = new Run(version[start..^end]);
            run.SetResourceReference(TextElement.ForegroundProperty, isNew ? "SystemFillColorSuccessBrush" : "TextFillColorPrimaryBrush");
            if (!isNew) return run;
            run.FontWeight = FontWeights.Bold;
            run.SetResourceReference(TextElement.BackgroundProperty, "SystemFillColorSuccessBackgroundBrush");
            return run;
        }
        t.Inlines.Clear();
        t.Inlines.AddRange(new[] { new Run(p.Old[..start]), Part(p.Old, false), new Run(p.Old[^end..] + " → " + p.New[..start]), Part(p.New, true), new Run(p.New[^end..]) });
    }

    /// <summary>開頭與結尾各有幾個字相同；一串數字或字母當成一個，129 和 159 整個算不同。</summary>
    internal static (int Start, int End) Difference(string a, string b)
    {
        string[] Parts(string s) => [.. VersionPart().Matches(s).Select(m => m.Value)];
        string[] x = Parts(a), y = Parts(b);
        int most = Math.Min(x.Length, y.Length), start = 0, end = 0;
        while (start < most && x[start] == y[start]) start++;
        while (end < most - start && x[^(end + 1)] == y[^(end + 1)]) end++;
        return (x.Take(start).Sum(s => s.Length), x.TakeLast(end).Sum(s => s.Length));
    }

    [GeneratedRegex(@"[0-9]+|[A-Za-z]+|.", RegexOptions.Singleline)] private static partial Regex VersionPart();

    static string Versions(Package p) => (p.Old.Length > 0 ? p.Old + " → " : "") + p.New;
}
