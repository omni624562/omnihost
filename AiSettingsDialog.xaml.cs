using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace OmniHost;

/// <summary>AI 助理的設定：雲端（Claude）與地端模型各自開關。金鑰只能更換或刪除，不會顯示出來。</summary>
public partial class AiSettingsDialog : Window
{
    bool _forgetClaude, _forgetLocal;

    /// <summary>開啟設定視窗；有儲存時通知開著的 AI 面板與標題列，並回傳 true。</summary>
    public static bool Open(Window? owner)
    {
        if (new AiSettingsDialog { Owner = owner }.ShowDialog() != true) return false;
        AiSettings.NotifyChanged();
        return true;
    }

    internal AiSettingsDialog()
    {
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
        var s = AiSettings.Current;
        foreach (var m in AiClient.Models)
        {
            string input = m.Input.ToString("0.##"), output = m.Output.ToString("0.##");
            ClaudeModel.Items.Add(new ComboBoxItem { Content = L.F($"{m.Name}（US${input}／US${output}）"), Tag = m.Id });
        }
        ClaudeModel.SelectedIndex = Math.Max(0, Array.FindIndex(AiClient.Models, m => m.Id == s.ClaudeModel));
        AnswerLanguage.SelectedItem = AnswerLanguage.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == s.AnswerLanguage) ?? AnswerLanguage.Items[0];
        ClaudeOn.IsChecked = s.ClaudeOn;
        LimitBox.Text = s.MonthlyLimit.ToString("0.##", CultureInfo.CurrentCulture);
        LocalOn.IsChecked = s.LocalOn;
        LocalModel.Text = s.LocalModel;
        LocalUrl.Text = s.LocalUrl;
        LocalNote.Text = L.T("Ollama、LM Studio、vLLM 等和 OpenAI 相容的伺服器。內容只送到這個網址。");
        ShowKeys();
    }

    bool HasClaudeKey => !_forgetClaude && AiSettings.LoadKey(AiSettings.ClaudeKeyName) is { Length: > 0 };
    string? SavedLocalKey => !_forgetLocal && AiClient.NormalizeUrl(LocalUrl.Text) is { } url ? AiSettings.LoadKey(AiSettings.LocalKeyName(url)) : null;

    void ShowKeys()
    {
        ForgetClaude.Visibility = HasClaudeKey ? Visibility.Visible : Visibility.Collapsed;
        ClaudeKeyNote.Text = HasClaudeKey ? L.T("已存在 Windows 認證管理員，留白就不變更。") : L.T("在 platform.claude.com 建立，以 sk-ant- 開頭。會存在 Windows 認證管理員。");
        ForgetLocal.Visibility = SavedLocalKey is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
    }

    void LocalUrl_TextChanged(object sender, TextChangedEventArgs e) => ShowKeys(); // 金鑰跟著伺服器，換了網址就不是原本那把
    void ForgetClaude_Click(object sender, RoutedEventArgs e) { _forgetClaude = true; ClaudeKey.Clear(); ShowKeys(); }
    void ForgetLocal_Click(object sender, RoutedEventArgs e) { _forgetLocal = true; LocalKey.Clear(); ShowKeys(); }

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

    void Fail(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        bool claude = ClaudeOn.IsChecked == true, local = LocalOn.IsChecked == true;
        string claudeKey = ClaudeKey.Password.Trim(), localKey = LocalKey.Password.Trim(), model = LocalModel.Text.Trim();
        string? url = AiClient.NormalizeUrl(LocalUrl.Text);
        bool limitOk = double.TryParse(LimitBox.Text, NumberStyles.Number, CultureInfo.CurrentCulture, out double limit) && limit is > 0 and <= 10000;

        if (claude && claudeKey.Length == 0 && !HasClaudeKey) { Fail(L.T("請填 Claude 的 API 金鑰")); return; }
        if (claude && claudeKey.Length > 0 && !(claudeKey.StartsWith("sk-ant-", StringComparison.Ordinal) && claudeKey.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        { Fail(L.T("這不是 Claude 的 API 金鑰（應該以 sk-ant- 開頭）")); return; }
        if (claude && !limitOk) { Fail(L.T("每月上限要填大於 0 的數字")); return; }
        if (local && url == null) { Fail(L.T("網址要以 http:// 或 https:// 開頭")); return; }
        if (local && model.Length == 0) { Fail(L.T("請填地端模型的名稱，或按「測試連線」後從清單選")); return; }
        if (local && localKey.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) { Fail(L.T("地端模型的 API 金鑰不能有空白")); return; }

        bool saved = true;
        if (claude && claudeKey.Length > 0) saved = AiSettings.SaveKey(AiSettings.ClaudeKeyName, claudeKey);
        else if (_forgetClaude) AiSettings.DeleteKey(AiSettings.ClaudeKeyName);
        if (local && localKey.Length > 0) saved &= AiSettings.SaveKey(AiSettings.LocalKeyName(url!), localKey);
        else if (_forgetLocal && url != null) AiSettings.DeleteKey(AiSettings.LocalKeyName(url));
        if (!saved) { Fail(L.T("無法把金鑰存進 Windows 認證管理員")); return; }

        var s = AiSettings.Current;
        (s.ClaudeOn, s.LocalOn) = (claude, local);
        s.ClaudeModel = (string)((ComboBoxItem)ClaudeModel.SelectedItem).Tag;
        if (limitOk) s.MonthlyLimit = limit;
        if (url != null) s.LocalUrl = url;
        s.LocalModel = model;
        s.AnswerLanguage = (string)((ComboBoxItem)AnswerLanguage.SelectedItem).Tag;
        s.Save();
        DialogResult = true;
    }
}
