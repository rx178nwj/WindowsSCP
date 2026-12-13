using System.Text.Json;
using System.Text.Json.Serialization;

namespace WindowsSCP;

public enum AuthMethod
{
    PrivateKey,
    Password,
}

/// <summary>接続先の設定。パスワードとパスフレーズは保存しない。</summary>
public sealed class ConnectionProfile
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string UserName { get; set; } = "";

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public AuthMethod AuthMethod { get; set; } = AuthMethod.PrivateKey;

    public string KeyPath { get; set; } = "";

    [JsonIgnore] public string Password { get; set; } = "";
    [JsonIgnore] public string Passphrase { get; set; } = "";

    [JsonIgnore] public string Key => $"{UserName}@{Host}:{Port}";

    public ConnectionProfile CopyWithoutSecrets() => new()
    {
        Host = Host,
        Port = Port,
        UserName = UserName,
        AuthMethod = AuthMethod,
        KeyPath = KeyPath,
    };

    public override string ToString() =>
        $"{Key}  ({(AuthMethod == AuthMethod.PrivateKey ? "鍵認証" : "パスワード認証")})";
}

public sealed class AppSettings
{
    public List<ConnectionProfile> Profiles { get; set; } = new();

    /// <summary>"[host]:port" → "SHA256:..." の信頼済みホスト鍵。</summary>
    public Dictionary<string, string> TrustedHostKeys { get; set; } = new();

    public bool ShowHidden { get; set; }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WindowsSCP", "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions) ?? new();
        }
        catch
        {
            // 壊れた設定ファイルは無視して既定値で起動する
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch
        {
            // 設定の保存失敗は致命的ではない
        }
    }

    public void Upsert(ConnectionProfile profile)
    {
        Profiles.RemoveAll(p => p.Key == profile.Key);
        Profiles.Insert(0, profile.CopyWithoutSecrets());
    }
}
