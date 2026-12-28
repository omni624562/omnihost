using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;

namespace OmniHost;

/// <summary>要比較的一個檔案：在哪一台、路徑、修改時間和內容。</summary>
public sealed record DiffFile(string Where, string Path, DateTime Time, byte[] Data);

/// <summary>左右對照兩個文字檔。只顯示，不更改檔案。</summary>
public partial class FileDiffDialog : Window
{
    /// <summary>畫面上的一列；Left、Right 是 null 代表那一邊沒有這一行。Skipped 有字時是「省略了幾行」。</summary>
    public sealed class Line(string leftNumber, Marked? left, string rightNumber, Marked? right, bool same, string skipped = "") // 不用 record：兩段省略的行數一樣時不能當成同一列
    {
        public string LeftNumber { get; } = leftNumber;
        public string RightNumber { get; } = rightNumber;
        public Marked? Left { get; } = left;
        public Marked? Right { get; } = right;
        public bool Same { get; } = same;
        public string Skipped { get; } = skipped;
        public bool IsFold => Skipped.Length > 0;
        public string Spoken => IsFold ? Skipped : Same ? Left!.Text : L.T("不同：") + $"{Left?.Text} | {Right?.Text}";
    }

    /// <summary>不同的地方前後各留幾行。</summary>
    const int Near = 3;
    static readonly System.Windows.Media.Brush Red = MarkedText.Solid(0x80, 0xE5, 0x48, 0x4D), Green = MarkedText.Solid(0x80, 0x30, 0xA4, 0x6C);

    readonly string[] _left, _right;
    readonly List<TextDiff.Row> _rows;
    readonly List<int> _starts = []; // 畫面上每一處不同的第一列
    int _current = -1;

    FileDiffDialog(DiffFile left, DiffFile right, string[] a, string[] b, List<TextDiff.Row> rows, bool rough)
    {
        InitializeComponent();
        (_left, _right, _rows) = (a, b, rows);
        string name = FileName(left.Path), other = FileName(right.Path);
        Title = name == other ? L.F($"比較 {name}") : L.F($"比較 {name} 和 {other}");
        Describe(LeftName, left);
        Describe(RightName, right);
        Fill();
        Summary.Text = _starts.Count > 0 ? L.F($"{_starts.Count} 處不同") + (rough ? L.T("（差異太多，只依行號對照）") : "")
            : left.Data.AsSpan().SequenceEqual(right.Data) ? L.T("內容完全相同") : L.T("文字相同，只有換行或編碼不同");
        Moves.Visibility = _starts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => { if (_starts.Count > 0) Go(0); };
    }

    /// <summary>在背景比對，好了才建立視窗。</summary>
    public static async Task<FileDiffDialog> CreateAsync(DiffFile left, DiffFile right)
    {
        var (a, b, rows, rough) = await Task.Run(() =>
        {
            string[] a = TextDiff.Lines(TextDiff.Decode(left.Data)), b = TextDiff.Lines(TextDiff.Decode(right.Data));
            var rows = TextDiff.Compare(a, b, out bool rough);
            return (a, b, rows, rough);
        });
        return new(left, right, a, b, rows, rough);
    }

    static string FileName(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    static void Describe(TextBlock t, DiffFile f)
    {
        t.Inlines.Add(new Run(f.Where) { FontWeight = FontWeights.SemiBold });
        var rest = new Run("  " + f.Time.ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture) + " · " + f.Path);
        rest.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorSecondaryBrush");
        t.Inlines.Add(rest);
        t.ToolTip = f.Path;
    }

    void Fill()
    {
        var lines = new List<Line>();
        _starts.Clear();
        var shown = new bool[_rows.Count];
        for (int i = 0; i < _rows.Count; i++)
            if (OnlyNear.IsChecked != true) shown[i] = true;
            else if (!_rows[i].Same) Array.Fill(shown, true, Math.Max(0, i - Near), Math.Min(_rows.Count, i + Near + 1) - Math.Max(0, i - Near));
        for (int i = 0; i < _rows.Count;)
        {
            int end = i;
            while (end < _rows.Count && !shown[end]) end++;
            if (end - i > 1) { lines.Add(new("", null, "", null, true, L.F($"⋯ 相同的 {end - i} 行"))); i = end; continue; } // 只省一行沒有意義
            if (!_rows[i].Same && (i == 0 || _rows[i - 1].Same)) _starts.Add(lines.Count);
            lines.Add(Of(_rows[i++]));
        }
        List.ItemsSource = lines;
    }

    Line Of(TextDiff.Row r)
    {
        static string Number(int i) => i < 0 ? "" : (i + 1).ToString(CultureInfo.InvariantCulture);
        string? a = r.Left < 0 ? null : _left[r.Left], b = r.Right < 0 ? null : _right[r.Right];
        var (inLeft, inRight) = r.Same || a == null || b == null ? default : TextDiff.Changed(a, b);
        Marked? Text(string? text, (int Start, int Length) mark, System.Windows.Media.Brush brush) => text == null ? null : new(text, mark.Length > 0 ? [mark] : [], brush);
        return new(Number(r.Left), Text(a, inLeft, Red), Number(r.Right), Text(b, inRight, Green), r.Same);
    }

    /// <summary>到第幾處不同；頭尾相接。</summary>
    void Go(int index)
    {
        if (_starts.Count == 0) return;
        _current = (index + _starts.Count) % _starts.Count;
        int at = _starts[_current];
        // 前後幾行也要看得到
        List.UpdateLayout();
        foreach (int i in new[] { Math.Min(at + 8, List.Items.Count - 1), Math.Max(at - Near, 0), at }) List.ScrollIntoView(List.Items[i]);
        List.SelectedIndex = at;
    }

    void Previous_Click(object sender, RoutedEventArgs e) => Go(_current - 1);
    void Next_Click(object sender, RoutedEventArgs e) => Go(_current + 1);

    void OnlyNear_Click(object sender, RoutedEventArgs e)
    {
        Fill();
        Go(Math.Max(_current, 0));
    }

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
        else if (e.Key == Key.F3) Go(_current + (Keyboard.Modifiers == ModifierKeys.Shift ? -1 : 1));
        else return;
        e.Handled = true;
    }
}
