using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OmniHost;

/// <summary>好幾台伺服器共用的登入帳號。密碼不在這裡，存在 Windows 認證管理員。</summary>
public sealed class SharedAccount
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string User { get; set; } = "";

    [JsonIgnore] public string DisplayName => Name.Length > 0 ? Name : User;
    /// <summary>「維運帳號（ops）」；沒取名字就只有帳號。</summary>
    [JsonIgnore] public string Label => Name.Length > 0 && Name != User ? L.F($"{Name}（{User}）") : User;
}

/// <summary>
/// 共用帳號存在設定資料夾的 accounts.json。伺服器只記帳號的識別碼（ServerProfile.AccountId），
/// 另外把 User 也填成同一個，其他地方不必知道帳號是不是共用的。
/// </summary>
static class AccountStore
{
    static readonly string FilePath = AppPaths.File("accounts.json");
    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static List<SharedAccount> All { get; } = Load();

    /// <summary>目前的伺服器清單，由主視窗提供。</summary>
    public static Func<List<ServerProfile>> Servers { get; set; } = () => [];
    /// <summary>帳號有增減或修改，磚上的位址可能跟著變。</summary>
    public static event Action? Changed;

    static List<SharedAccount> Load()
    {
        try
        {
            if (File.Exists(FilePath)) return [.. (JsonSerializer.Deserialize<List<SharedAccount>>(File.ReadAllText(FilePath)) ?? []).Where(a => a != null)];
        }
        catch (Exception e) when (e is IOException or JsonException) { }
        return [];
    }

    public static SharedAccount? Find(Guid? id) => id == null ? null : All.Find(a => a.Id == id);
    public static List<ServerProfile> UsedBy(SharedAccount account) => Servers().FindAll(s => s.AccountId == account.Id);

    static string Key(Guid id) => $"account~{id:N}";
    public static string? Password(Guid id) => CredentialStore.Load(Key(id), 0);
    public static bool SavePassword(SharedAccount account, string password) => CredentialStore.Save(Key(account.Id), 0, account.User, password);

    /// <summary>新增或修改後存檔；使用它的伺服器跟著換成新的帳號。</summary>
    public static void Save(SharedAccount account)
    {
        if (!All.Contains(account)) All.Add(account);
        foreach (var s in UsedBy(account)) s.User = account.User;
        Write();
    }

    /// <summary>刪除帳號與密碼。用它的伺服器留著帳號名稱，改成各自輸入密碼。</summary>
    public static void Delete(SharedAccount account)
    {
        foreach (var s in UsedBy(account)) s.AccountId = null;
        All.Remove(account);
        CredentialStore.Delete(Key(account.Id), 0);
        Write();
    }

    static void Write()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(All, Options));
        }
        catch (IOException) { }
        ServerStore.Save(Servers());
        Changed?.Invoke();
    }
}
