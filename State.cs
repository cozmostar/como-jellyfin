using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Como.Jellyfin;

// Separat von Jellyfins lesbarer Plugin-Konfiguration: niemals über Controller zurückgeben.
public sealed class State
{
    public string Key { get; set; } = "";
    public string Device { get; set; } = "";
    public string Code { get; set; } = "";
    public DateTime Expires { get; set; }
    public Guid User { get; set; }
    public Guid[] Libraries { get; set; } = [];
    public string Scope { get; set; } = "";
    public string Server { get; set; } = "";
    public bool Revoked { get; set; }
    public bool Approved { get; set; }
    public long Sequence { get; set; }
    public JsonElement? Pending { get; set; }
    public List<string> SeenEvents { get; set; } = [];
    public List<QueuedViewing> Events { get; set; } = [];
    public string Status { get; set; } = "Noch nicht verbunden";
    public DateTime? LastSync { get; set; }
    public SyncOptions Options { get; set; } = new();
    public Dictionary<Guid, string> Imported { get; set; } = [];
    public List<QueuedUpdate> Updates { get; set; } = [];
    // Adresse, unter der COMO-Web und -App diesen Server öffnen (ab 0.5); SentServerUrl = zuletzt an COMO gemeldet.
    public string? ServerUrl { get; set; }
    public string? SentServerUrl { get; set; }
}
public sealed record QueuedViewing(Guid Item, JsonElement Payload);
public sealed record QueuedUpdate(Guid Item, JsonElement Payload, bool Status, bool Progress);

public static class Store
{
    /// <summary>http(s), ohne Zugangsdaten, Query oder Anker, ohne Schrägstrich am Ende; leer = keine Adresse.</summary>
    public static string? Address(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https") ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Ungültige Adresse");
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/web", StringComparison.OrdinalIgnoreCase)) path = path[..^4];
        var result = $"{uri.Scheme}://{uri.Authority}{path}";
        if (result.Length > 200 || !System.Text.RegularExpressions.Regex.IsMatch(result, @"^https?://[A-Za-z0-9.\-\[\]:]+(/[A-Za-z0-9._~\-/]*)?$"))
            throw new ArgumentException("Ungültige Adresse");
        return result;
    }
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static string Secret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    public static State Load(string path) => File.Exists(path)
        ? JsonSerializer.Deserialize<State>(File.ReadAllText(path), Json) ?? throw new IOException("Ungültiger COMO-Zustand")
        : new();
    public static void Save(string path, State state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            JsonSerializer.Serialize(stream, state, Json);
            stream.Flush(true);
        }
        File.Move(temp, path, true);
    }
}
