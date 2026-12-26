using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OmniHost;

/// <summary>用密碼加密匯出檔：PBKDF2-SHA256 導出金鑰，AES-256-GCM 加密（密碼不對或內容被改過都解不開）。</summary>
static class ExportCrypto
{
    const string Name = "OmniHost-AES256GCM-PBKDF2SHA256";
    const int Iterations = 600_000, MaxIterations = 10_000_000, SaltSize = 16, NonceSize = 12, TagSize = 16;

    sealed class Envelope
    {
        public string Encrypted { get; set; } = "";
        public int Iterations { get; set; }
        public byte[] Salt { get; set; } = [];
        public byte[] Nonce { get; set; } = [];
        public byte[] Tag { get; set; } = [];
        public byte[] Data { get; set; } = [];
    }

    static readonly JsonSerializerOptions Options = new() { WriteIndented = true, RespectNullableAnnotations = true };

    public static string Encrypt(string text, string password)
    {
        byte[] plain = Encoding.UTF8.GetBytes(text);
        var e = new Envelope
        {
            Encrypted = Name, Iterations = Iterations, Salt = RandomNumberGenerator.GetBytes(SaltSize), Nonce = RandomNumberGenerator.GetBytes(NonceSize),
            Tag = new byte[TagSize], Data = new byte[plain.Length],
        };
        byte[] key = Key(password, e);
        using (var aes = new AesGcm(key, TagSize)) aes.Encrypt(e.Nonce, plain, e.Data, e.Tag);
        CryptographicOperations.ZeroMemory(key);
        CryptographicOperations.ZeroMemory(plain);
        return JsonSerializer.Serialize(e, Options);
    }

    /// <summary>是不是加密的匯出檔。格式不對的 JSON 丟出 JsonException。</summary>
    public static bool IsEncrypted(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(nameof(Envelope.Encrypted), out _);
    }

    /// <summary>解密；密碼不對（或內容被改過）回傳 null，不認得的格式丟出 JsonException。</summary>
    public static string? Decrypt(string text, string password)
    {
        var e = JsonSerializer.Deserialize<Envelope>(text, Options);
        // 次數由檔案決定，太大的會讓程式停住不動，太小的不是本程式產生的
        if (e is not { Encrypted: Name, Iterations: >= 100_000 and <= MaxIterations } || e.Salt.Length != SaltSize || e.Nonce.Length != NonceSize || e.Tag.Length != TagSize)
            throw new JsonException(L.T("不認得的加密格式，可能是較新版本的 OmniHost 匯出的。"));
        byte[] key = Key(password, e), plain = new byte[e.Data.Length];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(e.Nonce, e.Data, e.Tag, plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (AuthenticationTagMismatchException) { return null; }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    static byte[] Key(string password, Envelope e) => Rfc2898DeriveBytes.Pbkdf2(password, e.Salt, e.Iterations, HashAlgorithmName.SHA256, 32);
}
