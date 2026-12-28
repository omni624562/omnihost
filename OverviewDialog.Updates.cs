using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace OmniHost;

/// <summary>主機總覽：可以更新的套件。只看主機上次檢查更新的結果，不連到套件來源，也不更新。</summary>
public partial class OverviewDialog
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

    static (UIElement, string) PackagesView(List<Package> packages)
    {
        const int shown = 8;
        var view = new StackPanel();
        foreach (var p in packages.Take(shown))
        {
            var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            foreach (var width in new[] { new GridLength(1, GridUnitType.Star), new GridLength(1.7, GridUnitType.Star), new GridLength(80) }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            string[] cells = [p.Name, Versions(p), p.Security ? L.T("安全性") : ""];
            for (int i = 0; i < cells.Length; i++)
            {
                var t = new TextBlock { Text = cells[i], FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 10, 0) };
                if (i < 2) { t.ToolTip = cells[i]; t.SetResourceReference(TextBlock.FontFamilyProperty, "CodeFont"); }
                if (i > 0) Color(t, i == 1 ? "TextFillColorSecondaryBrush" : "SystemFillColorCautionBrush");
                Grid.SetColumn(t, i);
                grid.Children.Add(t);
            }
            view.Children.Add(grid);
        }
        view.Children.Add(Note((packages.Count > shown ? L.F($"另外還有 {packages.Count - shown} 個。") : "") + L.T("這是主機上次檢查更新的結果，可能不是最新的。")));
        return (view, string.Join("\n", packages.Select(p => p.Name + "\t" + Versions(p) + (p.Security ? "\t" + L.T("安全性") : ""))));
    }

    static string Versions(Package p) => (p.Old.Length > 0 ? p.Old + " → " : "") + p.New;
}
