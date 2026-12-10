using System.Text.Json.Serialization;

namespace Como.Jellyfin;

public sealed record SyncOptions
{
    [JsonPropertyName("excludedLibraries")]
    public Guid[] ExcludedLibraries { get; init; } = [];
    [JsonPropertyName("skipWatchedImport")]
    public bool SkipWatchedImport { get; init; } = true;
    [JsonPropertyName("skipUnwatchedImport")]
    public bool SkipUnwatchedImport { get; init; } = true;
    [JsonPropertyName("skipProgressImport")]
    public bool SkipProgressImport { get; init; } = true;
    [JsonPropertyName("scrobble")]
    public bool Scrobble { get; init; } = true;
    [JsonPropertyName("instantWatched")]
    public bool InstantWatched { get; init; } = true;
    [JsonPropertyName("instantUnwatched")]
    public bool InstantUnwatched { get; init; } = true;
    // Bestehende Installationen behalten ihren bisherigen vollständigen Abgleich.
    [JsonPropertyName("scheduledWatched")]
    public bool ScheduledWatched { get; init; } = true;
    [JsonPropertyName("scheduledUnwatched")]
    public bool ScheduledUnwatched { get; init; } = true;
    [JsonPropertyName("syncCollection")]
    public bool SyncCollection { get; init; } = true;
    [JsonPropertyName("keepRemoved")]
    public bool KeepRemoved { get; init; } = true;
    [JsonPropertyName("sendTechnicalInfo")]
    public bool SendTechnicalInfo { get; init; }
    [JsonPropertyName("debugLogging")]
    public bool DebugLogging { get; init; }

    public bool ExportStatus(bool played, bool instant) => played
        ? instant ? InstantWatched : ScheduledWatched
        : instant ? InstantUnwatched : ScheduledUnwatched;
    public bool ImportStatus(bool played) => played ? !SkipWatchedImport : !SkipUnwatchedImport;
    [JsonIgnore]
    public bool NeedsScan => SyncCollection || ScheduledWatched || ScheduledUnwatched;
    [JsonIgnore]
    public bool NeedsImport => !SkipWatchedImport || !SkipUnwatchedImport || !SkipProgressImport;
    public void Validate(Guid[] libraries)
    {
        if (ExcludedLibraries == null || ExcludedLibraries.Length > 50 ||
            ExcludedLibraries.Distinct().Count() != ExcludedLibraries.Length ||
            ExcludedLibraries.Any(id => !libraries.Contains(id)))
            throw new ArgumentException("Ausschlüsse müssen im bestätigten Bibliotheksbereich liegen.");
    }
}
