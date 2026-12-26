using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OmniHost;

/// <summary>一次連線的記錄。Seconds 有值 = 連上過而且已經結束；沒有值又沒有錯誤 = 還連著，或程式沒有正常結束。</summary>
public sealed class ConnectionEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTime Time { get; set; } = DateTime.Now;
    /// <summary>伺服器的識別碼；名稱與位址另外存，伺服器刪掉後還看得懂。</summary>
    public Guid Server { get; set; }
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public string Kind { get; set; } = "";
    public double? Seconds { get; set; }
    /// <summary>連線失敗或中斷的原因；正常結束是空白。</summary>
    public string Error { get; set; } = "";
}

/// <summary>連線記錄：什麼時候連過哪一台、連了多久。只存在這台電腦（connections.json），保留最近 1,000 筆。</summary>
static class ConnectionLog
{
    public const int Max = 1000;
    static readonly string FilePath = AppPaths.File("connections.json");
    static readonly HashSet<Guid> Active = [];

    public sealed class Data
    {
        public bool Enabled { get; set; } = true;
        public List<ConnectionEntry> Entries { get; set; } = [];
    }

    static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, RespectNullableAnnotations = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>每次都重新讀檔；檔案不在或壞掉時當成沒有記錄。</summary>
    public static Data Load()
    {
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath), Options) is { } data)
            {
                data.Entries.RemoveAll(e => e is null);
                return data;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    static void Change(Action<Data> change)
    {
        var data = Load();
        change(data);
        if (data.Entries.Count > Max) data.Entries.RemoveRange(0, data.Entries.Count - Max);
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(data, Options));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 記不下來不影響連線
    }

    public static void SetEnabled(bool on) => Change(d => d.Enabled = on);

    /// <summary>清除記錄；server 有值時只清除那一台的。</summary>
    public static void Clear(Guid? server) => Change(d => d.Entries.RemoveAll(e => server == null || e.Server == server));

    public static bool IsActive(ConnectionEntry e) => Active.Contains(e.Id);

    /// <summary>一次連線：連上時記一筆，結束時補上時間長度；沒連上就只在失敗時記一筆。</summary>
    public sealed class Session(ServerProfile profile, bool files)
    {
        readonly ConnectionEntry _entry = new()
        {
            Server = profile.Id, Name = profile.DisplayName, Address = profile.Address, Kind = files ? "SFTP" : profile.KindText,
        };
        bool _connected, _ended;

        public void Connected()
        {
            if (_connected || _ended || !Load().Enabled) return;
            _connected = true;
            _entry.Time = DateTime.Now;
            Active.Add(_entry.Id);
            Change(d => d.Entries.Add(_entry));
        }

        /// <summary>可以重複呼叫，只算第一次。error = null 是正常結束，或使用者自己關閉。</summary>
        public void Ended(string? error)
        {
            if (_ended) return;
            _ended = true;
            Active.Remove(_entry.Id);
            _entry.Error = error ?? "";
            if (_connected)
            {
                _entry.Seconds = Math.Max(0, Math.Round((DateTime.Now - _entry.Time).TotalSeconds));
                Change(d => { if (d.Entries.FindIndex(e => e.Id == _entry.Id) is >= 0 and int i) d.Entries[i] = _entry; }); // 連線中被清掉的就不再寫回
            }
            else if (error != null && Load().Enabled) Change(d => d.Entries.Add(_entry));
        }
    }
}
