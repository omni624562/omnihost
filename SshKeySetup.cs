using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace OmniHost;

/// <summary>
/// 免密碼登入：使用這台電腦的 ~/.ssh/id_ed25519（沒有就用 Windows 內建 ssh-keygen 產生），
/// 用密碼登入一次，把公鑰加進伺服器的 ~/.ssh/authorized_keys。
/// </summary>
static class SshKeySetup
{
    /// <summary>與 Windows 內建 ssh、scp 共用的金鑰。</summary>
    public static string KeyPath { get; internal set; } = // 測試時改到測試用的資料夾
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "id_ed25519");

    /// <summary>確保金鑰存在（沒有就產生，不設密語），回傳公鑰（一行）。</summary>
    public static async Task<string> EnsureKeyAsync(string keyPath)
    {
        if (!File.Exists(keyPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var a in new[] { "-q", "-t", "ed25519", "-N", "", "-C", $"omnihost@{Environment.MachineName}", "-f", keyPath })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi) ?? throw new IOException(L.T("無法執行 ssh-keygen"));
            string err = await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            if (p.ExitCode != 0 || !File.Exists(keyPath)) throw new IOException(L.T("產生金鑰失敗：") + err.Trim());
        }
        string pub = keyPath + ".pub";
        if (!File.Exists(pub)) throw new IOException(L.F($"找不到公鑰檔 {pub}"));
        string line = (await File.ReadAllTextAsync(pub)).Trim();
        if (!IsSafePublicKey(line)) throw new IOException(L.F($"公鑰檔 {pub} 的格式無法辨識"));
        return line;
    }

    /// <summary>公鑰只能是「類型 base64 註解」一行，且不含單引號，才能安全放進下面的指令。</summary>
    public static bool IsSafePublicKey(string line) =>
        Regex.IsMatch(line, @"^(ssh-ed25519|ssh-rsa|ecdsa-sha2-nistp(256|384|521)|sk-ssh-ed25519@openssh\.com) [A-Za-z0-9+/=]+( [^'\r\n]*)?$");

    /// <summary>在伺服器上執行：建立 ~/.ssh、設定權限，公鑰還沒加過才加進 authorized_keys（重複執行不會重複加）。</summary>
    public static string InstallScript(string publicKey)
    {
        if (!IsSafePublicKey(publicKey)) throw new ArgumentException(L.T("公鑰格式不正確"), nameof(publicKey));
        return "umask 077; mkdir -p ~/.ssh && touch ~/.ssh/authorized_keys && chmod 700 ~/.ssh && chmod 600 ~/.ssh/authorized_keys && " +
               $"(grep -qxF '{publicKey}' ~/.ssh/authorized_keys || echo '{publicKey}' >> ~/.ssh/authorized_keys)";
    }
}
