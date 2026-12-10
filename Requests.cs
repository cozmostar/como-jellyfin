using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Como.Jellyfin;

// Sitzung nur im privaten State speichern, niemals an die Weboberfläche zurückgeben.
public sealed record RequestSettings
{
    public bool Enabled { get; init; }
    public string Url { get; init; } = "";
    public int UserId { get; init; }
    public string Cookie { get; init; } = "";
    public bool Configured => !string.IsNullOrEmpty(Url) && UserId > 0 && !string.IsNullOrEmpty(Cookie);
    public object PublicStatus(string status) => new { enabled = Enabled, url = Url, userId = UserId, configured = Configured, status };

    public void Validate()
    {
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || UserId < 1 ||
            string.IsNullOrWhiteSpace(Cookie) || Cookie.Length > 8192 || Cookie.Any(char.IsControl))
            throw new ArgumentException("URL, Nutzer-ID und Sitzung prüfen.");
    }
}

public static class Requests
{
    public static HttpClient CreateClient() => new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 2 * 1024 * 1024 };

    private static async Task<JsonElement> Local(HttpClient client, RequestSettings settings, string path, object? body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post,
            settings.Url.TrimEnd('/') + "/api/v1/" + path);
        request.Headers.Add("Cookie", settings.Cookie);
        if (body != null) request.Content = JsonContent.Create(body, options: Store.Json);
        using var response = await client.SendAsync(request, token);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException("Anfragedienst nicht verfügbar", null, response.StatusCode);
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(token));
    }

    public static async Task VerifyIdentity(HttpClient client, RequestSettings settings, CancellationToken token)
    {
        settings.Validate();
        var me = await Local(client, settings, "auth/me", null, token);
        if (!me.TryGetProperty("id", out var id) || !id.TryGetInt32(out var user) || user != settings.UserId)
            throw new ArgumentException("Sitzung gehört zu einem anderen Nutzer.");
    }

    public static void VerifyIntent(JsonElement intent, string key, JsonElement job, long now)
    {
        var id = intent.GetProperty("id").GetString();
        var movie = intent.GetProperty("movieId").GetInt32();
        var media = intent.GetProperty("mediaType").GetString();
        var seasons = intent.GetProperty("seasons").EnumerateArray().Select(s => s.GetInt32()).ToArray();
        var expiry = intent.GetProperty("expires").GetInt64();
        var signature = intent.GetProperty("signature").GetString() ?? "";
        if (!Guid.TryParseExact(id, "D", out _) || movie < 1 || media is not ("movie" or "tv") ||
            seasons.Length > 50 || seasons.Any(s => s is < 1 or > 500) || seasons.Distinct().Count() != seasons.Length ||
            (media == "movie" ? seasons.Length != 0 : seasons.Length == 0) || expiry <= now ||
            id != job.GetProperty("id").GetString() || movie != job.GetProperty("movie_id").GetInt32() ||
            media != job.GetProperty("media_type").GetString() ||
            !seasons.SequenceEqual(job.GetProperty("seasons").EnumerateArray().Select(s => s.GetInt32())) ||
            signature.Length != 64 || signature.Any(c => !char.IsAsciiHexDigit(c)))
            throw new ArgumentException("Ungültige Anfrageabsicht.");
        var payload = string.Join('\n', id, movie.ToString(System.Globalization.CultureInfo.InvariantCulture), media,
            string.Join(',', seasons), expiry.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(payload));
        if (!CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(signature)))
            throw new ArgumentException("Ungültige Anfragesignatur.");
    }

    private static string? RemoteStatus(JsonElement remote) => remote.TryGetProperty("status", out var status) && status.TryGetInt32(out var value)
        ? value switch { 1 => "pending", 2 => "approved", 3 => "declined", 4 => "failed", 5 => "completed", _ => null } : null;

    private static bool SameRequest(JsonElement remote, JsonElement job, int user)
    {
        try
        {
            if (remote.GetProperty("id").GetInt32() < 1 || remote.GetProperty("requestedBy").GetProperty("id").GetInt32() != user ||
                remote.GetProperty("type").GetString() != job.GetProperty("media_type").GetString() ||
                remote.GetProperty("media").GetProperty("tmdbId").GetInt32() != job.GetProperty("movie_id").GetInt32() ||
                remote.GetProperty("is4k").GetBoolean()) return false;
            if (job.GetProperty("media_type").GetString() == "movie") return true;
            var seasons = remote.GetProperty("seasons").EnumerateArray().Select(s => s.GetProperty("seasonNumber").GetInt32()).Order().ToArray();
            return seasons.SequenceEqual(job.GetProperty("seasons").EnumerateArray().Select(s => s.GetInt32()).Order());
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException) { return false; }
    }

    public static async Task Process(RequestSettings settings, string key, HttpClient client,
        Func<string, object, CancellationToken, Task<JsonElement>> cloud, CancellationToken token)
    {
        if (!settings.Configured)
        {
            await cloud("connector_request_capability", new { p_key = key, p_available = false }, token);
            return;
        }
        await VerifyIdentity(client, settings, token);
        await cloud("connector_request_bind", new { p_key = key, p_user = settings.UserId,
            p_scope = Store.Hash(settings.Url.TrimEnd('/')), p_available = settings.Enabled }, token);
        var jobs = await cloud("connector_request_jobs", new { p_key = key }, token);
        if (jobs.ValueKind != JsonValueKind.Array || jobs.GetArrayLength() > 10) throw new ArgumentException("Ungültige Auftragsliste.");
        foreach (var job in jobs.EnumerateArray())
        {
            await VerifyIdentity(client, settings, token);
            JsonElement? existing = null;
            var offset = 0;
            int? total = null;
            do
            {
                var page = await Local(client, settings, $"request?take=100&skip={offset}&requestedBy={settings.UserId}&mediaType={job.GetProperty("media_type").GetString()}&filter=all&sort=added", null, token);
                var count = page.GetProperty("pageInfo").GetProperty("results").GetInt32();
                var results = page.GetProperty("results");
                if (count is < 0 or > 10000 || results.ValueKind != JsonValueKind.Array ||
                    total != null && total != count || results.GetArrayLength() == 0 && offset < count || offset + results.GetArrayLength() > count)
                    throw new ArgumentException("Unvollständige Anfragehistorie.");
                total = count;
                foreach (var remote in results.EnumerateArray())
                {
                    if (!SameRequest(remote, job, settings.UserId)) continue;
                    var remoteId = job.GetProperty("remote_id");
                    if (remoteId.ValueKind != JsonValueKind.Null
                        ? remote.GetProperty("id").GetInt32() == remoteId.GetInt32()
                        : RemoteStatus(remote) is "pending" or "approved" or "completed") { existing = remote; break; }
                }
                offset += results.GetArrayLength();
            } while (existing == null && offset < total);

            Task<JsonElement> Result(string status, int? remote = null) => cloud("connector_request_result",
                new { p_key = key, p_id = job.GetProperty("id").GetString(), p_status = status, p_remote = remote }, token);
            if (job.GetProperty("status").GetString() == "queued")
            {
                if (!settings.Enabled) continue;
                // Dauerhafter Cloud-Claim vor jedem POST; bei Antwortverlust niemals erneut senden.
                var intent = await cloud("connector_claim_request", new { p_key = key, p_id = job.GetProperty("id").GetString() }, token);
                if (intent.ValueKind == JsonValueKind.Null) continue;
                VerifyIntent(intent, key, job, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                if (existing == null)
                {
                    try
                    {
                        var body = new Dictionary<string, object?> { ["mediaType"] = intent.GetProperty("mediaType").GetString(), ["mediaId"] = intent.GetProperty("movieId").GetInt32() };
                        if (intent.GetProperty("mediaType").GetString() == "tv") body["seasons"] = intent.GetProperty("seasons");
                        var remote = await Local(client, settings, "request", body, token);
                        if (!SameRequest(remote, job, settings.UserId) || RemoteStatus(remote) == null) throw new ArgumentException("Unbestätigte Antwort.");
                        existing = remote;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ArgumentException)
                    {
                        await Result(ex is HttpRequestException { StatusCode: HttpStatusCode.Forbidden } ? "declined" : "uncertain");
                        continue;
                    }
                }
            }
            if (existing is { } found && RemoteStatus(found) is { } remoteStatus) await Result(remoteStatus, found.GetProperty("id").GetInt32());
            else await Result("uncertain");
        }
    }
}
