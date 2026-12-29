using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace OmniHost;

/// <summary>主機總覽：Docker 或 Podman 的容器。只查詢，不啟動、停止或刪除。</summary>
public partial class OverviewDialog
{
    /// <summary>照要注意的程度排列。Bad = 健康檢查失敗、一直重新啟動或停不掉；Failed = 停止，而且不是正常結束。</summary>
    internal enum ContainerState { Bad, Failed, Running, Stopped }

    /// <param name="Engine">docker 或 podman。</param>
    /// <param name="Status">主機回報的原文，例如「Up 3 days (unhealthy)」。</param>
    internal sealed record Container(string Engine, string Id, string Name, string Image, string Status)
    {
        public int? ExitCode => Exited().Match(Status) is { Success: true } m && int.TryParse(m.Groups[1].Value, out int code) ? code : null;
        public ContainerState State => Status.Contains("(unhealthy)") || Status.StartsWith("Restarting", StringComparison.Ordinal) || Status.StartsWith("Dead", StringComparison.Ordinal) ? ContainerState.Bad
            : Status.StartsWith("Up", StringComparison.Ordinal) ? ContainerState.Running
            : ExitCode is null or 0 or 130 or 143 ? ContainerState.Stopped : ContainerState.Failed; // 130、143 = 收到停止的訊號後結束
        /// <summary>剛啟動的還不能確定好了：一直重新啟動的容器，查的時候可能剛好在執行。</summary>
        public bool Settled => State == ContainerState.Running && !Status.Contains("second") && !Status.Contains("(health: starting)") || State == ContainerState.Stopped;
    }

    const string ContainerMark = "omnihost-containers", Engine = "omnihost-engine";

    /// <summary>有 docker 或 podman 才查，各最多等 5 秒。帳號沒有權限時不會改用 sudo。內容固定，不含使用者或遠端給的文字。</summary>
    const string ContainersCommand = "sh -c 'for c in docker podman; do command -v $c >/dev/null 2>&1 || continue; echo \"" + Engine + " $c\"; " +
                                     "LC_ALL=C timeout -s KILL 5 $c ps -a --format \"{{.ID}}|{{.Names}}|{{.Image}}|{{.Status}}\" 2>&1 | head -n 500; done'";

    /// <summary>最近 100 行記錄。編號是主機回報的，ParseContainers 只收十六進位的字。</summary>
    internal static string LogsCommand(Container c) => $"sh -c 'timeout -s KILL 20 {c.Engine} logs --tail 100 {c.Id} 2>&1'";

    [GeneratedRegex("^[0-9a-f]{6,64}$")] private static partial Regex ContainerId();
    [GeneratedRegex(@"^Exited \((-?\d+)\)")] private static partial Regex Exited();
    [GeneratedRegex(@"(\d+|Less than a|About an?) (second|minute|hour|day|week|month|year)s?")] private static partial Regex Age();

    internal static List<Container>? ParseContainers(string output)
    {
        string engine = "";
        var found = new List<Container>();
        foreach (string line in output.Split('\n').Select(l => l.Trim()))
        {
            if (line is Engine + " docker" or Engine + " podman") engine = line[(Engine.Length + 1)..];
            else if (engine.Length > 0 && line.Split('|') is [var id, var name, var image, var status] && ContainerId().IsMatch(id)) found.Add(new(engine, id, name, image, status));
        }
        // 有些主機的 docker 其實就是 podman：同一個容器只列一次
        return found.Count > 0 ? [.. found.DistinctBy(c => c.Id).OrderBy(c => c.State).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)] : null;
    }

    static bool Denied(string output) => output.Contains(Engine) && output.Contains("permission denied", StringComparison.OrdinalIgnoreCase);

    TextBlock? ContainerNote(Row row)
    {
        var note = new TextBlock { FontSize = 12, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
        Color(note, "TextFillColorSecondaryBrush");
        if (row.Containers is not { } list)
        {
            if (!row.ContainersDenied) return null;
            note.Text = L.T("沒有權限查詢容器");
            note.ToolTip = L.T("這個帳號不能使用 Docker 或 Podman。要查的話請主機的管理員開放權限；加入 docker 群組等於給了 root 權限，請先確認。");
            return note;
        }
        int bad = list.Count(c => c.State == ContainerState.Bad), running = list.Count(c => c.State == ContainerState.Running), stopped = list.Count - bad - running;
        string text = string.Join(L.T("，"), new[] { running > 0 ? L.F($"{running} 個執行中") : "", bad > 0 ? L.F($"{bad} 個異常") : "", stopped > 0 ? L.F($"{stopped} 個停止") : "" }.Where(t => t.Length > 0));
        bool attention = list.Any(c => c.State <= ContainerState.Failed);
        note.Inlines.Add(Link(row.Server, "containers", (attention ? "⚠ " : "") + L.T("容器：") + text, L.T("按一下看有哪些容器"), true, b => OpenContainers(b, row.Server, list)));
        if (attention) Color(note, "SystemFillColorCautionBrush");
        return note;
    }

    void OpenContainers(Button button, ServerProfile server, List<Container> list) =>
        _ = ExpandAsync(button, server, "containers", L.F($"容器（{string.Join(L.T("、"), list.Select(c => c.Engine == "docker" ? "Docker" : "Podman").Distinct())}）"), null, _ => ContainersView(server, list));

    (UIElement, string) ContainersView(ServerProfile server, List<Container> list)
    {
        const int shown = 12;
        var view = new StackPanel();
        Grid Line(Container c)
        {
            var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            foreach (var (width, most) in new[] { (new GridLength(1, GridUnitType.Star), 260), (new GridLength(1.2, GridUnitType.Star), 340), (new GridLength(1.2, GridUnitType.Star), 300), (new GridLength(60), 60) }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width, MaxWidth = most });
            string[] cells = [c.Name, c.Image, StateText(c), ""];
            for (int i = 0; i < cells.Length; i++)
            {
                var t = new TextBlock { Text = cells[i], FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 10, 0) };
                if (i < 3) t.ToolTip = i == 2 ? c.Status : cells[i];
                if (i < 2) t.SetResourceReference(TextBlock.FontFamilyProperty, "CodeFont");
                if (i is 1 or 2) Color(t, i == 1 || c.State >= ContainerState.Running ? "TextFillColorSecondaryBrush" : c.State == ContainerState.Bad ? "SystemFillColorCriticalBrush" : "SystemFillColorCautionBrush");
                if (i == 3)
                {
                    var link = PanelLink(L.T("記錄"), () => OpenLogs(server, c, list));
                    System.Windows.Automation.AutomationProperties.SetName(link, L.F($"{c.Name} 最近的記錄"));
                    t.Inlines.Add(link);
                }
                Grid.SetColumn(t, i);
                grid.Children.Add(t);
            }
            return grid;
        }
        foreach (var c in list.Take(shown)) view.Children.Add(Line(c));
        if (list.Count > shown)
        {
            TextBlock? more = null;
            more = new TextBlock(PanelLink(L.F($"再列出其他 {list.Count - shown} 個"), () =>
            {
                int at = view.Children.IndexOf(more);
                view.Children.RemoveAt(at);
                foreach (var c in list.Skip(shown)) view.Children.Insert(at++, Line(c));
            })) { FontSize = 12.5, Margin = new Thickness(0, 4, 0, 2), HorizontalAlignment = HorizontalAlignment.Left };
            view.Children.Add(more);
        }
        view.Children.Add(Note(L.T("只查詢，不會啟動或停止容器。")));
        return (view, string.Join("\n", list.Select(c => c.Name + "\t" + c.Image + "\t" + StateText(c))));
    }

    static Hyperlink PanelLink(string text, Action click)
    {
        var link = new Hyperlink(new Run(text));
        link.SetResourceReference(TextElement.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        link.Click += (_, _) => click();
        return link;
    }

    /// <summary>記錄取代原本的清單，上面有連結可以回去。</summary>
    void OpenLogs(ServerProfile server, Container c, List<Container> list)
    {
        if (Rows.Children.OfType<Button>().FirstOrDefault(b => b.Tag == server) is not { } button) return;
        Collapse(server);
        var back = new TextBlock(PanelLink("‹ " + L.T("回到容器清單"), () =>
        {
            if (Rows.Children.OfType<Button>().FirstOrDefault(b => b.Tag == server) is not { } row) return;
            Collapse(server);
            OpenContainers(row, server, list);
        })) { FontSize = 12.5, Margin = new Thickness(0, 0, 0, 4), HorizontalAlignment = HorizontalAlignment.Left };
        _ = ExpandAsync(button, server, "logs:" + c.Id, L.F($"{c.Name} 最近的記錄"), LogsCommand(c), r => (Mono(r.Output.Length > 0 ? r.Output : L.T("（沒有輸出）")), r.Output), back);
    }

    /// <summary>主機回報的是英文，換成看得懂的說明；看不懂的就照原文。</summary>
    internal static string StateText(Container c)
    {
        string age = "";
        if (Age().Match(c.Status) is { Success: true } m)
        {
            int n = int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int v) ? v : 1;
            age = m.Groups[2].Value switch
            {
                "second" => L.F($"{n} 秒"), "minute" => L.F($"{n} 分鐘"), "hour" => L.F($"{n} 小時"), "day" => L.F($"{n} 天"), "week" => L.F($"{n} 週"), "month" => L.F($"{n} 個月"), _ => L.F($"{n} 年"),
            };
        }
        if (c.Status.StartsWith("Restarting", StringComparison.Ordinal)) return L.T("異常 · 一直重新啟動");
        if (c.Status.StartsWith("Up", StringComparison.Ordinal))
            return c.State == ContainerState.Bad ? L.T("異常 · 健康檢查失敗") + (age.Length > 0 ? " · " + L.F($"已執行 {age}") : "")
                : (c.Status.Contains("(Paused)") ? L.T("暫停") : L.T("執行中")) + (age.Length > 0 ? " · " + age : "");
        if (c.ExitCode is { } code) return L.F($"停止（結束代碼 {code}）") + (age.Length > 0 ? " · " + L.F($"{age}前") : "");
        return c.Status is "Created" ? L.T("還沒啟動過") : c.Status;
    }
}
