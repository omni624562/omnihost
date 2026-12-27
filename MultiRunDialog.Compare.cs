using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;

namespace OmniHost;

/// <summary>多台結果的比對（相同的歸成一組，標出不同的行）與匯出。</summary>
public partial class MultiRunDialog
{
    /// <summary>結果相同的一組。Code 是 null 代表沒有執行完，原因在 Output。</summary>
    internal sealed record Same(List<ServerProfile> Servers, int? Code, string Output);

    static bool _compare; // 比對模式，程式結束前記住
    string _command = "", _summary = "";
    DateTime _ranAt;

    bool Comparing => _compare && _files == null && _cts == null && _done.Count > 1;

    /// <summary>執行完的排前面，再依台數多到少；第一組就是其他組比對的對象。</summary>
    internal List<Same> Grouped() =>
        [.. _done.GroupBy(d => (d.Code, Output: d.Output.ReplaceLineEndings("\n").TrimEnd()))
                 .Select(g => new Same([.. g.Select(d => d.Server)], g.Key.Code, g.Key.Output))
                 .OrderBy(g => g.Code == null).ThenByDescending(g => g.Servers.Count)];

    static string GroupTitle(List<Same> groups, Same g) => g == groups[0] && g.Servers.Count > 1 ? L.F($"{g.Servers.Count} 台相同") : L.F($"{g.Servers.Count} 台不同");

    static string Compared(List<Same> groups)
    {
        int same = groups[0].Servers.Count, all = groups.Sum(g => g.Servers.Count);
        return groups.Count == 1 ? L.T("結果全部相同") : same == 1 ? L.T("每台的結果都不同") : L.F($"{same} 台相同") + L.T("、") + L.F($"{all - same} 台不同");
    }

    static string StatusOf(int? code) => code switch { 0 => L.T("✓ 成功"), { } c => L.F($"✕ 結束代碼 {c}"), null => L.T("✕ 沒有成功") };

    void ShowGroups()
    {
        Groups.Children.Clear();
        var groups = Grouped();
        Summary.Text = _summary + " · " + Compared(groups);
        // 沒有兩台相同時，沒有「多數」可以比，不標顏色
        var usual = groups[0].Servers.Count > 1 ? groups[0].Output.Split('\n') : null;
        foreach (var g in groups) Groups.Children.Add(NewGroup(GroupTitle(groups, g), g, g == groups[0] ? null : usual));
    }

    Border NewGroup(string title, Same g, string[]? usual)
    {
        var status = new TextBlock { Text = StatusOf(g.Code), FontSize = 12, Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        status.SetResourceReference(TextBlock.ForegroundProperty, g.Code == 0 ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush");
        DockPanel.SetDock(status, Dock.Right);
        var names = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
        foreach (var s in g.Servers)
        {
            var chip = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Padding = new Thickness(9, 1, 9, 2), Margin = new Thickness(0, 2, 6, 2), ToolTip = s.Address,
                                    Child = new TextBlock { Text = s.DisplayName, FontSize = 12, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis } };
            chip.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
            chip.SetResourceReference(Border.BackgroundProperty, "ControlFillColorDefaultBrush");
            names.Children.Add(chip);
        }
        var head = new Border { MinHeight = 36, Padding = new Thickness(12, 4, 4, 4), CornerRadius = new CornerRadius(7, 7, 0, 0), Child = new DockPanel { Children = { status, names } } };
        head.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
        var body = new StackPanel { Children = { head } };

        var lines = g.Output.Split('\n');
        var text = new RichTextBox { Style = (Style)FindResource("PlainRich"), Document = Marked(g.Output.Length > 0 ? lines : [L.T("（沒有輸出）")], g.Code == null ? null : usual) };
        AutomationProperties.SetName(text, title + L.T("：") + string.Join(L.T("、"), g.Servers.Select(s => s.DisplayName)));
        body.Children.Add(text);
        if (usual != null && g.Code != null)
        {
            // 多出來或改過的行已經標了顏色；比多數少的行在這裡看不到，要另外說明
            var gone = usual.Except(lines).Where(l => l.Trim().Length > 0).ToList();
            if (gone.Count > lines.Except(usual).Count())
            {
                var note = new TextBlock { Text = L.F($"和最多台的那一組相比，有 {gone.Count} 行不在這裡"), FontSize = 12, Margin = new Thickness(12, 0, 12, 8),
                                           ToolTip = string.Join("\n", gone.Take(20)) + (gone.Count > 20 ? "\n…" : "") };
                note.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
                body.Children.Add(note);
            }
        }
        var frame = new Border { Child = body, Margin = new Thickness(0, 0, 10, 10), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
        frame.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
        frame.SetResourceReference(Border.BackgroundProperty, "ControlFillColorDefaultBrush");
        return frame;
    }

    /// <summary>連續的行合成一段；多數那一組沒有的行加底色。</summary>
    FlowDocument Marked(string[] lines, string[]? usual)
    {
        var known = usual?.ToHashSet();
        // RichTextBox 一定會在左右各留 5，所以段落只留 7，和標題對齊
        var doc = new FlowDocument { FontSize = 12, TextAlignment = TextAlignment.Left };
        doc.SetResourceReference(FlowDocument.FontFamilyProperty, "CodeFont");
        doc.SetResourceReference(FlowDocument.ForegroundProperty, "TextFillColorPrimaryBrush");
        for (int i = 0; i < lines.Length;)
        {
            bool Differs(string line) => known != null && !known.Contains(line);
            bool mark = Differs(lines[i]);
            int start = i;
            while (i < lines.Length && Differs(lines[i]) == mark) i++;
            var p = new Paragraph(new Run(string.Join("\n", lines[start..i]))) { Margin = new Thickness(0), Padding = new Thickness(mark ? 4 : 7, 1, 7, 1) };
            if (mark)
            {
                p.BorderThickness = new Thickness(3, 0, 0, 0);
                p.SetResourceReference(Block.BorderBrushProperty, "SystemFillColorCautionBrush");
                p.SetResourceReference(TextElement.BackgroundProperty, "SystemFillColorCautionBackgroundBrush");
            }
            doc.Blocks.Add(p);
        }
        // 不換行：至少和最長的一行同寬，放不下時左右捲動
        string longest = lines.MaxBy(l => l.Length) ?? "";
        var size = new System.Windows.Media.FormattedText(longest, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new System.Windows.Media.Typeface((System.Windows.Media.FontFamily)FindResource("CodeFont"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 12, System.Windows.Media.Brushes.Black, 1);
        doc.MinPageWidth = Math.Min(size.WidthIncludingTrailingWhitespace + 30, 20000);
        return doc;
    }

    /// <summary>匯出的內容：和畫面上的比對相同，相同的結果只寫一次。</summary>
    internal string ExportText()
    {
        var groups = Grouped();
        var text = new StringBuilder(L.T("# 多台主機的執行結果")).Append("\n\n");
        text.Append("- ").Append(_ranAt.ToString("yyyy/MM/dd HH:mm")).Append("\n- ").Append(_summary);
        if (_done.Count > 1) text.Append(" · ").Append(Compared(groups));
        text.Append("\n\n").Append(AiPanel.Fence(_command));
        foreach (var g in groups)
        {
            if (_done.Count > 1) text.Append("## ").Append(GroupTitle(groups, g)).Append("\n\n");
            text.Append(string.Join(L.T("、"), g.Servers.Select(s => s.DisplayName))).Append(" · ").Append(StatusOf(g.Code)).Append("\n\n");
            text.Append(AiPanel.Fence(g.Output.Length > 0 ? g.Output : L.T("（沒有輸出）")));
        }
        return text.ToString().TrimEnd() + "\n";
    }

    void Export_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { Title = L.T("匯出執行結果"), Filter = "Markdown (*.md)|*.md", FileName = $"OmniHost {_ranAt:yyyyMMdd-HHmm}.md" };
        if (dlg.ShowDialog(this) != true) return;
        try { System.IO.File.WriteAllText(dlg.FileName, ExportText()); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, L.T("匯出執行結果"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
