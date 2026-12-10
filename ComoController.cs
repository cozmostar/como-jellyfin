using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Como.Jellyfin;

[ApiController, Route("Como"), Authorize(Policy = Policies.RequiresElevation)]
public sealed class ComoController(SyncService sync) : ControllerBase
{
    [HttpGet("Status")]
    public object Status() => sync.Status();

    [HttpPost("Options")]
    public async Task<IActionResult> Options(SyncOptions options, CancellationToken cancellationToken)
    {
        try { await sync.Configure(options, cancellationToken); return Ok(sync.Status()); }
        catch (ArgumentException) { return BadRequest(new { error = "Ungültige Bibliotheksausschlüsse." }); }
        catch (InvalidOperationException) { return Conflict(new { error = "Speichern derzeit nicht möglich. Verbindung und ausstehende Übertragungen prüfen." }); }
        catch (IOException) { return StatusCode(503, new { error = "Optionen nicht gespeichert. Lokalen Speicher prüfen." }); }
    }

    public sealed record AddressRequest(string? Url);
    [HttpPost("Address")]
    public IActionResult Address(AddressRequest request)
    {
        try { sync.SetAddress(request.Url); return Ok(sync.Status()); }
        catch (ArgumentException) { return BadRequest(new { error = "Adresse ungültig. Beispiel: http://192.168.178.10:8096" }); }
        catch (IOException) { return StatusCode(503, new { error = "Adresse nicht gespeichert. Lokalen Speicher prüfen." }); }
    }

    [HttpGet("Libraries/{user}")]
    public object Libraries(Guid user) => sync.Libraries(user).Select(folder => new { id = folder.Id, name = folder.Name });

    [HttpPost("Disconnect")]
    public async Task<IActionResult> Disconnect(CancellationToken cancellationToken)
    {
        try { await sync.Disconnect(cancellationToken); return Ok(sync.Status()); }
        catch (InvalidOperationException) { return Conflict(new { error = "Keine Verbindung vorhanden." }); }
        catch (HttpRequestException) { return StatusCode(503, new { error = "Trennung nicht bestätigt. Erneut versuchen." }); }
        catch (TaskCanceledException) { return StatusCode(503, new { error = "Trennung nicht bestätigt. Erneut versuchen." }); }
        catch (IOException) { return StatusCode(503, new { error = "Lokaler Speicherfehler. Verbindungsstatus erneut prüfen." }); }
    }

    public sealed record PairRequest(Guid User, Guid[] Libraries);
    [HttpPost("Pair")]
    public async Task<IActionResult> Pair(PairRequest request, CancellationToken cancellationToken)
    {
        try { await sync.Pair(request.User, request.Libraries, cancellationToken); return Ok(sync.Status()); }
        catch (ArgumentException) { return BadRequest(new { error = "Bitte einen erlaubten Nutzer und Bibliotheken auswählen." }); }
        catch (InvalidOperationException) { return Conflict(new { error = "Bestehende Verbindung zuerst in COMO trennen. Ausstehende Daten bleiben erhalten." }); }
        catch (HttpRequestException) { return StatusCode(503, new { error = "COMO nicht erreichbar. Erneut versuchen." }); }
        catch (TaskCanceledException) { return StatusCode(503, new { error = "COMO antwortet nicht. Erneut versuchen." }); }
    }
}
