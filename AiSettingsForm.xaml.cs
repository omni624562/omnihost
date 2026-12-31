using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace OmniHost;

/// <summary>AI 助理的設定：雲端（Claude）與地端模型各自開關。金鑰只能更換或刪除，不會顯示出來。按「儲存」才生效。</summary>
public partial class AiSettingsForm : UserControl
{
    bool _forgetClaude;
    string? _forgetLocal; // 按了刪除的那把金鑰的名稱；之後改了網址，還是刪原本那把
    string _loaded = "";

    /// <summary>有還沒儲存的修改。</summary>
    internal bool IsDirty => Entered() != _loaded;
    string Entered() => string.Join("\n", AnswerLanguage.SelectedIndex, ClaudeOn.IsChecked, ClaudeModel.SelectedIndex, LimitBox.Text, ClaudeKey.Password, _forgetClaude,
                                    LocalOn.IsChecked, LocalUrl.Text, LocalModel.Text, LocalKey.Password, _forgetLocal);

    public AiSettingsForm()
    {
        InitializeComponent();
        foreach (var m in AiClient.Models)
        {
            string input = m.Input.ToString("0.##"), output = m.Output.ToString("0.##");
            ClaudeModel.Items.Add(new ComboBoxItem { Content = L.F($"{m.Name}（US${input}／US${output}）"), Tag = m.Id });
        }
        Load();
    }

    internal bool IsDropDownOpen => new[] { AnswerLanguage, ClaudeModel, LocalModel }.Any(b => b.IsDropDownOpen);

    /// <summary>顯示存好的設定，還沒儲存的修改會放掉。</summary>
    internal void Load()
    {
        var s = AiSettings.Current;
        (_forgetClaude, _forgetLocal) = (false, null);
        ClaudeKey.Clear();
        LocalKey.Clear();
        ErrorText.Visibility = Visibility.Collapsed;
        ClaudeModel.SelectedIndex = Math.Max(0, Array.FindIndex(AiClient.Models, m => m.Id == s.ClaudeModel));
        AnswerLanguage.SelectedItem = AnswerLanguage.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == s.AnswerLanguage) ?? AnswerLanguage.Items[0];
        ClaudeOn.IsChecked = s.ClaudeOn;
        LimitBox.Text = s.MonthlyLimit.ToString("0.##", CultureInfo.CurrentCulture);
        LocalOn.IsChecked = s.LocalOn;
        LocalModel.Text = s.LocalModel;
        LocalUrl.Text = s.LocalUrl;
        LocalNote.Text = L.T("Ollama、LM Studio、vLLM 等和 OpenAI 相容的伺服器。內容只送到這個網址。");
        ShowKeys();
        _loaded = Entered();
    }

    bool HasClaudeKey => !_forgetClaude && AiSettings.LoadKey(AiSettings.ClaudeKeyName) is { Length: > 0 };
    string? SavedLocalKey => AiClient.NormalizeUrl(LocalUrl.Text) is { } url && AiSettings.LocalKeyName(url) != _forgetLocal ? AiSettings.LoadKey(AiSettings.LocalKeyName(url)) : null;

    void ShowKeys()
    {
        ForgetClaude.Visibility = HasClaudeKey ? Visibility.Visible : Visibility.Collapsed;
        ClaudeKeyNote.Text = HasClaudeKey ? L.T("已存在 Windows 認證管理員，留白就不變更。") : L.T("在 platform.claude.com 建立，以 sk-ant- 開頭。會存在 Windows 認證管理員。");
        ForgetLocal.Visibility = SavedLocalKey is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
    }

    void LocalUrl_TextChanged(object sender, TextChangedEventArgs e) => ShowKeys(); // 金鑰跟著伺服器，換了網址就不是原本那把
    void ForgetClaude_Click(object sender, RoutedEventArgs e) { _forgetClaude = true; ClaudeKey.Clear(); ShowKeys(); }
    void ForgetLocal_Click(object sender, RoutedEventArgs e) { _forgetLocal = AiSettings.LocalKeyName(AiClient.NormalizeUrl(LocalUrl.Text)!); LocalKey.Clear(); ShowKeys(); }

    async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (AiClient.NormalizeUrl(LocalUrl.Text) is not { } url) { LocalNote.Text = L.T("網址要以 http:// 或 https:// 開頭"); return; }
        TestButton.IsEnabled = false;
        LocalNote.Text = L.T("連線中…");
        try
        {
            var models = await AiClient.LocalModelsAsync(url, LocalKey.Password.Trim() is { Length: > 0 } typed ? typed : SavedLocalKey);
            string before = LocalModel.Text.Trim();
            LocalModel.Items.Clear();
            foreach (string id in models) LocalModel.Items.Add(id);
            LocalModel.Text = before.Length > 0 || models.Count == 0 ? before : models[0];
            LocalNote.Text = models.Count == 0 ? L.T("連得上，但伺服器上沒有模型，請先下載一個。")
                : before.Length > 0 && !models.Contains(before) ? L.F($"連線正常，但伺服器上沒有「{before}」，請從清單選。")
                : L.F($"連線正常，有 {models.Count} 個模型可以選。");
        }
        catch (AiException ex) { LocalNote.Text = ex.Message; }
        finally { TestButton.IsEnabled = true; }
    }

    bool Fail(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        ErrorText.BringIntoView();
        return false;
    }

    /// <summary>檢查後存檔；有問題就在表單上說明並回傳 false。</summary>
    internal bool Save()
    {
        ErrorText.Visibility = Visibility.Collapsed;
        bool claude = ClaudeOn.IsChecked == true, local = LocalOn.IsChecked == true;
        string claudeKey = ClaudeKey.Password.Trim(), localKey = LocalKey.Password.Trim(), model = LocalModel.Text.Trim();
        string? url = AiClient.NormalizeUrl(LocalUrl.Text);
        bool limitOk = double.TryParse(LimitBox.Text, NumberStyles.Number, CultureInfo.CurrentCulture, out double limit) && limit is > 0 and <= 10000;

        if (claude && claudeKey.Length == 0 && !HasClaudeKey) return Fail(L.T("請填 Claude 的 API 金鑰"));
        if (claude && claudeKey.Length > 0 && !(claudeKey.StartsWith("sk-ant-", StringComparison.Ordinal) && claudeKey.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        return Fail(L.T("這不是 Claude 的 API 金鑰（應該以 sk-ant- 開頭）"));
        if (claude && !limitOk) return Fail(L.T("每月上限要填大於 0 的數字"));
        if (local && url == null) return Fail(L.T("網址要以 http:// 或 https:// 開頭"));
        if (local && model.Length == 0) return Fail(L.T("請填地端模型的名稱，或按「測試連線」後從清單選"));
        if (local && localKey.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) return Fail(L.T("地端模型的 API 金鑰不能有空白"));

        bool saved = true;
        if (claude && claudeKey.Length > 0) saved = AiSettings.SaveKey(AiSettings.ClaudeKeyName, claudeKey);
        else if (_forgetClaude) AiSettings.DeleteKey(AiSettings.ClaudeKeyName);
        if (_forgetLocal != null) AiSettings.DeleteKey(_forgetLocal);
        if (local && localKey.Length > 0) saved &= AiSettings.SaveKey(AiSettings.LocalKeyName(url!), localKey);
        if (!saved) return Fail(L.T("無法把金鑰存進 Windows 認證管理員"));

        var s = AiSettings.Current;
        (s.ClaudeOn, s.LocalOn) = (claude, local);
        s.ClaudeModel = (string)((ComboBoxItem)ClaudeModel.SelectedItem).Tag;
        if (limitOk) s.MonthlyLimit = limit;
        if (url != null) s.LocalUrl = url;
        s.LocalModel = model;
        s.AnswerLanguage = (string)((ComboBoxItem)AnswerLanguage.SelectedItem).Tag;
        s.Save();
        Load();
        return true;
    }
}
