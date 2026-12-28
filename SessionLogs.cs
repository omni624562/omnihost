using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace OmniHost;

/// <summary>在這台電腦的工作階段記錄（終端機輸出的文字檔）裡找字。</summary>
static partial class SessionLogs
{
    /// <summary>一個記錄檔。Host 是檔名裡的伺服器名稱。</summary>
    public sealed record LogFile(string Path, string Host, DateTime Start, DateTime End);
    /// <summary>找到的檔案；Lines 是符合的行（從 0 開始）。</summary>
    public sealed record Hit(LogFile File, List<int> Lines);

    /// <summary>超過這麼大的檔案只找前面這一段。</summary>
    internal const int MaxChars = 20_000_000;

    [GeneratedRegex(@"^(.+)_(\d{8}_\d{6})(?:_\d+)?$")] private static partial Regex LogName();

    /// <summary>全部的記錄檔，新的在前；不是 OmniHost 存的檔案不算。</summary>
    public static List<LogFile> List(string folder)
    {
        var files = new List<LogFile>();
        if (!Directory.Exists(folder)) return files;
        FileInfo[] all;
        try { all = new DirectoryInfo(folder).GetFiles("*.txt"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return files; }
        foreach (var f in all)
            if (LogName().Match(Path.GetFileNameWithoutExtension(f.Name)) is { Success: true } m &&
                DateTime.TryParseExact(m.Groups[2].Value, "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
                files.Add(new(f.FullName, m.Groups[1].Value, start, f.LastWriteTime));
        return [.. files.OrderByDescending(f => f.Start)];
    }

    /// <summary>讀全部的行。正在記錄中的檔案也讀得到。</summary>
    public static string[] Read(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        var lines = new List<string>();
        for (int size = 0; size < MaxChars && reader.ReadLine() is { } line; size += line.Length + 1) lines.Add(line);
        return [.. lines];
    }

    /// <summary>不分大小寫找一段字。讀不到的檔案略過。</summary>
    public static List<Hit> Search(IEnumerable<LogFile> files, string text, CancellationToken ct)
    {
        var hits = new List<Hit>();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            string[] lines;
            try { lines = Read(file.Path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            var found = Enumerable.Range(0, lines.Length).Where(i => lines[i].Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
            if (found.Count > 0) hits.Add(new(file, found));
        }
        return hits;
    }

    /// <summary>一行裡每一個符合的位置。</summary>
    public static List<(int Start, int Length)> Marks(string line, string text)
    {
        var marks = new List<(int, int)>();
        for (int at = 0; text.Length > 0 && (at = line.IndexOf(text, at, StringComparison.OrdinalIgnoreCase)) >= 0; at += text.Length) marks.Add((at, text.Length));
        return marks;
    }
}
