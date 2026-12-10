using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using Como.Jellyfin;
using System.Text.Json;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;

if (args.Length == 2 && args[0] == "--requests-live") { await LiveRequests.Run(args[1]); return; }

if (args.Contains("--reflect")) {
    foreach (var type in new[] { typeof(PlaybackStopEventArgs), typeof(InternalItemsQuery), typeof(MediaBrowser.Model.Session.PlayRequest), typeof(SessionInfo) })
        Console.WriteLine(type.Name + ": " + string.Join(", ", type.GetProperties().Select(p => p.PropertyType.Name + " " + p.Name)));
    foreach (var m in typeof(ISessionManager).GetMethods().Where(m => m.Name is "SendPlayCommand" or "GetSession" or "GetSessionByAuthenticationToken"))
        Console.WriteLine("ISessionManager." + m.Name + "(" + string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name)) + ") -> " + m.ReturnType.Name);
    foreach (var m in typeof(IUserDataManager).GetMethods().Where(m => m.Name == "GetUserData"))
        Console.WriteLine("IUserDataManager." + m.Name + "(" + string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name)) + ") -> " + m.ReturnType.Name);
    Console.WriteLine("PlayCommand: " + string.Join(", ", Enum.GetNames(typeof(MediaBrowser.Model.Session.PlayCommand))));
    return;
}
var movie = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 36000000000, ProviderIds = new Dictionary<string,string> { ["Tmdb"] = "27205" } };
var user = new UserItemData { Key = "qa", Played = true, PlaybackPositionTicks = 600000000 };
void Check(bool ok, string name) { if (!ok) throw new Exception(name); Console.WriteLine("PASS " + name); }
var defaults = JsonSerializer.Deserialize<State>("{}", Store.Json)!;
Check(typeof(Plugin).Assembly.GetType("Como.Jellyfin.Requests") == null, "Ausgeliefertes Plugin enthält keinen Anfrageprozessor");
Check(typeof(ComoController).GetMethod("Requests") == null, "Kein administrativer Anfrage-Endpunkt");
Check(defaults.Options.SkipWatchedImport && defaults.Options.SkipUnwatchedImport && defaults.Options.SkipProgressImport, "Rückimport bleibt bei alten Zuständen gesperrt");
Check(defaults.Options.Scrobble && defaults.Options.SyncCollection && defaults.Options.ScheduledWatched && defaults.Options.ScheduledUnwatched, "Bisheriger Sync bleibt beim Upgrade erhalten");
Check(JsonSerializer.Serialize(defaults.Options).Contains("\"skipWatchedImport\":true"), "Web-Optionen unabhängig von Jellyfin-Serializer korrekt benannt");
var selective = new SyncOptions { InstantWatched = false, ScheduledUnwatched = false, SkipWatchedImport = false };
Check(!selective.ExportStatus(true, true) && selective.ExportStatus(false, true) && selective.ExportStatus(true, false) && !selective.ExportStatus(false, false), "Sofort und Hintergrund getrennt nach Status");
Check(selective.ImportStatus(true) && !selective.ImportStatus(false), "Gesehen und Ungesehen getrennt importierbar");
Check(Store.Address("http://192.168.178.67:8096/") == "http://192.168.178.67:8096" && Store.Address("https://jf.example.com/media/web/") == "https://jf.example.com/media" && Store.Address(" ") == null, "Server-Adresse normalisiert (Schrägstrich, /web, leer)");
foreach (var bad in new[] { "ftp://nas", "http://user:pw@nas:8096", "http://nas:8096/?x=1", "http://nas:8096/#a", "javascript:alert(1)", "nas:8096" })
{ var rejected = false; try { Store.Address(bad); } catch (ArgumentException) { rejected = true; } Check(rejected, "Ungültige Adresse abgelehnt: " + bad); }
Check(defaults.ServerUrl == null && defaults.SentServerUrl == null, "Alte Zustände melden keine Adresse");
var keyA = SyncService.DeviceKey("schluessel-a", "tv-1");
Check(keyA.Length == 64 && keyA != SyncService.DeviceKey("schluessel-b", "tv-1") && !keyA.Contains("tv-1"), "Geräte-ID nur gehasht und je Verbindung verschieden");
var libraryId = Guid.NewGuid();
new SyncOptions { ExcludedLibraries = [libraryId] }.Validate([libraryId]);
var invalidScope = false;
try { new SyncOptions { ExcludedLibraries = [Guid.NewGuid()] }.Validate([libraryId]); } catch (ArgumentException) { invalidScope = true; }
Check(invalidScope, "Ausschlüsse können bestätigten Bereich nicht erweitern");
var normalized = JsonSerializer.SerializeToElement(SyncService.Normalize(movie, user), Store.Json);
var liveUser = Guid.NewGuid();
var session = new SessionInfo(null!, NullLogger.Instance) { Id = "local-session", UserId = liveUser, LastPlaybackCheckIn = DateTime.UtcNow,
    NowPlayingItem = new BaseItemDto { Id = movie.Id }, PlayState = new PlayerStateInfo { PositionTicks = 100000000, IsPaused = true } };
Check(SyncService.LiveSessionAllowed(session, liveUser, DateTime.UtcNow), "Live nur für bestätigten Nutzer");
Check(!SyncService.LiveSessionAllowed(session, Guid.NewGuid(), DateTime.UtcNow), "Fremde Wiedergabe nicht übertragen");
Check(!SyncService.LiveSessionAllowed(session, liveUser, DateTime.UtcNow.AddSeconds(91)), "Stille Jellyfin-Sitzung läuft ab");
var live = JsonSerializer.SerializeToElement(SyncService.NormalizeLive(session, movie, "fixture"), Store.Json);
Check(live.GetProperty("paused").GetBoolean() && live.GetProperty("positionTicks").GetInt64() == 100000000, "Live nimmt Sitzungsposition statt gespeicherter UserData");
Check(live.EnumerateObject().Count() == 8 && !live.ToString().Contains("local-session"), "Live sendet nur acht erlaubte Felder mit opaker Sitzungs-ID");
session.PlayState.PositionTicks = movie.RunTimeTicks + 1;
Check(SyncService.NormalizeLive(session, movie, "fixture") == null, "Ungültige Live-Position nicht übertragen");
session.NowPlayingItem = null;
Check(SyncService.NormalizeLive(session, movie, "fixture") == null, "Gestoppte Sitzung hat keinen Live-Status");
Check(normalized.GetProperty("resumable").GetBoolean(), "Rewatch bleibt fortsetzbar");
Check(normalized.GetProperty("tmdbId").GetInt32() == 27205, "TMDB-Zuordnung");
user.PlaybackPositionTicks = 40000000000;
Check(SyncService.Normalize(movie, user) == null, "Position über Laufzeit abgewiesen");
var path = Path.Combine(Path.GetTempPath(), "como-plugin-check-" + Guid.NewGuid(), "state.json");
try {
    var state = new State { Options = selective, Updates = [new(movie.Id, JsonSerializer.SerializeToElement(new { played = true }), true, false)], Key = Store.Secret(), Sequence = 5, Events = [new(movie.Id, JsonSerializer.SerializeToElement(new { eventId = "test" }))] };
    Store.Save(path, state);
    if (!OperatingSystem.IsWindows()) Check(File.GetUnixFileMode(path) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "Privater Zustand nur für lokalen Besitzer lesbar");
    var reloaded = Store.Load(path);
    Check(reloaded.Key == state.Key && reloaded.Events.Count == 1 && reloaded.Sequence == 5, "Queue und Schlüssel nach Wiederanlauf erhalten");
    Check(!reloaded.Options.InstantWatched && !reloaded.Options.SkipWatchedImport && reloaded.Updates.Count == 1, "Optionen und Status-Outbox nach Neustart erhalten");
    var legacy = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
    legacy["requests"] = JsonSerializer.SerializeToNode(new { enabled = true, url = "http://127.0.0.1:1", userId = 42, cookie = "fixture-only" });
    legacy["requestStatus"] = "alte Konfiguration";
    File.WriteAllText(path, legacy.ToJsonString());
    var upgraded = Store.Load(path);
    Store.Save(path, upgraded);
    var saved = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path));
    Check(!saved.TryGetProperty("requests", out _) && !saved.TryGetProperty("requestStatus", out _), "0.3-Dienstanmeldung wird nicht in 0.4 übernommen");
    Check(upgraded.Key == state.Key && upgraded.Sequence == state.Sequence && upgraded.Events.Count == 1 && upgraded.Updates.Count == 1 && !upgraded.Options.InstantWatched, "0.3-Upgrade erhält Kopplung, Optionen und Tracking-Outbox");
    File.WriteAllText(path + ".tmp", "unterbrochener Schreibvorgang");
    Check(Store.Load(path).Events.Count == 1, "Abgebrochener Austausch erhält letzte Queue");
    File.WriteAllText(path, "broken");
    var failed = false; try { Store.Load(path); } catch (JsonException) { failed = true; }
    Check(failed, "Beschädigte Queue nicht still ersetzt");
} finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }

await RequestChecks.Run();
