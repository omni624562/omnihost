using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace OmniHost;

/// <summary>搜尋設定用的附加屬性：每一項的同義詞，以及把符合的文字標出來。</summary>
public static class SettingSearch
{
    /// <summary>名稱和說明以外，也找得到這一項的詞；中英文都寫，不分介面語言。</summary>
    public static readonly DependencyProperty WordsProperty = DependencyProperty.RegisterAttached("Words", typeof(string), typeof(SettingSearch), new PropertyMetadata(""));
    public static string GetWords(DependencyObject o) => (string)o.GetValue(WordsProperty);
    public static void SetWords(DependencyObject o, string value) => o.SetValue(WordsProperty, value);

    /// <summary>只在搜尋結果出現的卡片。</summary>
    public static readonly DependencyProperty OnlyProperty = DependencyProperty.RegisterAttached("Only", typeof(bool), typeof(SettingSearch), new PropertyMetadata(false));
    public static bool GetOnly(DependencyObject o) => (bool)o.GetValue(OnlyProperty);
    public static void SetOnly(DependencyObject o, bool value) => o.SetValue(OnlyProperty, value);

    /// <summary>TextBlock 的文字，搜尋時標出符合的部分。</summary>
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached("Text", typeof(string), typeof(SettingSearch), new PropertyMetadata(null, Draw));
    public static string? GetText(DependencyObject o) => (string?)o.GetValue(TextProperty);
    public static void SetText(DependencyObject o, string? value) => o.SetValue(TextProperty, value);

    /// <summary>正在搜尋的詞；設在最外層，裡面的文字都會跟著標。</summary>
    public static readonly DependencyProperty TermsProperty = DependencyProperty.RegisterAttached("Terms", typeof(string[]), typeof(SettingSearch),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits, Draw));
    public static string[]? GetTerms(DependencyObject o) => (string[]?)o.GetValue(TermsProperty);
    public static void SetTerms(DependencyObject o, string[]? value) => o.SetValue(TermsProperty, value);

    public static bool Match(string text, string[] terms) => terms.All(t => Has(text, t));

    /// <summary>中文通常不打空白：「深色模式」拆成「深色」「模式」都有也算。</summary>
    static bool Has(string text, string term) => text.Contains(term, StringComparison.CurrentCultureIgnoreCase) ||
        term.Any(c => c > '\u2E80') && Enumerable.Range(2, Math.Max(0, term.Length - 3)).Any(i => text.Contains(term[..i], StringComparison.CurrentCultureIgnoreCase) && Has(text, term[i..]));

    /// <summary>要標出來的範圍（起點、長度），依序且不重疊。</summary>
    internal static List<(int Start, int Length)> Marks(string text, string[] terms)
    {
        var marks = new List<(int, int)>();
        for (int i = 0; i < text.Length; i++)
        {
            int length = terms.Where(t => string.Compare(text, i, t, 0, t.Length, StringComparison.CurrentCultureIgnoreCase) == 0).Select(t => t.Length).DefaultIfEmpty().Max();
            if (length == 0) continue;
            marks.Add((i, length));
            i += length - 1;
        }
        return marks;
    }

    static void Draw(DependencyObject o, DependencyPropertyChangedEventArgs e)
    {
        if (o is not TextBlock block || GetText(o) is not { } text) return;
        if (GetTerms(o) is not { } terms) { block.Text = text; return; }
        block.Inlines.Clear();
        int at = 0;
        foreach (var (start, length) in Marks(text, terms))
        {
            if (start > at) block.Inlines.Add(new Run(text[at..start]));
            var mark = new Run(text.Substring(start, length)) { FontWeight = FontWeights.Bold };
            mark.SetResourceReference(TextElement.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
            mark.SetResourceReference(TextElement.BackgroundProperty, "MenuCurrentBrush");
            block.Inlines.Add(mark);
            at = start + length;
        }
        if (at < text.Length) block.Inlines.Add(new Run(text[at..]));
    }
}
