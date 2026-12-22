using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Markup;

namespace RemoteHub;

/// <summary>
/// 介面語言。程式裡直接寫中文原文，顯示時用原文去查語言檔（Lang\*.json，內嵌在程式裡）；查不到就顯示中文。
/// 要加新語言：多一個 Lang\代碼.json、在 Languages 加一項、設定選單加一項。語言在啟動時決定，改了要重新啟動才生效。
/// </summary>
static class L
{
    /// <summary>有語言檔的語言（繁體中文是原文，不需要語言檔）。</summary>
    static readonly string[] Languages = ["en"];

    /// <summary>使用者的選擇："" = 跟隨 Windows、"zh-TW"、"en"（設定檔第 13 行）。</summary>
    public static readonly string Setting = ReadSetting();

    /// <summary>語言檔原始內容（終端機網頁也用這份）；繁體中文時是空的物件。</summary>
    public static readonly string Json = LoadJson(Setting);

    static readonly Dictionary<string, string> Map = JsonSerializer.Deserialize<Dictionary<string, string>>(Json)!;

    static string ReadSetting()
    {
        // 有設定檔但沒有這一行：加入語言功能之前就在用的，維持原本的繁體中文；全新安裝才跟隨 Windows
        try { return File.ReadAllLines(AppPaths.File("settings.txt")) is { Length: >= 13 } s && s[0] == "v2" ? s[12].Trim() : "zh-TW"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    static string LoadJson(string setting)
    {
        // 跟隨 Windows：中文用繁體中文，其他語言用英文
        string lang = setting.Length > 0 ? setting : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? "zh-TW" : "en";
        if (!Languages.Contains(lang)) return "{}";
        using var stream = typeof(L).Assembly.GetManifestResourceStream($"RemoteHub.Lang.{lang}.json")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>翻譯一句話。同一個詞有不同意思時，原文後面加「@@說明」區分，顯示時會去掉。</summary>
    public static string T(string text) => Map.TryGetValue(text, out var t) ? t : text.Split("@@")[0];

    /// <summary>
    /// 翻譯含變數的句子：$"{n} 台" 用 "{0} 台" 去查。
    /// 譯文可寫成「單數||複數」，依第一個整數變數選用（英文的 1 server／2 servers）。
    /// </summary>
    public static string F(FormattableString text)
    {
        string format = T(text.Format);
        if (format.Split("||") is [var one, var many])
            format = text.GetArguments().OfType<int>().FirstOrDefault() == 1 ? one : many;
        return string.Format(CultureInfo.CurrentCulture, format, text.GetArguments());
    }
}

/// <summary>XAML 裡的翻譯：Text="{local:T '伺服器'}"。</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension(string text) : MarkupExtension
{
    [ConstructorArgument("text")] public string Text { get; set; } = text;
    public override object ProvideValue(IServiceProvider serviceProvider) => L.T(Text);
}
