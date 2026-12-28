using System.Text;

namespace OmniHost;

/// <summary>比較兩個文字檔，一行一行對起來。</summary>
static class TextDiff
{
    /// <summary>左右對照的一列；行號從 0 開始，-1 = 那一邊沒有這一行。</summary>
    internal readonly record struct Row(int Left, int Right, bool Same);

    /// <summary>不同的行超過這麼多就不找最好的對法，只依行號對照（時間和記憶體是平方成長）。</summary>
    internal const int MaxEdits = 2000;

    /// <summary>左右對照的每一列。rough = 差異太多，中間只依行號對照。</summary>
    public static List<Row> Compare(string[] a, string[] b, out bool rough)
    {
        int head = 0, tail = 0, shorter = Math.Min(a.Length, b.Length);
        while (head < shorter && a[head] == b[head]) head++;
        while (tail < shorter - head && a[^(tail + 1)] == b[^(tail + 1)]) tail++;
        // 同樣的行換成同一個數字，比較時不用一直比字串
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        int Id(string line) => ids.TryGetValue(line, out int id) ? id : ids[line] = ids.Count;
        var same = Matches([.. a[head..^tail].Select(Id)], [.. b[head..^tail].Select(Id)]);
        rough = same == null;

        var rows = new List<Row>();
        for (int i = 0; i < head; i++) rows.Add(new(i, i, true));
        int left = head, right = head, leftEnd = a.Length - tail, rightEnd = b.Length - tail;
        // 兩個相同的行中間：改過的左右並排，多出來的那幾行另一邊留空
        void Between(int l, int r)
        {
            for (; left < l || right < r;) rows.Add(new(left < l ? left++ : -1, right < r ? right++ : -1, false));
        }
        foreach (var (l, r) in same ?? [])
        {
            Between(head + l, head + r);
            rows.Add(new(left++, right++, true));
        }
        Between(leftEnd, rightEnd);
        for (int i = 0; i < tail; i++) rows.Add(new(leftEnd + i, rightEnd + i, true));
        return rows;
    }

    /// <summary>Myers 的最短差異：回傳兩邊相同的行（照順序）；差異太多時是 null。</summary>
    static List<(int, int)>? Matches(int[] a, int[] b)
    {
        int n = a.Length, m = b.Length, max = Math.Min(n + m, MaxEdits), o = max + 1;
        var v = new int[2 * max + 3];
        var trace = new List<int[]>();
        for (int d = 0; d <= max; d++)
        {
            trace.Add(v[(o - d - 1)..(o + d + 2)]); // 這一輪開始前的樣子，往回找路徑時用
            for (int k = -d; k <= d; k += 2)
            {
                int x = k == -d || k != d && v[o + k - 1] < v[o + k + 1] ? v[o + k + 1] : v[o + k - 1] + 1;
                while (x < n && x - k < m && a[x] == b[x - k]) x++;
                v[o + k] = x;
                if (x >= n && x - k >= m) return Back(trace, n, m);
            }
        }
        return null;
    }

    static List<(int, int)> Back(List<int[]> trace, int x, int y)
    {
        var found = new List<(int, int)>();
        for (int d = trace.Count - 1; d >= 0; d--)
        {
            int k = x - y;
            int At(int i) => trace[d][i + d + 1];
            int from = k == -d || k != d && At(k - 1) < At(k + 1) ? k + 1 : k - 1, px = At(from), py = px - from;
            while (x > px && y > py) found.Add((--x, --y));
            (x, y) = (px, py);
        }
        found.Reverse();
        return found;
    }

    /// <summary>改過的一行裡真正不同的那一段：去掉開頭和結尾相同的字。整行都不同時不標。</summary>
    public static ((int Start, int Length) Left, (int Start, int Length) Right) Changed(string a, string b)
    {
        int head = 0, tail = 0, shorter = Math.Min(a.Length, b.Length);
        while (head < shorter && a[head] == b[head]) head++;
        while (tail < shorter - head && a[^(tail + 1)] == b[^(tail + 1)]) tail++;
        if (head > 0 && char.IsHighSurrogate(a[head - 1])) head--; // 不把一個字拆成兩半
        if (tail > 0 && char.IsLowSurrogate(a[^tail])) tail--;
        return string.IsNullOrWhiteSpace(a[..head] + a[^tail..]) ? default : ((head, a.Length - head - tail), (head, b.Length - head - tail));
    }

    public static string[] Lines(string text)
    {
        var lines = text.Split('\n');
        if (lines[^1].Length == 0) lines = lines[..^1]; // 最後的換行不算多一行
        for (int i = 0; i < lines.Length; i++) if (lines[i].EndsWith('\r')) lines[i] = lines[i][..^1];
        return lines;
    }

    static TextDiff() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>有 BOM 照 BOM，再試 UTF-8、Big5；都不是就一個位元組一個字，不同的內容才不會看起來相同。</summary>
    public static string Decode(byte[] data)
    {
        if (data is [0xFF, 0xFE, ..]) return Encoding.Unicode.GetString(data, 2, data.Length - 2);
        if (data is [0xFE, 0xFF, ..]) return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
        if (data is [0xEF, 0xBB, 0xBF, ..]) data = data[3..];
        foreach (int page in new[] { 65001, 950 })
            try { return Encoding.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(data); }
            catch (DecoderFallbackException) { }
        return Encoding.Latin1.GetString(data);
    }
}
