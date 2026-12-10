using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Como.Jellyfin;

internal static class RequestChecks
{
    private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value, Store.Json);
    private static void Check(bool value, string name) { if (!value) throw new Exception(name); Console.WriteLine("PASS " + name); }
    private static async Task<bool> Denied(Func<Task> action) { try { await action(); return false; } catch (ArgumentException) { return true; } }

    public static async Task Run()
    {
        var settings = new RequestSettings { Enabled = true, Url = "http://fixture:5055", UserId = 42, Cookie = "session=fixture" };
        Check(!Json(settings.PublicStatus("bereit")).TryGetProperty("cookie", out _) &&
            !Json(settings.PublicStatus("bereit")).ToString().Contains(settings.Cookie), "Sitzung fehlt im öffentlichen Status");
        var key = new string('a', 64);
        var id = Guid.NewGuid().ToString();
        var status = "queued";
        var posts = 0;
        var claims = 0;
        var identity = 42;
        var mode = "success";
        var hasRemote = false;
        var available = false;
        var wrongSeasons = false;
        var expiry = DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds();
        var payload = string.Join('\n', id, "27205", "tv", "1,2", expiry.ToString());
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(payload)));
        JsonElement Job() => Json(new { id, movie_id = 27205, media_type = "tv", seasons = new[] { 1, 2 }, status, remote_id = (int?)null });
        JsonElement Intent(string? proof = null, long? until = null) => Json(new { id, movieId = 27205, mediaType = "tv", seasons = new[] { 1, 2 }, expires = until ?? expiry, signature = proof ?? signature });
        object Remote() => new { id = 77, requestedBy = new { id = 42 }, type = "tv", media = new { tmdbId = 27205 }, is4k = false, status = 1,
            seasons = (wrongSeasons ? new[] { 1, 3 } : new[] { 1, 2 }).Select(number => new { seasonNumber = number }) };
        Task<JsonElement> Cloud(string name, object body, CancellationToken token)
        {
            var args = Json(body);
            Check(args.GetProperty("p_key").GetString() == key, "Anfrage-RPC bleibt an Verbindung gebunden");
            switch (name)
            {
                case "connector_request_capability": available = args.GetProperty("p_available").GetBoolean(); return Task.FromResult(Json(null));
                case "connector_request_bind":
                    Check(args.GetProperty("p_user").GetInt32() == 42 && args.GetProperty("p_scope").GetString() == Store.Hash(settings.Url), "Geprüfter Nutzer und Dienst gebunden");
                    available = args.GetProperty("p_available").GetBoolean(); return Task.FromResult(Json(null));
                case "connector_request_jobs": return Task.FromResult(Json(new[] { Job() }));
                case "connector_claim_request": claims++; status = "claimed"; return Task.FromResult(Intent(mode == "tamper" ? new string('0', 64) : null));
                case "connector_request_result": status = args.GetProperty("p_status").GetString()!; return Task.FromResult(Json(null));
                default: throw new Exception("Unerwartete RPC " + name);
            }
        }
        using var client = new HttpClient(new Handler(async request =>
        {
            Check(request.Headers.GetValues("Cookie").Single() == settings.Cookie && !request.Headers.Contains("X-Api-Key"), "Nutzersitzung ohne Admin-Override");
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/me") return Reply(new { id = identity });
            if (request.Method == HttpMethod.Get && path == "/api/v1/request")
            {
                Check(request.RequestUri.Query.Contains("requestedBy=42"), "Historie auf Nutzer begrenzt");
                if (mode == "incomplete") return Reply(new { pageInfo = new { results = 2 }, results = Array.Empty<object>() });
                return Reply(new { pageInfo = new { results = hasRemote ? 1 : 0 }, results = hasRemote ? new[] { Remote() } : Array.Empty<object>() });
            }
            if (request.Method == HttpMethod.Post && path == "/api/v1/request")
            {
                Check(status == "claimed", "Dauerhafter Claim vor Request-POST");
                var body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync());
                Check(body.GetProperty("mediaId").GetInt32() == 27205 && body.GetProperty("mediaType").GetString() == "tv" &&
                    body.GetProperty("seasons").EnumerateArray().Select(x => x.GetInt32()).SequenceEqual(new[] { 1, 2 }) && body.EnumerateObject().Count() == 3,
                    "Exakter Titel-/Staffelumfang ohne Profil-Overrides");
                posts++;
                if (mode == "denied") return new(HttpStatusCode.Forbidden);
                if (mode == "redirect") return new(HttpStatusCode.Redirect);
                hasRemote = true;
                if (mode == "lost") throw new HttpRequestException("fixture_response_loss");
                return Reply(Remote());
            }
            throw new Exception("Unerwarteter Dienstaufruf");
        }));
        Task Process(RequestSettings? config = null) => Requests.Process(config ?? settings, key, client, Cloud, CancellationToken.None);
        await Process();
        Check(posts == 1 && claims == 1 && status == "pending" && available, "Native Anfrage erfolgreich");
        await Process();
        Check(posts == 1 && claims == 1, "Statusabgleich ohne erneuten POST");
        status = "queued"; hasRemote = false; mode = "lost";
        await Process();
        Check(posts == 2 && status == "uncertain", "Antwortverlust bleibt unklar");
        await Process();
        Check(posts == 2 && status == "pending", "Neustart gleicht verlorene Antwort ohne Repost ab");
        status = "queued"; hasRemote = false; mode = "denied";
        await Process();
        Check(posts == 3 && status == "declined", "Rechte-/Quotenfehler ohne Override abgelehnt");
        identity = 99;
        Check(await Denied(() => Process()) && posts == 3, "Andere Sitzungsidentität blockiert");
        identity = 42; status = "queued"; mode = "tamper";
        Check(await Denied(() => Process()) && posts == 3, "Manipulierte Signatur blockiert POST");
        Check(await Denied(() => { Requests.VerifyIntent(Intent(until: 1), key, Job(), 2); return Task.CompletedTask; }), "Abgelaufene Absicht blockiert");
        status = "queued"; mode = "incomplete";
        Check(await Denied(() => Process()) && posts == 3, "Unvollständige Historie blockiert Versand");
        status = "uncertain"; mode = "success"; hasRemote = true; wrongSeasons = true;
        await Process();
        Check(posts == 3 && status == "uncertain", "Andere Staffeln nicht als Bestätigung übernommen");
        wrongSeasons = false; status = "queued"; hasRemote = false;
        mode = "redirect";
        await Process();
        Check(posts == 4 && status == "uncertain", "Redirect liefert keine bestätigte Anfrage");
        status = "queued"; mode = "success";
        await Process(settings with { Enabled = false });
        Check(posts == 4 && !available, "Ausgeschaltetes Plug-in versendet nicht");
        status = "claimed"; hasRemote = true;
        await Process(settings with { Enabled = false });
        Check(posts == 4 && status == "pending", "Ausgeschaltet gleicht übergebene Aufträge weiter ab");
        await Process(new RequestSettings());
        Check(!available && posts == 4, "Ohne Konfiguration Fähigkeit aus");
        foreach (var bad in new[] { settings with { Url = "file:///tmp/fixture" }, settings with { Url = "https://user:pass@fixture" }, settings with { Cookie = "a\r\nb" } })
            Check(await Denied(() => { bad.Validate(); return Task.CompletedTask; }), "Ungültige Konfiguration blockiert");
        Check(!new RequestSettings().Enabled, "Historischer Anfragevertrag startet deaktiviert");
    }
    private static HttpResponseMessage Reply(object body) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body, Store.Json), Encoding.UTF8, "application/json") };
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request);
    }
}
