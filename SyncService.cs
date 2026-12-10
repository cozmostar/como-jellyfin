using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Como.Jellyfin;

public sealed class SyncService : BackgroundService
{
    private readonly ILibraryManager library;
    private readonly IUserManager users;
    private readonly IUserDataManager data;
    private readonly ISessionManager sessions;
    private readonly IServerApplicationHost host;
    private readonly ILogger<SyncService> logger;
    private readonly HttpClient client;
    private readonly string path;
    private readonly object stateLock = new();
    private readonly SemaphoreSlim worker = new(1);
    private State state;
    private bool diskFault;
    private DateTime nextScan;
    private DateTime nextCapability;
    private DateTime nextAddress;
    private DateTime nextDevices;
    private DateTime nextCommands;
    private string lastDevices = "";
    private readonly HashSet<Guid> importing = [];

    public SyncService(ILibraryManager library, IUserManager users, IUserDataManager data,
        ISessionManager sessions, IServerApplicationHost host, IApplicationPaths paths, ILogger<SyncService> logger)
    {
        this.library = library; this.users = users; this.data = data; this.sessions = sessions; this.host = host; this.logger = logger;
        path = Path.Combine(paths.PluginConfigurationsPath, "como-private", "state.json");
        // Beschädigten Zustand niemals mit einer leeren Queue überschreiben.
        state = Store.Load(path);
        var metadata = typeof(Plugin).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToDictionary(x => x.Key, x => x.Value);
        var url = metadata.GetValueOrDefault("ComoUrl");
        var key = metadata.GetValueOrDefault("ComoPublicKey");
        client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
        if (Uri.TryCreate(url, UriKind.Absolute, out var endpoint) &&
            (endpoint.Scheme == "https" || (metadata.GetValueOrDefault("ComoDevelopment") == "true" && endpoint.Scheme == "http")) &&
            string.IsNullOrEmpty(endpoint.UserInfo) && !string.IsNullOrWhiteSpace(key))
        {
            client.BaseAddress = new Uri(endpoint.AbsoluteUri.TrimEnd('/') + "/");
            client.DefaultRequestHeaders.Add("apikey", key);
        }
        else state.Status = "Plugin-Paket ohne gültiges COMO-Ziel. Passendes Paket installieren.";
    }

    public object Status()
    {
        lock (stateLock) return new { status = state.Status, code = !state.Approved && state.Expires > DateTime.UtcNow ? state.Code : "",
            revoked = state.Revoked, expires = state.Expires, approved = state.Approved, lastSync = state.LastSync, queued = state.Events.Count + state.Updates.Count, options = state.Options,
            user = state.User, libraries = state.Libraries, configured = client.BaseAddress != null, serverUrl = state.ServerUrl };
    }
    private User User(Guid id) => users.GetUserById(id) is { } user && !user.HasPermission(PermissionKind.IsDisabled)
        ? user : throw new ArgumentException("Nutzer nicht verfügbar");
    public Folder[] Libraries(Guid id)
    {
        var user = User(id);
        return library.GetUserRootFolder().GetChildren(user, true).OfType<CollectionFolder>().Where(folder => folder.IsVisible(user)).ToArray();
    }
    private void ValidateScope(State binding)
    {
        var allowed = Libraries(binding.User).Select(folder => folder.Id).ToHashSet();
        if (binding.Server != host.SystemId || binding.Libraries.Length == 0 || binding.Libraries.Any(id => !allowed.Contains(id)))
            throw new ArgumentException("Bibliotheksrechte geändert. Keine Übertragung.");
    }
    private bool Allowed(BaseItem item, State binding) => item.IsVisible(User(binding.User)) &&
        library.GetCollectionFolders(item).Any(folder => binding.Libraries.Contains(folder.Id) && !binding.Options.ExcludedLibraries.Contains(folder.Id));

    public async Task Configure(SyncOptions options, CancellationToken token)
    {
        await worker.WaitAsync(token);
        try
        {
            lock (stateLock)
            {
                if (diskFault || !state.Approved || state.Revoked) throw new InvalidOperationException();
                options.Validate(state.Libraries);
                // Ein veralteter Batch darf nach dem Abschalten keine Daten mehr versenden.
                var before = state.Options; var pending = state.Pending;
                state.Options = options with { ExcludedLibraries = options.ExcludedLibraries.ToArray() };
                state.Pending = null;
                try { Save(); }
                catch { state.Options = before; state.Pending = pending; throw; }
                nextScan = DateTime.MinValue;
            }
        }
        finally { worker.Release(); }
    }

    public async Task Pair(Guid userId, Guid[] libraries, CancellationToken token)
    {
        await worker.WaitAsync(token);
        try
        {
            if (client.BaseAddress == null) throw new InvalidOperationException("Plugin-Ziel fehlt");
            lock (stateLock)
            {
                if (diskFault || state.Approved || !state.Revoked && (state.Events.Count != 0 || state.Pending != null)) throw new InvalidOperationException("Verbindung aktiv");
                if (!state.Revoked && state.Code.Length > 0 && state.Expires > DateTime.UtcNow) return;
            }
            var available = Libraries(userId);
            if (libraries == null || libraries.Length is < 1 or > 50 || libraries.Distinct().Count() != libraries.Length || libraries.Any(id => available.All(x => x.Id != id))) throw new ArgumentException("Bibliotheken");
            var binding = new State { Key = Store.Secret(), Device = Store.Secret(), User = userId, Libraries = libraries, Server = host.SystemId };
            if (state.User == userId && state.Libraries.Order().SequenceEqual(libraries.Order())) binding.Options = state.Options;
            binding.Scope = Store.Hash(JsonSerializer.Serialize(libraries.Select(id => id.ToString("N")).Order(StringComparer.Ordinal), Store.Json));
            var response = await Rpc("start_media_pairing", new { p_device_hash = Store.Hash(binding.Device), p_key_hash = Store.Hash(binding.Key),
                p_server = binding.Server, p_user = userId.ToString("N"), p_scope = binding.Scope,
                p_description = new { server = host.FriendlyName, user = User(userId).Username, libraries = available.Where(x => libraries.Contains(x.Id)).Select(x => x.Name) } }, token);
            if (response.TryGetProperty("error", out _)) throw new HttpRequestException("Kopplung derzeit nicht verfügbar");
            binding.Code = response.GetProperty("code").GetString()!;
            binding.Expires = DateTime.UtcNow.AddSeconds(response.GetProperty("expiresIn").GetInt32());
            binding.Status = "Code in COMO unter Einstellungen → Jellyfin bestätigen";
            lock (stateLock) { Store.Save(path, binding); state = binding; nextScan = DateTime.MinValue; }
        }
        finally { worker.Release(); }
    }

    private async Task DisableLegacyRequests(CancellationToken token)
    {
        if (DateTime.UtcNow < nextCapability) return;
        nextCapability = DateTime.UtcNow.AddMinutes(1);
        try { await Rpc("connector_request_capability", new { p_key = state.Key, p_available = false }, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            // Alte Anfragefähigkeit verfällt nach zwei Minuten; Tracking bleibt unabhängig davon.
            logger.LogWarning("COMO: Alte Anfragefähigkeit nicht bestätigt deaktiviert; automatischer Ablauf bleibt wirksam.");
        }
    }

    public async Task Disconnect(CancellationToken token)
    {
        await worker.WaitAsync(token);
        try
        {
            if (string.IsNullOrEmpty(state.Key)) throw new InvalidOperationException();
            await Rpc("connector_disconnect", new { p_key = state.Key }, token);
            lock (stateLock)
            {
                state.Revoked = true; state.Approved = false; state.Code = "";
                state.Status = "Verbindung getrennt. Neue Kopplung möglich.";
                Save();
            }
        }
        finally { worker.Release(); }
    }

    private async Task<JsonElement> Rpc(string name, object payload, CancellationToken token)
    {
        using var response = await client.PostAsJsonAsync(name == "start_media_pairing" ? "functions/v1/connector-pair" : "rest/v1/rpc/" + name, payload, Store.Json, token);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException("COMO-Anfrage fehlgeschlagen", null, response.StatusCode);
        if (state.Options.DebugLogging) logger.LogInformation("COMO {Operation}: HTTP {Status}", name, (int)response.StatusCode);
        var text = await response.Content.ReadAsStringAsync(token);
        return string.IsNullOrWhiteSpace(text) ? JsonSerializer.SerializeToElement(new { }) : JsonSerializer.Deserialize<JsonElement>(text);
    }
    private void Save() { Store.Save(path, state); }
    private void Message(string message) { lock (stateLock) state.Status = message; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        sessions.PlaybackStopped += PlaybackStopped;
        data.UserDataSaved += UserDataSaved;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await worker.WaitAsync(stoppingToken);
                try { await Tick(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (ArgumentException) { Message("Nutzer oder Bibliotheksrechte geändert. Synchronisierung pausiert."); }
                catch (HttpRequestException ex)
                {
                    if (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized || ex.StatusCode == System.Net.HttpStatusCode.Forbidden)
                    {
                        lock (stateLock) { state.Revoked = true; state.Approved = false; state.Status = "Verbindung widerrufen. Neue Kopplung möglich."; Save(); }
                    }
                    else Message("COMO nicht erreichbar. Gespeicherte Daten werden erneut versucht.");
                }
                catch (IOException) { diskFault = true; Message("Speicherfehler. Jellyfin nach Behebung neu starten; Outbox bleibt erhalten."); }
                catch (Exception) { Message("Synchronisierung fehlgeschlagen. Lokale Daten bleiben erhalten."); logger.LogError("COMO-Synchronisierung fehlgeschlagen; keine Zugangsdaten protokolliert."); }
                finally { worker.Release(); }
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
        finally { sessions.PlaybackStopped -= PlaybackStopped; data.UserDataSaved -= UserDataSaved; }
    }

    private async Task Tick(CancellationToken token)
    {
        if (client.BaseAddress == null || string.IsNullOrEmpty(state.Device) || state.Revoked) return;
        if (diskFault) { Message("Lokaler Schreibfehler: Ereignis möglicherweise nicht gespeichert. Speicher prüfen und Jellyfin neu starten."); return; }
        if (!state.Approved)
        {
            var poll = await Rpc("poll_media_pairing", new { p_device = state.Device }, token);
            var status = poll.GetProperty("status").GetString();
            if (status != "approved") { if (status != "pending") Message("Code abgelaufen. Neue Kopplung starten."); return; }
            lock (stateLock) { state.Approved = true; state.Code = ""; Save(); }
        }
        var bind = await Rpc("connector_bind", new { p_key = state.Key, p_server = state.Server, p_user = state.User.ToString("N"), p_scope = state.Scope }, token);
        lock (stateLock) { state.Sequence = Math.Max(state.Sequence, bind.GetProperty("sequence").GetInt64()); Save(); }
        ValidateScope(state);
        await SendLive(token);
        await SendAddress(token);
        await SendDevices(token);
        await RunCommands(token);
        await DisableLegacyRequests(token);
        await FlushPending(token);
        while (true)
        {
            QueuedViewing? viewing;
            lock (stateLock) viewing = state.Options.Scrobble ? state.Events.FirstOrDefault(e => library.GetItemById(e.Item) is { } item && Allowed(item, state)) : null;
            if (viewing == null) break;
            var source = library.GetItemById(viewing.Item);
            if (source == null || !Allowed(source, state)) throw new ArgumentException("Ereignis nicht mehr freigegeben");
            ValidateScope(state);
            await Rpc("connector_viewing", new { p_key = state.Key, p_event = viewing.Payload }, token);
            lock (stateLock) { state.Events.Remove(viewing); Save(); }
        }
        QueuedUpdate[] updates;
        lock (stateLock) updates = state.Updates.ToArray();
        foreach (var update in updates)
        {
            var source = library.GetItemById(update.Item);
            if (source == null || !Allowed(source, state)) continue;
            var status = update.Status && state.Options.ExportStatus(update.Payload.GetProperty("played").GetBoolean(), true);
            var progress = update.Progress && state.Options.Scrobble;
            if (!status && !progress) continue;
            await SendSnapshot([update.Payload], null, false, token, status, progress, false);
            lock (stateLock) { state.Updates.Remove(update); Save(); }
        }
        if (state.Options.NeedsImport) await Pull(token);
        if (!state.Options.NeedsScan || DateTime.UtcNow < nextScan)
        {
            lock (stateLock) { state.LastSync = DateTime.UtcNow; state.Status = "Verbunden · Synchronisierung aktuell"; Save(); }
            return;
        }
        // ponytail: vollständiger Scan alle 15 Minuten; bei großen Bibliotheken Delta-Scan ergänzen.
        var ids = state.Libraries.Where(id => !state.Options.ExcludedLibraries.Contains(id)).SelectMany(id => library.GetItemList(new InternalItemsQuery(User(state.User)) {
            ParentId = id, Recursive = true, IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode]
        })).Select(item => item.Id).Distinct().ToArray();
        var scan = Guid.NewGuid();
        foreach (var chunk in ids.Chunk(100))
        {
            ValidateScope(state);
            var items = chunk.Select(id => library.GetItemById(id)).Where(item => item != null && Allowed(item, state))
                .Select(item => Snapshot(item!)).Where(item => item != null).ToArray();
            await SendSnapshot(items, scan, false, token);
        }
        ValidateScope(state);
        if (state.Options.SyncCollection) await SendSnapshot([], scan, true, token);
        nextScan = DateTime.UtcNow.AddMinutes(15);
        using var catalog = await client.PostAsJsonAsync("functions/v1/connector-catalog", new { key = state.Key }, Store.Json, token);
        lock (stateLock) { state.LastSync = DateTime.UtcNow; state.Status = catalog.IsSuccessStatusCode ? "Verbunden · Synchronisierung aktuell" : "Verbunden · Titelmetadaten noch nicht erreichbar"; Save(); }
    }

    private async Task SendSnapshot(object?[] items, Guid? scan, bool complete, CancellationToken token, bool? status = null, bool? progress = null, bool? collection = null)
    {
        lock (stateLock)
        {
            if (!state.Options.SendTechnicalInfo) items = items.Select(item =>
            {
                var fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(item, Store.Json))!;
                fields.Remove("technicalInfo");
                return (object?)fields;
            }).ToArray();
            state.Pending = JsonSerializer.SerializeToElement(new { p_key = state.Key, p_sequence = ++state.Sequence, p_items = items, p_scan = scan, p_complete = complete,
                p_watched = status ?? state.Options.ScheduledWatched, p_unwatched = status ?? state.Options.ScheduledUnwatched,
                p_progress = progress ?? state.Options.Scrobble, p_collection = collection ?? state.Options.SyncCollection,
                p_keep_removed = state.Options.KeepRemoved, p_technical = state.Options.SendTechnicalInfo }, Store.Json);
            Save();
        }
        await FlushPending(token);
    }
    private async Task FlushPending(CancellationToken token)
    {
        JsonElement? pending;
        lock (stateLock) pending = state.Pending;
        if (pending == null) return;
        ValidateScope(state);
        foreach (var item in pending.Value.GetProperty("p_items").EnumerateArray())
        {
            var source = library.GetItemById(Guid.Parse(item.GetProperty("itemId").GetString()!));
            if (source == null || !Allowed(source, state))
            {
                // Kein Abschluss dieses alten Scans; ein frischer vollständiger Scan folgt.
                lock (stateLock) { state.Pending = null; Save(); }
                return;
            }
        }
        await Rpc(pending.Value.TryGetProperty("p_progress", out _) ? "connector_sync_options" : "connector_sync", pending.Value, token);
        lock (stateLock) { state.Pending = null; Save(); }
    }

    private object? Snapshot(BaseItem item)
    {
        var normalized = Normalize(item, data.GetUserData(User(state.User), item));
        if (normalized == null || !state.Options.SendTechnicalInfo) return normalized;
        var fields = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(normalized, Store.Json))!;
        var streams = item.GetMediaStreams();
        var video = streams.FirstOrDefault(stream => stream.Type == MediaStreamType.Video);
        var audio = streams.FirstOrDefault(stream => stream.Type == MediaStreamType.Audio);
        fields["technicalInfo"] = new { videoCodec = video?.Codec, audioCodec = audio?.Codec,
            width = video?.Width, height = video?.Height, audioChannels = audio?.Channels,
            videoRange = video?.VideoRange.ToString(), video3D = (item as Video)?.Video3DFormat?.ToString() };
        return fields;
    }

    private void UserDataSaved(object? sender, UserDataSaveEventArgs args)
    {
        lock (stateLock)
        {
            try
            {
                if (!state.Approved || state.Revoked || args.UserId != state.User || args.Item == null || importing.Contains(args.Item.Id)) return;
                if (args.SaveReason == UserDataSaveReason.Import) return;
                var status = args.SaveReason is UserDataSaveReason.TogglePlayed or UserDataSaveReason.UpdateUserData or UserDataSaveReason.PlaybackFinished;
                var progress = args.SaveReason is UserDataSaveReason.PlaybackStart or UserDataSaveReason.PlaybackProgress or UserDataSaveReason.PlaybackFinished;
                status &= state.Options.ExportStatus(args.UserData.Played, true);
                progress &= state.Options.Scrobble;
                if (!status && !progress) return;
                ValidateScope(state);
                if (!Allowed(args.Item, state)) return;
                var item = Snapshot(args.Item);
                if (item == null) return;
                var old = state.Updates.FirstOrDefault(x => x.Item == args.Item.Id);
                if (old != null) state.Updates.Remove(old);
                state.Updates.Add(new(args.Item.Id, JsonSerializer.SerializeToElement(item, Store.Json), status || old?.Status == true, progress || old?.Progress == true));
                Save();
            }
            catch (ArgumentException) { state.Status = "Status wegen geänderter Rechte nicht übertragen."; }
            catch (Exception) { diskFault = true; state.Status = "Status konnte nicht gespeichert werden. Speicher prüfen."; }
        }
    }

    private async Task Pull(CancellationToken token)
    {
        var after = "";
        while (true)
        {
            ValidateScope(state);
            var page = await Rpc("connector_pull", new { p_key = state.Key, p_after = after }, token);
            if (page.ValueKind != JsonValueKind.Array || page.GetArrayLength() > 100) throw new JsonException("Ungültige Importantwort");
            foreach (var remote in page.EnumerateArray())
            {
                var id = remote.GetProperty("itemId").GetString()!;
                if (string.CompareOrdinal(id, after) <= 0 || !Guid.TryParse(id, out var guid)) throw new JsonException("Ungültige Importseite");
                after = id;
                var item = library.GetItemById(guid);
                if (item == null || !Allowed(item, state) || sessions.Sessions.Any(s =>
                    (s.UserId == state.User || s.AdditionalUsers.Any(u => u.UserId == state.User)) && s.NowPlayingItem?.Id == guid)) continue;
                var local = data.GetUserData(User(state.User), item);
                var normalized = Normalize(item, local);
                if (local == null || normalized == null) continue;
                var identity = JsonSerializer.SerializeToElement(normalized, Store.Json);
                if (new[] { "tmdbId", "mediaType", "season", "episode" }.Any(key => identity.GetProperty(key).ToString() != remote.GetProperty(key).ToString())) continue;
                var manual = remote.GetProperty("manualId").GetString();
                var watched = remote.GetProperty("watched");
                var update = new MediaBrowser.Model.Dto.UpdateUserItemDataDto();
                var changed = false;
                if (manual != null && state.Imported.GetValueOrDefault(guid) != manual && watched.ValueKind is JsonValueKind.True or JsonValueKind.False
                    && state.Options.ImportStatus(watched.GetBoolean()))
                {
                    update.Played = watched.GetBoolean();
                    changed = true;
                }
                if (!state.Options.SkipProgressImport && remote.GetProperty("lastPlayedAt").ValueKind == JsonValueKind.String)
                {
                    var date = remote.GetProperty("lastPlayedAt").GetDateTime().ToUniversalTime();
                    var ticks = remote.GetProperty("positionTicks").GetInt64();
                    if (date <= DateTime.UtcNow && date > (local.LastPlayedDate?.ToUniversalTime() ?? DateTime.MinValue)
                        && ticks >= 0 && ticks <= 9007199254740991 && (item.RunTimeTicks == null || ticks <= item.RunTimeTicks))
                    {
                        update.PlaybackPositionTicks = ticks; update.LastPlayedDate = date; changed = true;
                    }
                }
                if (!changed)
                {
                    if (watched.ValueKind == JsonValueKind.Null && state.Imported.ContainsKey(guid))
                        lock (stateLock) { state.Imported.Remove(guid); Save(); }
                    continue;
                }
                lock (stateLock)
                {
                    importing.Add(guid);
                    try
                    {
                        // Import verändert nur den Stand; kein PlaybackCompleted und kein neuer Verlauf.
                        data.SaveUserData(User(state.User), item, update, UserDataSaveReason.Import);
                        if (update.Played != null && manual != null) state.Imported[guid] = manual;
                        Save();
                    }
                    finally { importing.Remove(guid); }
                }
            }
            if (page.GetArrayLength() < 100) break;
        }
    }

    public void SetAddress(string? url)
    {
        var address = Store.Address(url);
        lock (stateLock) { state.ServerUrl = address; Save(); }
    }

    /// <summary>Meldet die Server-Adresse an COMO, sobald sie sich ändert. Ältere COMO-Datenbanken ohne
    /// connector_address antworten 404: dann alle zehn Minuten erneut versuchen, der Sync läuft weiter.</summary>
    private async Task SendAddress(CancellationToken token)
    {
        string? url;
        lock (stateLock) { url = state.ServerUrl; if (url == state.SentServerUrl) return; }
        if (DateTime.UtcNow < nextAddress) return;
        try
        {
            await Rpc("connector_address", new { p_key = state.Key, p_url = url }, token);
            lock (stateLock) { state.SentServerUrl = url; Save(); }
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.BadRequest)
        {
            nextAddress = DateTime.UtcNow.AddMinutes(10);
        }
    }

    /// <summary>Fernsteuerbare Jellyfin-Sitzungen des gekoppelten Nutzers (z. B. Android-TV-App).</summary>
    public static bool RemoteTarget(SessionInfo session, Guid user, DateTime now) =>
        session.UserId == user && session.SupportsRemoteControl && !string.IsNullOrEmpty(session.Id) &&
        !string.IsNullOrEmpty(session.DeviceId) && session.LastActivityDate > now.AddHours(-12);
    /// <summary>Geräte-IDs verlassen den Server nur gehasht und pro Verbindung verschieden.</summary>
    public static string DeviceKey(string key, string deviceId) => Store.Hash(key + ":device:" + deviceId);
    private static string Clip(string? value, int max, string fallback)
    {
        var text = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        return text.Length <= max ? text : text[..max];
    }

    /// <summary>Meldet Geräte bei Änderung, sonst jede Minute (COMO verwirft sie nach drei Minuten).</summary>
    private async Task SendDevices(CancellationToken token)
    {
        var now = DateTime.UtcNow;
        var devices = sessions.Sessions.Where(s => RemoteTarget(s, state.User, now))
            .Select(s => new { deviceKey = DeviceKey(state.Key, s.DeviceId), name = Clip(s.DeviceName, 80, "Jellyfin"), client = Clip(s.Client, 60, "Jellyfin") })
            .DistinctBy(d => d.deviceKey).Take(8).ToArray();
        var json = JsonSerializer.Serialize(devices, Store.Json);
        if (json == lastDevices && now < nextDevices) return;
        try { await Rpc("connector_devices", new { p_key = state.Key, p_devices = devices }, token); nextDevices = now.AddSeconds(60); }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.BadRequest) { nextDevices = now.AddMinutes(10); }
        lastDevices = json;
    }

    /// <summary>Abspielbefehle aus COMO ausführen: Titel in den freigegebenen Bibliotheken suchen, auf dem Gerät starten.</summary>
    private async Task RunCommands(CancellationToken token)
    {
        if (DateTime.UtcNow < nextCommands) return;
        JsonElement list;
        try { list = await Rpc("connector_commands", new { p_key = state.Key }, token); }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.BadRequest) { nextCommands = DateTime.UtcNow.AddMinutes(10); return; }
        if (list.ValueKind != JsonValueKind.Array) return;
        foreach (var command in list.EnumerateArray())
        {
            string? error;
            try { error = await Play(command, token); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = "Wiedergabe konnte nicht gestartet werden";
                logger.LogWarning("COMO: Abspielbefehl fehlgeschlagen ({Type})", ex.GetType().Name);
            }
            await Rpc("connector_command_result", new { p_key = state.Key, p_id = command.GetProperty("id").GetString(), p_ok = error == null, p_error = error }, token);
        }
    }

    private async Task<string?> Play(JsonElement command, CancellationToken token)
    {
        var now = DateTime.UtcNow;
        var deviceKey = command.GetProperty("deviceKey").GetString();
        var target = sessions.Sessions.FirstOrDefault(s => RemoteTarget(s, state.User, now) && DeviceKey(state.Key, s.DeviceId) == deviceKey);
        if (target == null) return "Gerät nicht mehr erreichbar";
        var item = FindItem(command);
        if (item == null) return "Titel nicht in der Jellyfin-Bibliothek";
        var position = data.GetUserData(User(state.User), item)?.PlaybackPositionTicks ?? 0;
        await sessions.SendPlayCommand(null, target.Id, new PlayRequest { ItemIds = [item.Id], PlayCommand = PlayCommand.PlayNow, StartPositionTicks = position > 0 ? position : null }, token);
        if (state.Options.DebugLogging) logger.LogInformation("COMO: Abspielbefehl an Gerät übergeben");
        return null;
    }

    /// <summary>Film bzw. Folge zur TMDB-ID in den gekoppelten, nicht ausgeschlossenen Bibliotheken.</summary>
    private BaseItem? FindItem(JsonElement command)
    {
        var tmdb = command.GetProperty("tmdbId").GetInt32().ToString(CultureInfo.InvariantCulture);
        var tv = command.GetProperty("mediaType").GetString() == "tv";
        var user = User(state.User);
        foreach (var root in state.Libraries.Where(id => !state.Options.ExcludedLibraries.Contains(id)))
        {
            var match = library.GetItemList(new InternalItemsQuery(user)
            {
                ParentId = root, Recursive = true, IsVirtualItem = false,
                IncludeItemTypes = [tv ? BaseItemKind.Series : BaseItemKind.Movie],
                HasAnyProviderId = new Dictionary<string, string> { ["Tmdb"] = tmdb },
            }).FirstOrDefault();
            if (match == null) continue;
            if (!tv) { if (Allowed(match, state)) return match; continue; }
            var episode = library.GetItemList(new InternalItemsQuery(user)
            {
                AncestorIds = [match.Id], Recursive = true, IsVirtualItem = false, IncludeItemTypes = [BaseItemKind.Episode],
                ParentIndexNumber = command.GetProperty("season").GetInt32(), IndexNumber = command.GetProperty("episode").GetInt32(),
            }).FirstOrDefault(e => Allowed(e, state));
            if (episode != null) return episode;
        }
        return null;
    }

    private async Task SendLive(CancellationToken token)
    {
        var now = DateTime.UtcNow;
        var live = new List<object>();
        if (state.Options.Scrobble)
            foreach (var session in sessions.Sessions)
            {
                if (!LiveSessionAllowed(session, state.User, now) || session.NowPlayingItem == null) continue;
                var item = library.GetItemById(session.NowPlayingItem.Id);
                if (item == null || !Allowed(item, state)) continue;
                var entry = NormalizeLive(session, item, state.Key);
                if (entry != null) live.Add(entry);
            }
        // Bei Überlauf lieber keine Live-Behauptung als unvollständige Sitzungen.
        if (live.Count > 16) { live.Clear(); logger.LogWarning("COMO: Zu viele parallele Wiedergaben für den Live-Status."); }
        try { await Rpc("connector_live", new { p_key = state.Key, p_observed_at = now, p_sessions = live }, token); }
        catch (HttpRequestException ex) when (ex.StatusCode != System.Net.HttpStatusCode.Unauthorized && ex.StatusCode != System.Net.HttpStatusCode.Forbidden)
        {
            // Kein Offline-Replay: Beim nächsten Tick werden echte Sitzungen neu gelesen.
            logger.LogWarning("COMO: Live-Status nicht übertragen; letzter Stand läuft automatisch ab.");
        }
        catch (TaskCanceledException) when (!token.IsCancellationRequested)
        {
            logger.LogWarning("COMO: Live-Status Zeitüberschreitung; letzter Stand läuft automatisch ab.");
        }
    }

    public static bool LiveSessionAllowed(SessionInfo session, Guid user, DateTime now) =>
        (session.UserId == user || session.AdditionalUsers.Any(u => u.UserId == user)) &&
        session.LastPlaybackCheckIn > now.AddSeconds(-90) && session.LastPlaybackCheckIn <= now.AddSeconds(30);

    public static object? NormalizeLive(SessionInfo session, BaseItem item, string key)
    {
        if (string.IsNullOrEmpty(session.Id) || session.NowPlayingItem?.Id != item.Id || session.PlayState.PositionTicks == null) return null;
        var normalized = Normalize(item, new UserItemData { Key = "live", PlaybackPositionTicks = session.PlayState.PositionTicks.Value });
        if (normalized == null) return null;
        var value = JsonSerializer.SerializeToElement(normalized, Store.Json);
        return new { sessionId = Store.Hash(key + ":live:" + session.Id), tmdbId = value.GetProperty("tmdbId").GetInt32(),
            mediaType = value.GetProperty("mediaType").GetString(), season = value.GetProperty("season").GetInt32(), episode = value.GetProperty("episode").GetInt32(),
            positionTicks = session.PlayState.PositionTicks.Value, runtimeTicks = item.RunTimeTicks, paused = session.PlayState.IsPaused };
    }

    public static object? Normalize(BaseItem item, UserItemData? userData)
    {
        if (userData == null) return null;
        var episode = item as Episode;
        if (item is not Movie && episode == null || item.IsVirtualItem || episode is { IndexNumberEnd: not null } && episode.IndexNumberEnd != episode.IndexNumber) return null;
        var provider = (episode?.Series as BaseItem ?? (episode == null ? item : null))?.GetProviderId(MetadataProvider.Tmdb);
        if (!int.TryParse(provider, out var tmdb) || tmdb <= 0 || (episode != null && (episode.ParentIndexNumber is null or < 0 or > 500 || episode.IndexNumber is null or < 1 or > 10000))) return null;
        const long max = 9007199254740991;
        var duration = item.RunTimeTicks;
        var position = userData.PlaybackPositionTicks;
        if (position < 0 || position > max || duration is <= 0 or > max || duration != null && position > duration) return null;
        return new { itemId = item.Id.ToString("N"), tmdbId = tmdb, mediaType = episode == null ? "movie" : "tv",
            season = episode?.ParentIndexNumber ?? -1, episode = episode?.IndexNumber ?? 0,
            played = userData.Played, resumable = position > 0, positionTicks = position, runtimeTicks = duration,
            lastPlayedAt = userData.LastPlayedDate?.ToUniversalTime(), observedAt = DateTime.UtcNow };
    }
    private void PlaybackStopped(object? sender, PlaybackStopEventArgs args)
    {
        if (!args.PlayedToCompletion || args.Item == null) return;
        lock (stateLock)
        {
            try
            {
                if (!state.Approved || state.Revoked || !state.Options.Scrobble || args.Users.All(user => user.Id != state.User)) return;
                ValidateScope(state);
                if (!Allowed(args.Item, state)) return;
                var normalized = Normalize(args.Item, data.GetUserData(User(state.User), args.Item));
                if (normalized == null) return;
                var item = JsonSerializer.SerializeToElement(normalized, Store.Json);
                var eventId = string.IsNullOrEmpty(args.PlaySessionId) ? Store.Secret() : Store.Hash(state.Key + ":" + args.PlaySessionId + ":" + args.Item.Id.ToString("N"));
                if (state.SeenEvents.Contains(eventId)) return;
                var payload = JsonSerializer.SerializeToElement(new { eventId, tmdbId = item.GetProperty("tmdbId").GetInt32(),
                    mediaType = item.GetProperty("mediaType").GetString(), season = item.GetProperty("season").GetInt32(), episode = item.GetProperty("episode").GetInt32(),
                    watchedAt = DateTime.UtcNow, runtimeTicks = args.Item.RunTimeTicks }, Store.Json);
                state.Events.Add(new(args.Item.Id, payload));
                state.SeenEvents.Add(eventId);
                // ponytail: letzte 2048 lokale Abschluss-Callbacks; Netzwerk-Replays bleiben unbegrenzt in der DB dedupliziert.
                if (state.SeenEvents.Count > 2048) state.SeenEvents.RemoveAt(0);
                Save();
            }
            catch (ArgumentException) { state.Status = "Abschluss wegen geänderter Bibliotheksrechte nicht übertragen."; }
            catch (Exception) { diskFault = true; state.Status = "Abschluss konnte lokal nicht gespeichert werden. Speicher prüfen."; logger.LogError("COMO konnte ein Abschlussereignis nicht speichern."); }
        }
    }
    public override void Dispose() { base.Dispose(); client.Dispose(); worker.Dispose(); }
}
